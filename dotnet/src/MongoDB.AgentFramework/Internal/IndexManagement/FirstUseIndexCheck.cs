using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Internal.IndexManagement;

/// <summary>
/// Makes a store that was never set up say so at its first use. Without its ordinary indexes nothing is unique and
/// nothing expires, and nothing else would say a word. Only their presence by name is checked, once: definitions are
/// for <see cref="IMongoDBIndexSetup.ValidateIndexesAsync"/>. The same listing shows a collection that cannot be used
/// (<see cref="ExactCollection"/>).
/// </summary>
internal sealed class FirstUseIndexCheck
{
    /// <summary>
    /// Checks nothing. The stores' internal constructors, which only tests use, keep it: a collection that stands in
    /// for MongoDB has no indexes to list.
    /// </summary>
    public static FirstUseIndexCheck None { get; } = new();

    private readonly IMongoCollection<BsonDocument> _collection = null!;
    private readonly Func<IEnumerable<CreateIndexModel<BsonDocument>>> _required = null!;
    private readonly string _feature = null!;

    // A successful look is remembered; a failed one is not, so that setup can happen while the application runs.
    private volatile bool _present;

    private FirstUseIndexCheck() => _present = true;

    public FirstUseIndexCheck(
        IMongoCollection<BsonDocument> collection,
        Func<IEnumerable<CreateIndexModel<BsonDocument>>> required,
        string feature)
    {
        _collection = collection;
        _required = required;
        _feature = feature;
    }

    /// <summary>Called once the indexes have been created.</summary>
    public void MarkPresent() => _present = true;

    /// <summary>Throws when an index is missing, or the collection has a collation.</summary>
    /// <param name="write">Whether a failed listing is reported as a failure to store or to read.</param>
    /// <param name="cancellationToken">Cancels the listing.</param>
    public async Task RequireAsync(bool write, CancellationToken cancellationToken)
    {
        if (_present)
        {
            return;
        }

        var indexes = new List<BsonDocument>();
        try
        {
            using IAsyncCursor<BsonDocument> cursor =
                await _collection.Indexes.ListAsync(cancellationToken).ConfigureAwait(false);
            while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                indexes.AddRange(cursor.Current);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // An identity that may use the documents but not list the indexes is left to work.
        catch (MongoException exception) when (MongoDBSearchIndexes.IsUnauthorized(exception))
        {
            _present = true;
            return;
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            string message = $"MongoDB {_feature} index check failed.";
            throw write
                ? DriverFailure.Persistence(message, exception)
                : DriverFailure.Retrieval(message, exception);
        }

        ExactCollection.Require(_collection, indexes, _feature);
        var names = new HashSet<string>(
            indexes.Select(static index => index.GetValue("name", "").AsString), StringComparer.Ordinal);
        foreach (CreateIndexModel<BsonDocument> index in _required())
        {
            if (!names.Contains(index.Options.Name))
            {
                throw new MongoDBIndexMissingException(
                    $"MongoDB {_feature} has not been set up: the index '{index.Options.Name}' is missing from " +
                    $"'{_collection.CollectionNamespace.CollectionName}'; run EnsureIndexesAsync once, with an " +
                    "identity that may create indexes.");
            }
        }

        _present = true;
    }
}
