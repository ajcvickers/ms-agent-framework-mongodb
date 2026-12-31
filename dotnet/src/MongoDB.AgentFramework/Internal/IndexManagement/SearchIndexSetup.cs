using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Internal.IndexManagement;

/// <summary>A search index a component needs.</summary>
/// <param name="Name">The index name.</param>
/// <param name="Kind">What a message calls it.</param>
/// <param name="Type">The type of a created index.</param>
/// <param name="Definition">The definition of a created index.</param>
/// <param name="CheckType">Returns the index's type when it is not the expected one, otherwise null.</param>
/// <param name="Validate">Throws when the index does not match, has failed, or (when asked) is not ready.</param>
internal sealed record RequiredSearchIndex(
    string Name,
    string Kind,
    SearchIndexType Type,
    BsonDocument Definition,
    Func<BsonDocument, string?> CheckType,
    Action<BsonDocument, bool> Validate);

/// <summary>Creates the missing search indexes of one component, checks all of them, and waits for them.</summary>
internal static class SearchIndexSetup
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxPollInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Every index is created before the first wait, so they build at the same time. One deadline covers all of them.
    /// An index that exists is never changed.
    /// </summary>
    public static async Task EnsureAsync(
        IMongoCollection<BsonDocument> collection,
        IReadOnlyList<RequiredSearchIndex> required,
        MongoDBIndexSetupOptions options,
        Func<MongoException, Exception> mapCreateException,
        Func<MongoException, Exception> mapInspectionException,
        TimeProvider timeProvider,
        CancellationToken cancellationToken,
        TimeSpan? pollInterval = null)
    {
        if (options.Timeout <= TimeSpan.Zero)
        {
            throw new MongoDBConfigurationException($"{nameof(options.Timeout)} must be positive.");
        }

        TimeSpan initial = pollInterval ?? PollInterval;
        TimeSpan maximum = pollInterval ?? MaxPollInterval;
        long start = timeProvider.GetTimestamp();
        var reported = new Dictionary<string, string>(StringComparer.Ordinal);
        var created = new HashSet<string>(StringComparer.Ordinal);
        // Those that another call made or that are being deleted: when such a one is gone, it has to be created.
        var notOurs = new HashSet<string>(StringComparer.Ordinal);

        void Report(RequiredSearchIndex index, string state)
        {
            if (!reported.TryGetValue(index.Name, out string? last) || last != state)
            {
                reported[index.Name] = state;
                options.Progress?.Report(new MongoDBIndexSetupProgress(
                    collection.CollectionNamespace.CollectionName, index.Name, state));
            }
        }

        // Retries while the index is on its way, or the search service of a new deployment is still starting.
        async Task WaitAsync(RequiredSearchIndex index, Func<CancellationToken, Task> attempt)
        {
            TimeSpan remaining = options.Timeout - timeProvider.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero)
            {
                throw TimedOut(index, new TimeoutException($"The {options.Timeout} deadline elapsed."));
            }

            await BoundedExponentialPolling.RunAsync(
                async token =>
                {
                    try
                    {
                        await attempt(token).ConfigureAwait(false);
                    }
                    catch (MongoDBUnavailableException exception) when (IsServiceStarting(exception))
                    {
                        Report(index, "search service not reachable yet");
                        throw;
                    }

                    return true;
                },
                exception => IsServiceStarting(exception) ||
                    exception is MongoDBIndexNotReadyException ||
                    (exception is MongoDBIndexMissingException && created.Contains(index.Name)),
                exception => TimedOut(index, exception),
                remaining,
                initial,
                maximum,
                timeProvider,
                cancellationToken).ConfigureAwait(false);
        }

        async Task CreateOrCheckAsync(RequiredSearchIndex index, CancellationToken token)
        {
            BsonDocument? found = await MongoDBSearchIndexes
                .FindAsync(collection.SearchIndexes, index.Name, mapInspectionException, token)
                .ConfigureAwait(false);
            if (found is null)
            {
                bool ours = await MongoDBSearchIndexes.CreateAsync(
                    collection,
                    new CreateSearchIndexModel(index.Name, index.Type, index.Definition),
                    mapCreateException,
                    token).ConfigureAwait(false);
                created.Add(index.Name);
                if (ours)
                {
                    notOurs.Remove(index.Name);
                }
                else
                {
                    notOurs.Add(index.Name);
                }

                if (options.WaitUntilReady)
                {
                    return;
                }

                // The listing can lag behind the create.
                found = await MongoDBSearchIndexes
                    .FindAsync(collection.SearchIndexes, index.Name, mapInspectionException, token)
                    .ConfigureAwait(false);
                if (found is null)
                {
                    return;
                }
            }

            // Whoever changes an index by dropping it and running this again can get here before the old one is gone.
            if (MongoDBSearchIndexes.IsBeingDeleted(found))
            {
                if (!options.WaitUntilReady)
                {
                    throw BeingDeleted(index);
                }

                // It is created again below, when the other indexes are on their way.
                notOurs.Add(index.Name);
                Report(index, found["status"].AsString);
                return;
            }

            try
            {
                index.Validate(found, false);
            }
            catch (MongoDBIndexMismatchException exception) when (index.CheckType(found) is null)
            {
                throw new MongoDBIndexMismatchException(
                    $"{exception.Message.TrimEnd('.')}. An existing index is never changed here, because it may have " +
                    "settings of its own: change it yourself, or drop it and call EnsureIndexesAsync again.");
            }
        }

        foreach (RequiredSearchIndex index in required)
        {
            if (options.WaitUntilReady)
            {
                await WaitAsync(index, token => CreateOrCheckAsync(index, token)).ConfigureAwait(false);
            }
            else
            {
                await CreateOrCheckAsync(index, cancellationToken).ConfigureAwait(false);
            }
        }

        if (!options.WaitUntilReady)
        {
            return;
        }

        foreach (RequiredSearchIndex index in required)
        {
            await WaitAsync(index, async token =>
            {
                BsonDocument? found = await MongoDBSearchIndexes
                    .FindAsync(collection.SearchIndexes, index.Name, mapInspectionException, token)
                    .ConfigureAwait(false);
                if (found is null && notOurs.Contains(index.Name))
                {
                    await CreateOrCheckAsync(index, token).ConfigureAwait(false);
                    throw new MongoDBIndexNotReadyException($"{index.Kind} index '{index.Name}' is not there yet.");
                }

                if (found is null)
                {
                    throw Missing(index);
                }

                if (MongoDBSearchIndexes.IsBeingDeleted(found))
                {
                    // Also when it was listed too late to be seen before the create, which then changed nothing.
                    notOurs.Add(index.Name);
                    Report(index, found["status"].AsString);
                    throw BeingDeleted(index);
                }

                Report(index, found.GetValue("status", "UNKNOWN").AsString);
                index.Validate(found, true);
            }).ConfigureAwait(false);
        }
    }

    /// <summary>Checks that every index exists, matches and is ready, without mutating MongoDB.</summary>
    public static async Task ValidateAsync(
        IMongoCollection<BsonDocument> collection,
        IReadOnlyList<RequiredSearchIndex> required,
        Func<MongoException, Exception> mapInspectionException,
        CancellationToken cancellationToken)
    {
        foreach (RequiredSearchIndex index in required)
        {
            BsonDocument found = await MongoDBSearchIndexes
                .FindAsync(collection.SearchIndexes, index.Name, mapInspectionException, cancellationToken)
                .ConfigureAwait(false) ?? throw Missing(index);
            if (MongoDBSearchIndexes.IsBeingDeleted(found))
            {
                throw Missing(index);
            }

            index.Validate(found, true);
        }
    }

    private static MongoDBIndexNotReadyException BeingDeleted(RequiredSearchIndex index) =>
        new($"{index.Kind} index '{index.Name}' is being deleted; run EnsureIndexesAsync again once it is gone.");

    private static MongoDBIndexMissingException Missing(RequiredSearchIndex index) =>
        new($"{index.Kind} index '{index.Name}' is missing; run EnsureIndexesAsync.");

    private static MongoDBTimeoutException TimedOut(RequiredSearchIndex index, Exception cause) =>
        new($"{index.Kind} index '{index.Name}' was not ready before timeout.", cause);

    private static bool IsServiceStarting(Exception exception) =>
        exception is MongoDBUnavailableException { InnerException: { } cause } &&
        MongoDBSearchIndexes.IsSearchServiceStarting(cause);
}
