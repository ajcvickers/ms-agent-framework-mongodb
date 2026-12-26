using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.Time.Testing;
using System.Text.Json;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>
/// A cancelled or timed-out checkpoint save must not leave its server transaction open, blocking the session for other
/// application instances until the server's 60 to 90 s transaction lifetime (R-053 part 1). Both stores here use
/// clients with their own cluster and server-session pool (see <see cref="RecordingClients.Unshared"/>): a client that
/// shared the pool would reuse the stranded server session, whose next transaction number aborts the stranded
/// transaction and hides the bug.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
[FreshDatabase("Each test deliberately strands a server transaction by interrupting a save; a stranded one would block the next test's reset for 60 to 90 s.")]
public sealed class MongoDBCheckpointStoreCancelStrandingTests : IAsyncLifetime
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

    [Theory]
    [InlineData("save-deadline")]                          // after the counter write, before the insert
    [InlineData("save-deadline-strict-api")]               // as save-deadline, on a strict Stable API client
    [InlineData("save-deadline-after-insert")]             // after the insert, before the commit
    [InlineData("save-deadline-after-insert-strict-api")]  // as above, on a strict client (only the abort can end it)
    public async Task AnInterruptedSaveDoesNotBlockAnotherApplicationInstance(string interruption)
    {
        string database = _db.Name;
        using MongoClient interruptedApplication =
            RecordingClients.Unshared(strictApi: interruption.EndsWith("strict-api", StringComparison.Ordinal));
        IMongoCollection<BsonDocument> real =
            interruptedApplication.GetDatabase(database).GetCollection<BsonDocument>(CollectionName);
        MongoDBCheckpointStore seed = Store(real, persistenceTimeout: null);
        await seed.EnsureIndexesAsync();
        await seed.CreateCheckpointAsync("s", JsonSerializer.SerializeToElement("seed"));

        // The store's PersistenceTimeout is the only thing that can interrupt a save; the fake clock passes it at the
        // chosen point.
        var clock = new FakeTimeProvider();
        Task PassDeadline()
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            return Task.CompletedTask;
        }

        FaultInjector injector = FaultInjector.Over(real);
        if (interruption.StartsWith("save-deadline-after-insert", StringComparison.Ordinal))
        {
            injector.OnCallCompleted("InsertOneAsync", 1, PassDeadline);
        }
        else
        {
            injector.OnCall("InsertOneAsync", 1, PassDeadline);
        }

        MongoDBCheckpointStore interrupted = Store(injector.Collection, persistenceTimeout: TimeSpan.FromSeconds(30));
        interrupted.TimeProvider = clock;
        await Assert.ThrowsAsync<MongoDBTimeoutException>(() =>
            interrupted.CreateCheckpointAsync("s", JsonSerializer.SerializeToElement("x")).AsTask());

        Assert.Equal(["FindOneAndUpdateAsync", "InsertOneAsync"], injector.Calls);

        using MongoClient otherApplication = RecordingClients.Unshared();
        Assert.NotSame(interruptedApplication.Cluster, otherApplication.Cluster);
        // Connect first, so the deadline below measures only the wait for a stranded transaction (60 to 90 s when
        // stranded), not client start-up under load.
        await otherApplication.GetDatabase(database).RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1));
        MongoDBCheckpointStore next = Store(
            otherApplication.GetDatabase(database).GetCollection<BsonDocument>(CollectionName),
            persistenceTimeout: TimeSpan.FromSeconds(20));

        CheckpointInfo saved = await next.CreateCheckpointAsync("s", JsonSerializer.SerializeToElement("y"));

        // The interrupted save was rolled back, so its sequence value was never used.
        BsonDocument stored = await otherApplication.GetDatabase(database).GetCollection<BsonDocument>(CollectionName)
            .Find(new BsonDocument("checkpoint_id", saved.CheckpointId)).SingleAsync();
        Assert.Equal(2L, stored["sequence"].ToInt64());
    }

    private static MongoDBCheckpointStore Store(IMongoCollection<BsonDocument> collection, TimeSpan? persistenceTimeout) =>
        new(
            collection,
            new MongoDBCheckpointStoreOptions
            {
                WorkflowId = "stranding",
                PersistenceTimeout = persistenceTimeout,
            });
}
