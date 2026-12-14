using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// A large history seeded with direct bulk inserts: copies of a message the provider wrote, so the provider reads them
/// as its own. Much faster than saving thousands of messages through the provider.
/// </summary>
internal static class LargeHistory
{
    private const int ChunkSize = 5_000;

    /// <summary>
    /// Copies the session's one stored message to sequences 2..<paramref name="total"/> and raises its counter to
    /// <paramref name="total"/>, as if the provider had saved them all.
    /// </summary>
    public static async Task SeedAsync(IMongoCollection<BsonDocument> collection, int total, Random? random = null)
    {
        BsonDocument message = await collection.Find(new BsonDocument("_kind", "message")).SingleAsync();
        await InsertAsync(collection, Copies(message, total, random));
        await collection.UpdateOneAsync(
            new BsonDocument("_kind", "sequence"),
            Builders<BsonDocument>.Update.Set("sequence", (long)total));
    }

    /// <summary>
    /// Copies of <paramref name="message"/> at sequences 2..<paramref name="total"/>. With <paramref name="random"/>
    /// the ids are random and the copies are shuffled, so neither id order nor insertion order is sequence order.
    /// </summary>
    public static List<BsonDocument> Copies(BsonDocument message, int total, Random? random = null)
    {
        var copies = new List<BsonDocument>(Math.Max(total - 1, 0));
        for (int index = 1; index < total; index++)
        {
            string id = random is null ? $"seeded-{index}" : $"{random.Next():x8}-{index}";
            BsonDocument copy = message.DeepClone().AsBsonDocument;
            copy["_id"] = id;
            copy["stable_message_id"] = id;
            copy["message_id"] = id;
            copy["sequence"] = index + 1L;
            copies.Add(copy);
        }

        return random is null ? copies : copies.OrderBy(_ => random.Next()).ToList();
    }

    public static async Task InsertAsync(IMongoCollection<BsonDocument> collection, IReadOnlyList<BsonDocument> documents)
    {
        for (int start = 0; start < documents.Count; start += ChunkSize)
        {
            await collection.InsertManyAsync(documents.Skip(start).Take(ChunkSize));
        }
    }
}
