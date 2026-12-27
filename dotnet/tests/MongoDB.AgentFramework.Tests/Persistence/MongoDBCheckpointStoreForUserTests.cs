using Microsoft.Agents.AI.Workflows;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>One user's view of a Checkpoint Store: what it reaches, and what reaches it.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
public sealed class MongoDBCheckpointStoreForUserTests : IAsyncLifetime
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

    // Every pair of stores that must not reach each other, over one session id.
    [Fact]
    public async Task EachStoreReachesOnlyItsOwnCheckpoints()
    {
        MongoDBCheckpointStore plain = CreateStore();
        MongoDBCheckpointStore[] stores =
        [
            plain,
            plain.ForUser("alice"),
            plain.ForUser("bob"),
            plain.ForUser("alice", "tenant-a"),
            CreateStore("tenant-a"),
        ];
        var saved = new List<CheckpointInfo>();
        foreach (MongoDBCheckpointStore store in stores)
        {
            saved.Add(await store.CreateCheckpointAsync("session", Payload));
        }

        for (int owner = 0; owner < stores.Length; owner++)
        {
            Assert.Equal([saved[owner]], await stores[owner].RetrieveIndexAsync("session"));
            for (int other = 0; other < stores.Length; other++)
            {
                if (other != owner)
                {
                    await Assert.ThrowsAsync<KeyNotFoundException>(
                        () => stores[owner].RetrieveCheckpointAsync("session", saved[other]).AsTask());
                }
            }
        }

        // Each numbers its own checkpoints, so a listing never has another's sequence in it.
        Assert.All(await DocumentsAsync("checkpoint"), static document => Assert.Equal(1L, document["sequence"].ToInt64()));
    }

    [Fact]
    public async Task DeletingASessionsCheckpointsDeletesOnlyTheStoresOwn()
    {
        MongoDBCheckpointStore plain = CreateStore();
        MongoDBCheckpointStore alice = plain.ForUser("alice");
        CheckpointInfo plains = await plain.CreateCheckpointAsync("session", Payload);
        CheckpointInfo alices = await alice.CreateCheckpointAsync("session", Payload);
        CheckpointInfo bobs = await plain.ForUser("bob").CreateCheckpointAsync("session", Payload);

        Assert.Equal(1, await plain.DeleteCheckpointsAsync("session"));
        Assert.Equal([alices], await alice.RetrieveIndexAsync("session"));

        Assert.Equal(1, await alice.DeleteCheckpointsAsync("session"));
        Assert.Equal([bobs], await plain.ForUser("bob").RetrieveIndexAsync("session"));
        Assert.DoesNotContain(plains, await plain.RetrieveIndexAsync("session"));
    }

    // Only a view's documents name a user, so what the plain store writes is what it wrote before.
    [Fact]
    public async Task OnlyAViewsDocumentsNameAUser()
    {
        MongoDBCheckpointStore plain = CreateStore();
        await plain.CreateCheckpointAsync("plain", Payload);
        await plain.ForUser(" alice ").CreateCheckpointAsync("viewed", Payload);

        foreach (BsonDocument document in (await DocumentsAsync("checkpoint")).Concat(await DocumentsAsync("sequence")))
        {
            if (document["session_id"] == "viewed")
            {
                Assert.Equal("alice", document["user_id"].AsString);
            }
            else
            {
                Assert.False(document.Contains("user_id"));
            }
        }
    }

    [Fact]
    public async Task AViewKeepsTheStoresTenantAndRefusesAnother()
    {
        MongoDBCheckpointStore store = CreateStore("tenant-a");
        CheckpointInfo saved = await store.ForUser("alice").CreateCheckpointAsync("session", Payload);

        Assert.Equal([saved], await store.ForUser("alice", "tenant-a").RetrieveIndexAsync("session"));
        Assert.Equal([saved], await CreateStore().ForUser("alice", "tenant-a").RetrieveIndexAsync("session"));
        ArgumentException exception = Assert.Throws<ArgumentException>(() => store.ForUser("alice", "tenant-b"));
        Assert.Equal("tenantId", exception.ParamName);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData(" ", null)]
    [InlineData("alice", " ")]
    public void ABlankUserOrTenantIsRejected(string userId, string? tenantId) =>
        Assert.ThrowsAny<ArgumentException>(() => CreateStore().ForUser(userId, tenantId));

    [Fact]
    public void AViewHasNoViewsOfItsOwn() =>
        Assert.Throws<InvalidOperationException>(() => CreateStore().ForUser("alice").ForUser("bob"));

    // The public constructor checks for the indexes on first use; a view does the same, and shares what was found.
    [Fact]
    [FreshDatabase("It needs a collection without indexes, then creates them.")]
    public async Task AViewSharesTheStoresFirstUseIndexCheck()
    {
        var store = new MongoDBCheckpointStore(
            _db.Database, new MongoDBCheckpointStoreOptions { CollectionName = "guarded", WorkflowId = "workflow" });
        MongoDBCheckpointStore view = store.ForUser("alice");
        await Assert.ThrowsAnyAsync<MongoDBIndexException>(() => view.RetrieveIndexAsync("session").AsTask());

        await view.EnsureIndexesAsync();
        await _db.Database.GetCollection<BsonDocument>("guarded").Indexes.DropAllAsync();

        // The store takes the view's word for it: no second look, so no failure.
        Assert.Empty(await store.RetrieveIndexAsync("session"));
    }

    [Fact]
    public async Task ApplicationsThatShareAWorkflowReachOnlyTheirOwnCheckpoints()
    {
        MongoDBCheckpointStore[] stores =
        [
            CreateStore(),
            CreateStore(applicationId: "shop"),
            CreateStore(applicationId: "support"),
            CreateStore(applicationId: "shop").ForUser("alice"),
        ];
        var saved = new List<CheckpointInfo>();
        foreach (MongoDBCheckpointStore store in stores)
        {
            saved.Add(await store.CreateCheckpointAsync("session", Payload));
        }

        for (int owner = 0; owner < stores.Length; owner++)
        {
            Assert.Equal([saved[owner]], await stores[owner].RetrieveIndexAsync("session"));
            for (int other = 0; other < stores.Length; other++)
            {
                if (other != owner)
                {
                    await Assert.ThrowsAsync<KeyNotFoundException>(
                        () => stores[owner].RetrieveCheckpointAsync("session", saved[other]).AsTask());
                }
            }
        }

        await stores[1].DeleteCheckpointsAsync("session");

        Assert.Empty(await stores[1].RetrieveIndexAsync("session"));
        Assert.Equal([saved[2]], await stores[2].RetrieveIndexAsync("session"));
        Assert.Equal([saved[0]], await stores[0].RetrieveIndexAsync("session"));
    }

    private MongoDBCheckpointStore CreateStore(string? tenantId = null, string? applicationId = null) =>
        new(
            _db.Collection(CollectionName),
            new MongoDBCheckpointStoreOptions { TenantId = tenantId, WorkflowId = "workflow", ApplicationId = applicationId });

    private async Task<List<BsonDocument>> DocumentsAsync(string type) =>
        await _db.Collection(CollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("_kind", type))
            .ToListAsync();
}
