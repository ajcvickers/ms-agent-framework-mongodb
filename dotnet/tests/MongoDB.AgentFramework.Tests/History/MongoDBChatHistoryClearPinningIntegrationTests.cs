using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// The batched clear and the transaction pin their own read preference and write concern; a client whose defaults
/// differ (secondary reads, w:1) must not change what a clear or a save does.
/// </summary>
public sealed class MongoDBChatHistoryClearPinningIntegrationTests : IAsyncLifetime
{
    private readonly List<string> _databases = [];
    private MongoClient _admin = null!;

    public async ValueTask InitializeAsync()
    {
        await AtlasLocalFixture.EnsureStartedAsync();
        _admin = new MongoClient(MongoTestEnvironment.Uri);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (string database in _databases)
        {
            await _admin.DropDatabaseAsync(database);
        }

        _admin.Dispose();
    }

    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task ABatchedClearReadsThePrimaryAndDeletesWithMajorityWhateverTheClientDefaultsAre()
    {
        string database = MongoTestEnvironment.CreateDatabaseName("clearpin");
        _databases.Add(database);
        var recorder = new CommandRecorder { DatabaseName = database };
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(MongoTestEnvironment.Uri);
        settings.ReadPreference = ReadPreference.SecondaryPreferred;
        settings.WriteConcern = WriteConcern.W1;
        settings.ClusterConfigurator = builder =>
            builder.Subscribe<MongoDB.Driver.Core.Events.CommandStartedEvent>(recorder.Record);
        using var client = new MongoClient(settings);
        IMongoCollection<BsonDocument> collection =
            client.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        await using var provider = new MongoDBChatHistoryProvider(
            collection,
            new MongoDBChatHistoryProviderOptions { ApplicationId = "pin", AgentId = "agent", SessionId = "s" });
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync("s", [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        BsonDocument template = await collection.Find(new BsonDocument("_kind", "message")).SingleAsync();
        int total = MongoDBChatHistoryProvider.ClearBatchSize + 1;
        var clones = new List<BsonDocument>(total);
        for (int index = 1; index < total; index++)
        {
            BsonDocument clone = template.DeepClone().AsBsonDocument;
            clone["_id"] = $"seeded-{index}";
            clone["stable_message_id"] = $"seeded-{index}";
            clone["sequence"] = index + 1L;
            clones.Add(clone);
        }

        await collection.InsertManyAsync(clones);
        recorder.Clear();

        Assert.Equal(total, await provider.ClearMessagesAsync("s"));

        IReadOnlyList<string> commands = recorder.Commands;
        IReadOnlyList<BsonDocument> documents = recorder.Documents;
        for (int index = 0; index < commands.Count; index++)
        {
            if (commands[index] == "find")
            {
                Assert.True(
                    !documents[index].Contains("$readPreference") ||
                    documents[index]["$readPreference"]["mode"] == "primary",
                    "the batch lookup must read the primary");
            }
        }

        // The first delete is the outside-transaction batch: no transaction fields, majority write concern.
        int batchDelete = commands.ToList().IndexOf("delete");
        Assert.False(documents[batchDelete].Contains("txnNumber"));
        Assert.Equal("majority", documents[batchDelete]["writeConcern"]["w"].AsString);
        // Oldest first, so an interrupted clear leaves a contiguous suffix, and hinted to _id so each batch does not
        // examine the whole session.
        int batchFind = commands.ToList().IndexOf("find");
        Assert.Equal(new BsonDocument("sequence", 1), documents[batchFind]["sort"].AsBsonDocument);
        Assert.Equal(new BsonDocument("_id", 1), documents[batchDelete]["deletes"][0]["hint"].AsBsonDocument);
        // A read-only transaction checks support before the first delete; one removes the rest.
        Assert.Equal(2, commands.Count(static command => command == "commitTransaction"));
        Assert.Equal(
            "majority",
            documents[commands.ToList().LastIndexOf("commitTransaction")]["writeConcern"]["w"].AsString);
    }

    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task ASaveAndAClearWorkOnAClientWhoseDefaultReadPreferenceIsASecondary()
    {
        string database = MongoTestEnvironment.CreateDatabaseName("secondarypin");
        _databases.Add(database);
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(MongoTestEnvironment.Uri);
        settings.ReadPreference = ReadPreference.Secondary;
        using var client = new MongoClient(settings);
        IMongoCollection<BsonDocument> collection =
            client.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        await using var provider = new MongoDBChatHistoryProvider(
            collection,
            new MongoDBChatHistoryProviderOptions { ApplicationId = "pin", AgentId = "agent", SessionId = "s" });
        await provider.EnsureIndexesAsync();

        await provider.SaveMessagesAsync("s", [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);

        Assert.Equal(1, await provider.ClearMessagesAsync("s"));
    }
}
