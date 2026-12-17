using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// The unique History indexes allow only a shard key prefixed by { scope_discriminator, session_id }. Before MongoDB 7.1
/// a sharded findAndModify must target a single shard, so a counter upsert filtered on _id alone fails with
/// ShardKeyNotFound on such a collection once its chunks sit on two shards (every save fails; verified on 7.0.40).
/// These tests check the filter the provider sends; they do not shard a collection (sharded behavior was run by hand, L-041
/// and L-043).
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryShardKeyTests : IAsyncLifetime
{
    private RealDatabase _db = null!;

    public async ValueTask InitializeAsync() =>
        _db = await HistoryRealServerTestBase.OpenSharedAsync(GetType());

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    public async Task CounterWritesCarryTheShardKeyPrefix()
    {
        string database = _db.Name;
        var recorder = new CommandRecorder { DatabaseName = database };
        using MongoClient recording = RecordingClients.Create(
            MongoTestEnvironment.Uri, recorder);
        IMongoCollection<BsonDocument> collection =
            recording.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        await using var provider = new MongoDBChatHistoryProvider(
            collection, new MongoDBChatHistoryProviderOptions { ApplicationId = "a", AgentId = "g", SessionId = "s" });
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync("s", [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        await collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_kind", "sequence"),
            Builders<BsonDocument>.Update.Set("sequence", 0L));
        recorder.Clear();

        await provider.SaveMessagesAsync("s", [new ChatMessage(ChatRole.User, "b") { MessageId = "b" }]); // repairs

        BsonDocument[] counterWrites = recorder.Documents.Where(d => d.Contains("findAndModify")).ToArray();
        Assert.Equal(3, counterWrites.Length); // allocation, repair, allocation on the retry
        foreach (BsonDocument write in counterWrites)
        {
            BsonDocument query = write["query"].AsBsonDocument;
            Assert.True(query.Contains("scope_discriminator") && query.Contains("session_id"), query.ToJson());
        }
    }
}
