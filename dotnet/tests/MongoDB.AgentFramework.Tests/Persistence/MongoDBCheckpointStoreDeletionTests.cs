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
            Builders<BsonDocument>.Filter.Eq("_kind", "checkpoint"),
            Builders<BsonDocument>.Update.Set("schema_version", 999));

        Assert.Equal(1, await store.DeleteCheckpointsAsync("session"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task ABlankSessionIsRefused(string sessionId) =>
        await Assert.ThrowsAsync<ArgumentException>(() => CreateStore().DeleteCheckpointsAsync(sessionId));

    // ---- Everything of one user ----

    [Fact]
    public async Task DeletingAllOfAUsersCheckpointsReachesEverySessionOfThatViewAndNoOtherStore()
    {
        MongoDBCheckpointStore plain = CreateStore();
        MongoDBCheckpointStore alice = plain.ForUser("alice");
        MongoDBCheckpointStore[] others =
        [
            plain,
            plain.ForUser("bob"),
            plain.ForUser("alice", "tenant-a"),
            CreateStore(applicationId: "shop").ForUser("alice"),
            CreateStore(workflowId: "other").ForUser("alice"),
        ];
        var kept = new List<CheckpointInfo>();
        foreach (MongoDBCheckpointStore other in others)
        {
            kept.Add(await other.CreateCheckpointAsync("first", Payload));
        }

        await alice.CreateCheckpointAsync("first", Payload);
        await alice.CreateCheckpointAsync("first", Payload);
        await alice.CreateCheckpointAsync("second", Payload);
        // A session whose checkpoints are already gone still has a counter that names the user.
        await alice.CreateCheckpointAsync("third", Payload);
        await alice.DeleteCheckpointsAsync("third");

        Assert.Equal(3, await alice.DeleteAllCheckpointsAsync());

        Assert.Empty(await alice.RetrieveIndexAsync("first"));
        Assert.Empty(await alice.RetrieveIndexAsync("second"));
        for (int i = 0; i < others.Length; i++)
        {
            Assert.Equal([kept[i]], await others[i].RetrieveIndexAsync("first"));
        }

        // One checkpoint and one counter for each of the others: nothing that names alice in this store's scope is left.
        Assert.Equal(2 * others.Length, (await _db.DocumentsAsync(CollectionName)).Count);
        Assert.Equal(0, await alice.DeleteAllCheckpointsAsync());
    }

    [Fact]
    public async Task OnlyAUsersViewCanDeleteAllItsCheckpoints()
    {
        MongoDBCheckpointStore plain = CreateStore();
        CheckpointInfo saved = await plain.CreateCheckpointAsync("session", Payload);

        await Assert.ThrowsAsync<InvalidOperationException>(() => plain.DeleteAllCheckpointsAsync());

        Assert.Equal([saved], await plain.RetrieveIndexAsync("session"));
    }

    [Fact]
    [FreshDatabase("It creates a collection with its own collation.")]
    public async Task DeletingAllOfAUsersCheckpointsStaysExactInACaseInsensitiveCollection()
    {
        await _db.Database.CreateCollectionAsync("collated", new CreateCollectionOptions
        {
            Collation = new Collation("en", strength: CollationStrength.Secondary),
        });
        var store = new MongoDBCheckpointStore(
            _db.Collection("collated"), new MongoDBCheckpointStoreOptions { WorkflowId = "workflow" });
        await store.ForUser("alice").CreateCheckpointAsync("lower", Payload);
        await store.ForUser("ALICE").CreateCheckpointAsync("upper", Payload);

        Assert.Equal(1, await store.ForUser("alice").DeleteAllCheckpointsAsync());

        Assert.Equal(
            ["upper", "upper"],
            (await _db.DocumentsAsync("collated")).Select(document => document["session_id"].AsString));
    }

    private MongoDBCheckpointStore CreateStore(
        string? tenantId = null, string? applicationId = null, string workflowId = "workflow") =>
        new(
            _db.Collection(CollectionName),
            new MongoDBCheckpointStoreOptions
            {
                TenantId = tenantId,
                ApplicationId = applicationId,
                WorkflowId = workflowId,
            });

    private async Task<List<BsonDocument>> CheckpointDocumentsAsync() =>
        (await _db.DocumentsAsync(CollectionName)).Where(document => document["_kind"] == "checkpoint").ToList();
}
