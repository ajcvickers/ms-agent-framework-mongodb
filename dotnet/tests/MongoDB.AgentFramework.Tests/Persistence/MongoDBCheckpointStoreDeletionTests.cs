using Microsoft.Agents.AI.Workflows;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.Persistence;

[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
public sealed class MongoDBCheckpointStoreDeletionTests : IAsyncLifetime
{
    private const string CollectionName = "checkpoints";

    private static readonly JsonElement Payload = JsonSerializer.SerializeToElement("value");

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

    [Fact]
    public async Task RemovesEveryCheckpointOfTheSessionAndNoOther()
    {
        MongoDBCheckpointStore store = CreateStore("tenant-a");
        MongoDBCheckpointStore otherTenant = CreateStore("tenant-b");
        CheckpointInfo root = await store.CreateCheckpointAsync("deleted", Payload);
        await store.CreateCheckpointAsync("deleted", Payload, root);
        CheckpointInfo kept = await store.CreateCheckpointAsync("kept", Payload);
        CheckpointInfo theirs = await otherTenant.CreateCheckpointAsync("deleted", Payload);

        Assert.Equal(2, await store.DeleteCheckpointsAsync("deleted"));

        Assert.Empty(await store.RetrieveIndexAsync("deleted"));
        Assert.Equal([kept], await store.RetrieveIndexAsync("kept"));
        Assert.Equal([theirs], await otherTenant.RetrieveIndexAsync("deleted"));
        Assert.Equal(0, await store.DeleteCheckpointsAsync("deleted"));
    }

    [Fact]
    public async Task LaterCheckpointsOfTheSessionAreStillNumberedAfterTheDeletedOnes()
    {
        MongoDBCheckpointStore store = CreateStore();
        await store.CreateCheckpointAsync("session", Payload);
        await store.DeleteCheckpointsAsync("session");

        await store.CreateCheckpointAsync("session", Payload);

        BsonDocument stored = Assert.Single(await CheckpointDocumentsAsync());
        Assert.Equal(2L, stored["sequence"].ToInt64());
    }

    [Fact]
    public async Task RemovesACheckpointOfAnotherSchemaVersion()
    {
        MongoDBCheckpointStore store = CreateStore();
        await store.CreateCheckpointAsync("session", Payload);
        await _db.Collection(CollectionName).UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("doc_type", "checkpoint"),
            Builders<BsonDocument>.Update.Set("schema_version", 999));

        Assert.Equal(1, await store.DeleteCheckpointsAsync("session"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task ABlankSessionIsRefused(string sessionId) =>
        await Assert.ThrowsAsync<ArgumentException>(() => CreateStore().DeleteCheckpointsAsync(sessionId));

    private MongoDBCheckpointStore CreateStore(string? tenantId = null) =>
        new(
            _db.Collection(CollectionName),
            new MongoDBCheckpointStoreOptions { TenantId = tenantId, WorkflowId = "workflow" });

    private async Task<List<BsonDocument>> CheckpointDocumentsAsync() =>
        (await _db.DocumentsAsync(CollectionName)).Where(document => document["doc_type"] == "checkpoint").ToList();
}
