using Microsoft.Agents.AI.Workflows;
using System.Text.Json;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>
/// The stores' unique indexes allow only a shard key that is a prefix of their fields. Every filter must carry those
/// fields: without them a read asks every shard, and before MongoDB 7.1 a findAndModify is refused (see
/// <c>MongoDBChatHistoryShardKeyTests</c>). These tests check the filters on the wire; they do not shard a collection.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
public sealed class MongoDBPersistenceShardKeyTests : IAsyncLifetime
{
    private RealDatabase _db = null!;

    public async ValueTask InitializeAsync() =>
        _db = await RealDatabase.ForSharedTestAsync(GetType(), "sessions", "checkpoints");

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    public async Task EverySessionFilterCarriesTheShardKey()
    {
        var recorder = new CommandRecorder { DatabaseName = _db.Name };
        using MongoClient client = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        var store = new MongoDBAgentSessionStore(
            client.GetDatabase(_db.Name).GetCollection<BsonDocument>("sessions"),
            new MongoDBAgentSessionStoreOptions { ApplicationId = "app", AgentId = "agent" });
        var agent = new FakeSessionAgent();
        MongoDBSessionIdentity identity = new("s", "user");

        MongoDBAgentSessionRecord created = await store.CreateAsync(identity, new TestSession(), agent);
        await store.SetAsync(identity, new TestSession(), agent, created.Version);
        await store.SetAsync(identity, new TestSession(), agent);
        Assert.NotNull(await store.GetAsync(identity, agent));
        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() => store.DeleteAsync(identity, created.Version));
        Assert.True(await store.DeleteAsync(identity));

        AssertEveryFilterHas(recorder, minimum: 6, "scope_discriminator", "session_id");
    }

    [Fact]
    public async Task EveryCheckpointFilterCarriesTheShardKey()
    {
        var recorder = new CommandRecorder { DatabaseName = _db.Name };
        using MongoClient client = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        var store = new MongoDBCheckpointStore(
            client.GetDatabase(_db.Name).GetCollection<BsonDocument>("checkpoints"),
            new MongoDBCheckpointStoreOptions
            {
                WorkflowId = "workflow",
            });
        JsonElement payload = JsonDocument.Parse("""{"step":1}""").RootElement;

        CheckpointInfo one = await store.CreateCheckpointAsync("s", payload);
        await store.CreateCheckpointAsync("s", payload, one);
        await store.RetrieveCheckpointAsync("s", one);
        Assert.Equal(2, (await store.RetrieveIndexAsync("s")).Count());
        Assert.Equal(2, await store.DeleteCheckpointsAsync("s"));

        AssertEveryFilterHas(recorder, minimum: 6, "tenant_id", "workflow_id", "session_id");
        // The store works: the counter written through the longer filter still counts.
        await store.CreateCheckpointAsync("s", payload);
        BsonDocument third = await client.GetDatabase(_db.Name).GetCollection<BsonDocument>("checkpoints")
            .Find(new BsonDocument("doc_type", "checkpoint")).SingleAsync();
        Assert.Equal(3L, third["sequence"].ToInt64());
    }

    private static void AssertEveryFilterHas(CommandRecorder recorder, int minimum, params string[] fields)
    {
        BsonDocument[] filters = [.. recorder.Documents.SelectMany(Filters)];
        Assert.True(filters.Length >= minimum, $"Only {filters.Length} filters were sent.");
        Assert.All(filters, filter => Assert.All(fields, field => Assert.True(filter.TryGetValue(field, out BsonValue value) && !value.IsBsonDocument, $"No {field} value in {filter}")));
    }

    private static IEnumerable<BsonDocument> Filters(BsonDocument command) =>
        command.GetElement(0).Name switch
        {
            "find" => [command["filter"].AsBsonDocument],
            "findAndModify" => [command["query"].AsBsonDocument],
            "update" => command["updates"].AsBsonArray.Select(static update => update["q"].AsBsonDocument),
            "delete" => command["deletes"].AsBsonArray.Select(static delete => delete["q"].AsBsonDocument),
            _ => [],
        };
}
