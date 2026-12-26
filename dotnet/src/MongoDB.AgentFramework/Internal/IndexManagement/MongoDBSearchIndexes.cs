using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Search;

namespace MongoDB.AgentFramework.Internal.IndexManagement;

/// <summary>
/// Shared low-level <see cref="IMongoSearchIndexManager"/> mechanics -- find, list, idempotent create, idempotent
/// drop, update, and status classification -- used by both the existing <see cref="MongoDBMemoryProvider"/>/
/// <see cref="MongoDBRetriever"/> validate/ensure methods and the new <see cref="MongoDBMemoryIndexManager"/>/
/// <see cref="MongoDBRetrieverIndexManager"/> facades, so this driver-calling code exists exactly once. Every method
/// that can fail accepts a <c>mapException</c> delegate so each caller preserves its own established exception
/// type for a given failure (for example Memory wraps index-inspection failures as
/// <see cref="MongoDBRetrievalException"/>, while RAG wraps the same failure as <see cref="MongoDBCapabilityException"/>
/// because an unsupported <c>$listSearchIndexes</c> is itself a deployment capability gap for RAG). A
/// connection failure is the exception: it is a <see cref="MongoDBUnavailableException"/> everywhere.
/// </summary>
internal static class MongoDBSearchIndexes
{
    /// <summary>Finds a single named index, or <see langword="null"/> if it does not exist.</summary>
    public static async Task<BsonDocument?> FindAsync(
        IMongoSearchIndexManager manager,
        string indexName,
        Func<MongoException, Exception> mapException,
        CancellationToken cancellationToken)
    {
        try
        {
            using IAsyncCursor<BsonDocument> cursor = await manager
                .ListAsync(indexName, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                BsonDocument? match = cursor.Current.FirstOrDefault(
                    index => index.GetValue("name", "").AsString == indexName);
                if (match is not null)
                {
                    return match;
                }
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsConnectionFailure(exception))
        {
            throw ConnectionFailure(exception);
        }
        catch (MongoException exception)
        {
            throw mapException(exception);
        }
    }

    /// <summary>Lists every Search/Vector Search index on the collection, never mutating MongoDB.</summary>
    public static async Task<IReadOnlyList<BsonDocument>> ListAllAsync(
        IMongoSearchIndexManager manager,
        Func<MongoException, Exception> mapException,
        CancellationToken cancellationToken)
    {
        try
        {
            using IAsyncCursor<BsonDocument> cursor = await manager
                .ListAsync(name: null, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var results = new List<BsonDocument>();
            while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                results.AddRange(cursor.Current);
            }

            return results;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsConnectionFailure(exception))
        {
            throw ConnectionFailure(exception);
        }
        catch (MongoException exception)
        {
            throw mapException(exception);
        }
    }

    /// <summary>
    /// Creates <paramref name="model"/>, treating a concurrent creator having already created the identically
    /// named index as a successful no-op (idempotent Ensure) rather than surfacing an "already exists" failure --
    /// the desired end state was already achieved. A missing collection is created first, because the server only
    /// accepts a search index on a collection that exists. That happens only after the server has reported it missing,
    /// so an identity that may manage search indexes but not create collections is unaffected when it is there.
    /// </summary>
    public static async Task CreateAsync(
        IMongoCollection<BsonDocument> collection,
        CreateSearchIndexModel model,
        Func<MongoException, Exception> mapException,
        CancellationToken cancellationToken)
    {
        bool collectionMissing = false;
        await CreateCoreAsync(
            collection.SearchIndexes,
            model,
            static _ => null,
            exception =>
            {
                collectionMissing = IsCollectionMissing(exception);
                return collectionMissing ? null : mapException(exception);
            },
            cancellationToken).ConfigureAwait(false);
        if (!collectionMissing)
        {
            return;
        }

        await CreateCollectionAsync(collection, mapException, cancellationToken).ConfigureAwait(false);
        await CreateCoreAsync(collection.SearchIndexes, model, static _ => null, mapException, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Creates the collection; a concurrent caller having created it first is a successful no-op.</summary>
    private static async Task CreateCollectionAsync(
        IMongoCollection<BsonDocument> collection,
        Func<MongoException, Exception> mapException,
        CancellationToken cancellationToken)
    {
        try
        {
            await collection.Database
                .CreateCollectionAsync(collection.CollectionNamespace.CollectionName, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (MongoCommandException exception) when (exception.Code == 48)
        {
            // NamespaceExists.
        }
        catch (Exception exception) when (IsConnectionFailure(exception))
        {
            throw ConnectionFailure(exception);
        }
        catch (MongoException exception)
        {
            throw mapException(exception);
        }
    }

    /// <summary>
    /// Shared create mechanics for both the idempotent <see cref="CreateAsync"/> (used by <see cref="EnsureAsync"/>)
    /// and the non-idempotent <see cref="CreateOnlyAsync"/>: both issue the same driver call and both map every
    /// other failure identically, differing only in how an "already exists" race is handled --
    /// <paramref name="onAlreadyExists"/> returning <see langword="null"/> swallows it as a successful no-op
    /// (<see cref="CreateAsync"/>'s contract); returning a non-null exception surfaces it instead
    /// (<see cref="CreateOnlyAsync"/>'s contract, since a caller that explicitly asked to create-only must be told
    /// something was already there rather than silently proceeding). <paramref name="mapException"/> may also return
    /// <see langword="null"/> to handle a failure itself, which <see cref="CreateAsync"/> does for a missing collection.
    /// </summary>
    private static async Task CreateCoreAsync(
        IMongoSearchIndexManager manager,
        CreateSearchIndexModel model,
        Func<MongoException, Exception?> onAlreadyExists,
        Func<MongoException, Exception?> mapException,
        CancellationToken cancellationToken)
    {
        try
        {
            await manager.CreateOneAsync(model, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsConnectionFailure(exception))
        {
            throw ConnectionFailure(exception);
        }
        catch (MongoException exception)
        {
            Exception? mapped = IsAlreadyExists(exception) ? onAlreadyExists(exception) : mapException(exception);
            if (mapped is not null)
            {
                throw mapped;
            }
        }
    }

    /// <summary>
    /// The explicit, non-idempotent create-only operation (docs/spec/features/index-management.md lists
    /// <c>create index</c> as distinct from <c>ensure expected definition</c>): fails immediately via
    /// <paramref name="alreadyExistsException"/> if the index already exists (checked both before attempting the
    /// driver call, and -- since a concurrent creator could win the race in between -- again if the driver call
    /// itself reports "already exists"), and otherwise creates it. After any successful create, this always
    /// re-inspects the index and calls <paramref name="validateFinal"/> on its final state before returning it, so
    /// the newly created index is proven to actually match the expected definition rather than merely having
    /// been accepted by the server.
    /// </summary>
    public static async Task<BsonDocument> CreateOnlyAsync(
        IMongoSearchIndexManager manager,
        string indexName,
        SearchIndexType type,
        BsonDocument definitionDocument,
        Action<BsonDocument> validateFinal,
        Func<Exception?, Exception> alreadyExistsException,
        Func<MongoException, Exception> mapCreateException,
        Func<MongoException, Exception> mapInspectionException,
        CancellationToken cancellationToken)
    {
        BsonDocument? existing = await FindAsync(manager, indexName, mapInspectionException, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            throw alreadyExistsException(null);
        }

        await CreateCoreAsync(
            manager,
            new CreateSearchIndexModel(indexName, type, definitionDocument),
            onAlreadyExists: raceException => alreadyExistsException(raceException),
            mapCreateException,
            cancellationToken).ConfigureAwait(false);

        BsonDocument finalIndex = await RequireReinspectedAsync(
            manager, indexName, mapInspectionException, cancellationToken).ConfigureAwait(false);
        validateFinal(finalIndex);
        return finalIndex;
    }

    /// <summary>
    /// Creates the index if it is missing (and its collection, see <see cref="CreateAsync"/>), and then validates whatever
    /// is there: an index that existed, the new one, or one that another caller created first. It never changes an existing
    /// index. That index can have settings this package does not know (analyzers, more fields, quantization), and an update
    /// replaces the whole definition, so changing one stays the caller's decision.
    /// </summary>
    /// <param name="collection">The collection the index belongs to.</param>
    /// <param name="indexName">The index name.</param>
    /// <param name="type">The type of a created index.</param>
    /// <param name="definitionDocument">The definition of a created index.</param>
    /// <param name="checkIndexType">Returns the index's type when it is not the expected one, otherwise null.</param>
    /// <param name="validateFinal">Throws when the index does not match or its build failed.</param>
    /// <param name="updateMethod">The public method that replaces the definition, for the message about an index that differs.</param>
    /// <param name="mapCreateException">Maps a failed create.</param>
    /// <param name="mapInspectionException">Maps a failed listing.</param>
    /// <param name="cancellationToken">Cancels the calls.</param>
    public static async Task<BsonDocument> EnsureAsync(
        IMongoCollection<BsonDocument> collection,
        string indexName,
        SearchIndexType type,
        BsonDocument definitionDocument,
        Func<BsonDocument, string?> checkIndexType,
        Action<BsonDocument> validateFinal,
        string updateMethod,
        Func<MongoException, Exception> mapCreateException,
        Func<MongoException, Exception> mapInspectionException,
        CancellationToken cancellationToken)
    {
        IMongoSearchIndexManager manager = collection.SearchIndexes;
        BsonDocument? index = await FindAsync(manager, indexName, mapInspectionException, cancellationToken)
            .ConfigureAwait(false);
        if (index is null)
        {
            await CreateAsync(
                collection,
                new CreateSearchIndexModel(indexName, type, definitionDocument),
                mapCreateException,
                cancellationToken).ConfigureAwait(false);
            index = await RequireReinspectedAsync(manager, indexName, mapInspectionException, cancellationToken)
                .ConfigureAwait(false);
        }

        try
        {
            validateFinal(index);
        }
        catch (MongoDBIndexMismatchException exception) when (checkIndexType(index) is null)
        {
            throw new MongoDBIndexMismatchException(
                $"{exception.Message.TrimEnd('.')}. An existing index is never changed here, because it may have settings of its own: " +
                $"change it yourself, or call {updateMethod} to replace its whole definition.");
        }

        return index;
    }

    /// <summary>Re-finds an index that a create/update attempt was just made against, failing actionably if it vanished.</summary>
    private static async Task<BsonDocument> RequireReinspectedAsync(
        IMongoSearchIndexManager manager,
        string indexName,
        Func<MongoException, Exception> mapInspectionException,
        CancellationToken cancellationToken) =>
        await FindAsync(manager, indexName, mapInspectionException, cancellationToken).ConfigureAwait(false) ??
        throw new MongoDBIndexMissingException(
            $"Index '{indexName}' was created or updated but could not be re-inspected afterward.");

    /// <summary>
    /// Drops <paramref name="indexName"/>, treating the index already being absent (for example a concurrent drop,
    /// or the index never having existed) as a successful no-op rather than surfacing a "not found" failure.
    /// </summary>
    public static async Task DropAsync(
        IMongoSearchIndexManager manager,
        string indexName,
        Func<MongoException, Exception> mapException,
        CancellationToken cancellationToken)
    {
        try
        {
            await manager.DropOneAsync(indexName, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (MongoException exception) when (IsNotFound(exception))
        {
            // Already absent; dropping a missing index is a successful no-op.
        }
        catch (Exception exception) when (IsConnectionFailure(exception))
        {
            throw ConnectionFailure(exception);
        }
        catch (MongoException exception)
        {
            throw mapException(exception);
        }
    }

    /// <summary>Replaces an existing index's definition. Not idempotent-tolerant: a missing index is an error.</summary>
    public static async Task UpdateAsync(
        IMongoSearchIndexManager manager,
        string indexName,
        BsonDocument definition,
        Func<MongoException, Exception> mapException,
        CancellationToken cancellationToken)
    {
        try
        {
            await manager.UpdateAsync(indexName, definition, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsConnectionFailure(exception))
        {
            throw ConnectionFailure(exception);
        }
        catch (MongoException exception)
        {
            throw mapException(exception);
        }
    }

    /// <summary>
    /// Whether the driver could not reach the server or lost its connection. A failed server selection is a
    /// <see cref="TimeoutException"/>, not a <see cref="MongoException"/>. Such a failure says nothing about the index or
    /// the deployment, so no caller's own mapping sees it.
    /// </summary>
    public static bool IsConnectionFailure(Exception exception) =>
        exception is TimeoutException or MongoConnectionException or MongoConnectionPoolPausedException ||
        IsSearchServiceStarting(exception);

    /// <summary>
    /// The server's answer while its search service is not up yet, as on a new Atlas Local container. It says nothing
    /// about what the deployment supports.
    /// </summary>
    public static bool IsSearchServiceStarting(Exception exception) =>
        exception is MongoCommandException command &&
        command.ErrorMessage?.Contains(
            "Error connecting to Search Index Management service", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The exception for a failure <see cref="IsConnectionFailure"/> recognises.</summary>
    public static MongoDBUnavailableException ConnectionFailure(Exception exception) =>
        new(
            IsSearchServiceStarting(exception)
                ? "The deployment's search service is not reachable yet; see the inner exception."
                : "Could not connect to MongoDB, or the connection was lost; see the inner exception.",
            exception);

    /// <summary>
    /// Classifies an inspected index document's lifecycle status. A <see langword="null"/> <paramref name="index"/>
    /// (not found) classifies as <see cref="MongoDBIndexStatus.Missing"/>.
    /// </summary>
    public static MongoDBIndexStatus Classify(BsonDocument? index)
    {
        if (index is null)
        {
            return MongoDBIndexStatus.Missing;
        }

        string status = index.GetValue("status", "").AsString;
        if (string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase))
        {
            return MongoDBIndexStatus.Failed;
        }

        if (!string.Equals(status, "READY", StringComparison.OrdinalIgnoreCase))
        {
            return MongoDBIndexStatus.Building;
        }

        return index.GetValue("queryable", false).ToBoolean()
            ? MongoDBIndexStatus.Ready
            : MongoDBIndexStatus.ReadyNotQueryable;
    }

    /// <summary>Gets an inspected index's definition document (<c>latestDefinition</c>, falling back to <c>definition</c>).</summary>
    public static BsonDocument GetDefinition(BsonDocument index) =>
        index.GetValue("latestDefinition", index.GetValue("definition", new BsonDocument())).AsBsonDocument;

    /// <summary>
    /// Detects a server command failure indicating the index already exists (server error code 68/"IndexAlreadyExists",
    /// or an equivalent error message), used to make index creation idempotent under concurrent callers.
    /// </summary>
    public static bool IsAlreadyExists(Exception exception) =>
        exception is MongoCommandException command &&
        (command.Code == 68 ||
         (command.CodeName is { } codeName && codeName.Contains("AlreadyExists", StringComparison.OrdinalIgnoreCase)) ||
         (command.ErrorMessage is { } message &&
          (message.Contains("already exists", StringComparison.OrdinalIgnoreCase) ||
           // The loser of two overlapping creates of the same index on Atlas Local says this instead.
           message.Contains("duplicate index names", StringComparison.OrdinalIgnoreCase))));

    /// <summary>
    /// Detects the server rejecting an index because its collection does not exist (server error code
    /// 26/"NamespaceNotFound", or an equivalent error message). Narrower than <see cref="IsNotFound"/>, which any
    /// missing thing satisfies: only a missing collection may lead to creating one.
    /// </summary>
    public static bool IsCollectionMissing(Exception exception) =>
        exception is MongoCommandException command &&
        (command.Code == 26 ||
         string.Equals(command.CodeName, "NamespaceNotFound", StringComparison.OrdinalIgnoreCase) ||
         (command.ErrorMessage is { } message &&
          message.Contains("collection", StringComparison.OrdinalIgnoreCase) &&
          message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Detects a server command failure indicating the index does not exist, used to make index dropping
    /// idempotent regardless of whether it was ever created.
    /// </summary>
    public static bool IsNotFound(Exception exception) =>
        exception is MongoCommandException command &&
        ((command.CodeName is { } codeName && codeName.Contains("NotFound", StringComparison.OrdinalIgnoreCase)) ||
         (command.ErrorMessage is { } message &&
          (message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
           message.Contains("does not exist", StringComparison.OrdinalIgnoreCase))));

    /// <summary>
    /// Detects a server command failure indicating the connected identity lacks the privileges required for the
    /// attempted index operation (server error code 13/"Unauthorized", or an equivalent error message), surfaced
    /// distinctly via <see cref="MongoDBIndexPrivilegeException"/> rather than a generic deployment error.
    /// </summary>
    public static bool IsUnauthorized(Exception exception) =>
        exception is MongoCommandException command &&
        (command.Code == 13 ||
         string.Equals(command.CodeName, "Unauthorized", StringComparison.OrdinalIgnoreCase) ||
         (command.ErrorMessage is { } message && message.Contains("not authorized", StringComparison.OrdinalIgnoreCase)));
}
