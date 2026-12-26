using Microsoft.Agents.AI.Workflows;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Driver;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.Persistence;

public sealed class MongoDBCheckpointStoreIntegrationTests : IAsyncLifetime
{
    private const string CollectionName = "checkpoints";

    private RealDatabase _db = null!;

    public async ValueTask InitializeAsync() =>
        _db = await RealDatabase.ForSharedTestAsync(GetType(), CollectionName);

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    // A client default read concern of "available" or "linearizable" is rejected inside a transaction unless the
    // transaction pins its own.
    [Theory]
    [Trait("Category", "integration-persistence")]
    [Trait("Category", "Integration")]
    [InlineData("available")]
    [InlineData("linearizable")]
    public async Task ASaveSucceedsOnAClientWhoseDefaultReadConcernIsNotAllowedInATransaction(string level)
    {
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(MongoTestEnvironment.Uri);
        settings.ReadConcern = new ReadConcern(level == "available" ? ReadConcernLevel.Available : ReadConcernLevel.Linearizable);
        using var client = new MongoClient(settings);
        var store = new MongoDBCheckpointStore(
            client.GetDatabase(_db.Name).GetCollection<MongoDB.Bson.BsonDocument>(CollectionName),
            new MongoDBCheckpointStoreOptions
            {
                TenantId = "tenant",
                WorkflowId = "workflow",
            });

        CheckpointInfo saved = await store.CreateCheckpointAsync(
            "run", JsonDocument.Parse("""{"step":1}""").RootElement);

        Assert.Equal([saved], await store.RetrieveIndexAsync("run"));
    }

    [Fact]
    [Trait("Category", "integration-persistence")]
    [Trait("Category", "Integration")]
    [FreshDatabase("It creates the store's indexes, which the shared database's structure check would report.")]
    public async Task ExactRoundTripLineageTtlAndAuthorizedCleanup()
    {
        IMongoCollection<MongoDB.Bson.BsonDocument> collection = _db.Collection(CollectionName);

        static MongoDBCheckpointStoreOptions Options(string tenantId) =>
            new()
            {
                TenantId = tenantId,
                WorkflowId = "integration-persistence-workflow",
                Retention = TimeSpan.FromDays(1),
            };

        var store = new MongoDBCheckpointStore(collection, Options("tenant-a"));
        var otherTenant = new MongoDBCheckpointStore(collection, Options("tenant-b"));
        await store.EnsureIndexesAsync();
        await store.ValidateIndexesAsync();

        JsonElement payload = JsonDocument.Parse("""{"resume_state":"running","step":1}""").RootElement;
        CheckpointInfo root = await store.CreateCheckpointAsync("run-a", payload);
        CheckpointInfo child = await store.CreateCheckpointAsync("run-a", payload, root);

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            otherTenant.RetrieveCheckpointAsync("run-a", root).AsTask());
        Assert.Equal([root, child], await store.RetrieveIndexAsync("run-a"));
        Assert.Equal([child], await store.RetrieveIndexAsync("run-a", withParent: root));
        JsonElement reloaded = await store.RetrieveCheckpointAsync("run-a", root);
        Assert.Equal("running", reloaded.GetProperty("resume_state").GetString());
        Assert.All(
            (await _db.DocumentsAsync(CollectionName)).Where(document => document["doc_type"] == "checkpoint"),
            document => Assert.True(document["expires_at"].IsValidDateTime));

        Assert.Equal(2, await store.DeleteCheckpointsAsync("run-a"));
        Assert.Empty(await store.RetrieveIndexAsync("run-a"));
    }

    [Fact]
    [Trait("Category", "integration-persistence")]
    [Trait("Category", "Integration")]
    [FreshDatabase("The first write creates the collection inside a transaction, so it needs a missing collection.")]
    public async Task ConcurrentSavesAgainstARealDeploymentAllocateGaplessDistinctSequences()
    {
        IMongoCollection<MongoDB.Bson.BsonDocument> collection = _db.Collection(CollectionName);

        var store = new MongoDBCheckpointStore(
            collection,
            new MongoDBCheckpointStoreOptions
            {
                TenantId = "tenant-concurrency",
                WorkflowId = "integration-persistence-workflow",
            });
        const int writerCount = 10;
        JsonElement payload = JsonDocument.Parse("""{"resume_state":"running"}""").RootElement;

        // A real replica-set/mongos transaction serializes the shared per-session sequence-counter
        // increment; genuinely concurrent writers must still converge on a gapless, duplicate-free
        // sequence assignment, proving the transactional allocation is actually atomic under real
        // cross-process-shaped concurrency, not merely in the deterministic in-memory fake.
        CheckpointInfo[] saved = await Task.WhenAll(
            Enumerable.Range(0, writerCount)
                .Select(_ => store.CreateCheckpointAsync("run-concurrent", payload).AsTask()));

        Dictionary<string, long> sequences = (await _db.DocumentsAsync(CollectionName))
            .Where(document => document["doc_type"] == "checkpoint")
            .ToDictionary(document => document["checkpoint_id"].AsString, document => document["sequence"].ToInt64());
        Assert.Equal(Enumerable.Range(1, writerCount).Select(i => (long)i), sequences.Values.Order());
        Assert.Equal(
            saved.OrderBy(info => sequences[info.CheckpointId]),
            await store.RetrieveIndexAsync("run-concurrent"));
    }
}
