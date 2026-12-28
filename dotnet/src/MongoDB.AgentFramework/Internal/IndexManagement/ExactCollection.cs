using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Internal.IndexManagement;

/// <summary>
/// Refuses a collection with a collation (R-121). The stores tell users, tenants and sessions apart by comparing their
/// names, and under any collation some names that differ are equal: in case, or in how an accent or an invisible character
/// is written. The collection's own collation is that of its <c>_id_</c> index, so a listing of the indexes shows it.
/// </summary>
internal static class ExactCollection
{
    /// <exception cref="MongoDBConfigurationException">The collection has a collation.</exception>
    public static void Require(
        IMongoCollection<BsonDocument> collection, IEnumerable<BsonDocument> indexes, string feature)
    {
        // The simple collation, which compares bytes, is not listed.
        if (indexes.Any(static index => index.GetValue("name", "") == "_id_" && index.Contains("collation")))
        {
            throw new MongoDBConfigurationException(
                $"MongoDB {feature} cannot use the collection '{collection.CollectionNamespace.CollectionName}': it was " +
                "created with a collation, under which MongoDB takes some different names for the same one, so that one " +
                "user could reach another's data. Use a collection without a collation; EnsureIndexesAsync creates one " +
                "when the collection does not exist.");
        }
    }
}
