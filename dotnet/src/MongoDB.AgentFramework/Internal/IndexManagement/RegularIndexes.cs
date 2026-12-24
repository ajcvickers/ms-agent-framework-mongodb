using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Internal.IndexManagement;

/// <summary>
/// Creates and validates a store's ordinary (not search) indexes from one list of definitions, so what is validated is
/// always what is created.
/// </summary>
internal static class RegularIndexes
{
    /// <summary>Creates the indexes that are missing, and the collection if that is missing too.</summary>
    public static async Task<IReadOnlyList<string>> EnsureAsync(
        IMongoCollection<BsonDocument> collection,
        IReadOnlyList<CreateIndexModel<BsonDocument>> definitions,
        string feature,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return (await collection.Indexes.CreateManyAsync(definitions, cancellationToken).ConfigureAwait(false))
                .ToArray();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw new MongoDBPersistenceException($"MongoDB {feature} index provisioning failed.", exception);
        }
    }

    /// <summary>Checks that every index exists and has its definition, without mutating MongoDB.</summary>
    public static async Task ValidateAsync(
        IMongoCollection<BsonDocument> collection,
        IReadOnlyList<CreateIndexModel<BsonDocument>> definitions,
        string feature,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var indexes = new List<BsonDocument>();
        try
        {
            using IAsyncCursor<BsonDocument> cursor =
                await collection.Indexes.ListAsync(cancellationToken).ConfigureAwait(false);
            while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                indexes.AddRange(cursor.Current);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw new MongoDBRetrievalException($"MongoDB {feature} index validation failed.", exception);
        }

        foreach (CreateIndexModel<BsonDocument> definition in definitions)
        {
            string name = definition.Options.Name;
            BsonDocument index = indexes.FirstOrDefault(candidate => candidate.GetValue("name", "") == name)
                ?? throw new MongoDBIndexMissingException(
                    $"Required regular index '{name}' is missing; run EnsureIndexesAsync.");
            if (Difference(index, definition) is { } difference)
            {
                throw new MongoDBIndexMismatchException(
                    $"Regular index '{name}' does not match the required {feature} definition: {difference}.");
            }
        }
    }

    /// <summary>The first property of the index that is not as defined, by its name in MongoDB.</summary>
    private static string? Difference(BsonDocument index, CreateIndexModel<BsonDocument> definition)
    {
        var args = new RenderArgs<BsonDocument>(BsonDocumentSerializer.Instance, BsonSerializer.SerializerRegistry);
        var options = (CreateIndexOptions<BsonDocument>)definition.Options;
        BsonDocument keys = definition.Keys.Render(args);
        // Names in order; the directions as numbers, because the legacy shell stores them as doubles.
        if (!index.TryGetValue("key", out BsonValue actual) ||
            !actual.IsBsonDocument ||
            !actual.AsBsonDocument.Names.SequenceEqual(keys.Names, StringComparer.Ordinal) ||
            !actual.AsBsonDocument.Values.Select(Direction).SequenceEqual(keys.Values.Select(Direction)))
        {
            return "keys";
        }

        if (index.GetValue("unique", false).ToBoolean() != (options.Unique ?? false))
        {
            return "unique";
        }

        if (index.GetValue("sparse", false).ToBoolean() != (options.Sparse ?? false))
        {
            return "sparse";
        }

        if (index.GetValue("partialFilterExpression", BsonNull.Value) !=
            ((BsonValue?)options.PartialFilterExpression?.Render(args) ?? BsonNull.Value))
        {
            return "partialFilterExpression";
        }

        return ExpiresAfter(index) == options.ExpireAfter?.TotalSeconds ? null : "expireAfterSeconds";
    }

    // Null for a text, hashed or other special key.
    private static double? Direction(BsonValue value) => value.IsNumeric ? value.ToDouble() : null;

    private static double? ExpiresAfter(BsonDocument index) =>
        index.TryGetValue("expireAfterSeconds", out BsonValue seconds) && seconds.IsNumeric ? seconds.ToDouble() : null;
}
