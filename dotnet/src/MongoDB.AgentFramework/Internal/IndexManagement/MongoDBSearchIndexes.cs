using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Search;

namespace MongoDB.AgentFramework.Internal.IndexManagement;

/// <summary>
/// Shared low-level <see cref="IMongoSearchIndexManager"/> mechanics -- find, idempotent create and status
/// classification -- used by <see cref="MongoDBMemoryProvider"/> and <see cref="MongoDBRetriever"/>. Every method
/// that can fail accepts a <c>mapException</c> delegate so each caller preserves its own established exception
/// type for a given failure (for example Memory wraps index-inspection failures as
/// <see cref="MongoDBRetrievalException"/>, while RAG wraps the same failure as <see cref="MongoDBCapabilityException"/>
/// because an unsupported <c>$listSearchIndexes</c> is itself a deployment capability gap for RAG). A
/// connection failure is the exception: it is a <see cref="MongoDBUnavailableException"/> everywhere.
/// </summary>
internal static class MongoDBSearchIndexes
{
    /// <summary>
    /// Finds a single named index, or <see langword="null"/> if it does not exist, which the server can also say by
    /// listing it as <c>DOES_NOT_EXIST</c>.
    /// </summary>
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
                    index => index.GetValue("name", "").AsString == indexName && !HasStatus(index, "DOES_NOT_EXIST"));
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

    /// <summary>
    /// Creates <paramref name="model"/>, treating a concurrent creator having already created the identically
    /// named index as a successful no-op (idempotent Ensure) rather than surfacing an "already exists" failure --
    /// the desired end state was already achieved. A missing collection is created first, because the server only
    /// accepts a search index on a collection that exists. That happens only after the server has reported it missing,
    /// so an identity that may manage search indexes but not create collections is unaffected when it is there.
    /// </summary>
    /// <returns>Whether this call created it. When not, the one that exists can be a rival's or one that is being deleted.</returns>
    public static async Task<bool> CreateAsync(
        IMongoCollection<BsonDocument> collection,
        CreateSearchIndexModel model,
        Func<MongoException, Exception> mapException,
        CancellationToken cancellationToken)
    {
        bool collectionMissing = false;
        bool created = await CreateCoreAsync(
            collection.SearchIndexes,
            model,
            exception =>
            {
                collectionMissing = IsCollectionMissing(exception);
                return collectionMissing ? null : mapException(exception);
            },
            cancellationToken).ConfigureAwait(false);
        if (!collectionMissing)
        {
            return created;
        }

        await CreateCollectionAsync(collection, mapException, cancellationToken).ConfigureAwait(false);
        return await CreateCoreAsync(collection.SearchIndexes, model, mapException, cancellationToken)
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
    /// Makes the driver call. An "already exists" answer is a successful no-op: another caller created the index first.
    /// <paramref name="mapException"/> may return <see langword="null"/> to handle a failure itself, which
    /// <see cref="CreateAsync"/> does for a missing collection.
    /// </summary>
    private static async Task<bool> CreateCoreAsync(
        IMongoSearchIndexManager manager,
        CreateSearchIndexModel model,
        Func<MongoException, Exception?> mapException,
        CancellationToken cancellationToken)
    {
        try
        {
            await manager.CreateOneAsync(model, cancellationToken).ConfigureAwait(false);
            return true;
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
            if (!IsAlreadyExists(exception) && mapException(exception) is { } mapped)
            {
                throw mapped;
            }

            return false;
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
    /// (not found) classifies as <see cref="MongoDBIndexStatus.Missing"/>, and so does one that is being deleted: it will
    /// never answer again.
    /// </summary>
    public static MongoDBIndexStatus Classify(BsonDocument? index)
    {
        if (index is null || IsBeingDeleted(index))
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

    /// <summary>
    /// Whether the server is still deleting the index. It answers no searches any more, and its name is not free yet.
    /// </summary>
    public static bool IsBeingDeleted(BsonDocument index) => HasStatus(index, "DELETING");

    private static bool HasStatus(BsonDocument index, string status) =>
        string.Equals(index.GetValue("status", "").AsString, status, StringComparison.OrdinalIgnoreCase);

    /// <summary>Gets an inspected index's definition document (<c>latestDefinition</c>, falling back to <c>definition</c>).</summary>
    public static BsonDocument GetDefinition(BsonDocument index) =>
        index.GetValue("latestDefinition", index.GetValue("definition", new BsonDocument())).AsBsonDocument;

    /// <summary>
    /// Gets the definitions that searches are answered from, one for each search process. While a changed index is built, and
    /// when that failed, it is the one before the change. A listing that does not say has only the latest.
    /// </summary>
    public static IReadOnlyList<BsonDocument> GetAnsweringDefinitions(BsonDocument index)
    {
        BsonDocument[] answering = index.GetValue("statusDetail", BsonNull.Value) is BsonArray details
            ? details.OfType<BsonDocument>()
                .Select(static detail => detail.GetValue("mainIndex", BsonNull.Value))
                .OfType<BsonDocument>()
                .Select(static main => main.GetValue("definition", BsonNull.Value))
                .OfType<BsonDocument>()
                .ToArray()
            : [];
        return answering.Length > 0 ? answering : [GetDefinition(index)];
    }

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
    /// 26/"NamespaceNotFound", or an equivalent error message). Only a missing collection, not any missing thing,
    /// may lead to creating one.
    /// </summary>
    public static bool IsCollectionMissing(Exception exception) =>
        exception is MongoCommandException command &&
        (command.Code == 26 ||
         string.Equals(command.CodeName, "NamespaceNotFound", StringComparison.OrdinalIgnoreCase) ||
         (command.ErrorMessage is { } message &&
          message.Contains("collection", StringComparison.OrdinalIgnoreCase) &&
          message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)));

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
