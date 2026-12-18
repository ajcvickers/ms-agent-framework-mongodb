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
    [InlineData("save-cancelled")]                         // cancelled after the counter write, before the insert
    [InlineData("save-deadline")]                          // PersistenceTimeout fires at the same point
    [InlineData("save-cancelled-strict-api")]              // as save-cancelled, on a strict Stable API client
    [InlineData("save-cancelled-after-insert")]            // cancelled after the insert, before the commit
    [InlineData("save-cancelled-after-insert-strict-api")] // as above, on a strict client (only the abort can end it)
    public async Task AnInterruptedSaveDoesNotBlockAnotherApplicationInstance(string interruption)
    {
        string database = _db.Name;
        using MongoClient interruptedApplication =
            RecordingClients.Unshared(strictApi: interruption.EndsWith("strict-api", StringComparison.Ordinal));
        IMongoCollection<BsonDocument> real =
            interruptedApplication.GetDatabase(database).GetCollection<BsonDocument>(CollectionName);
        await using var seed = Store(real, persistenceTimeout: null);
        await seed.EnsureIndexesAsync();
        await seed.SaveCheckpointAsync("s", "seed", JsonSerializer.SerializeToElement("seed"));

        using var cancellation = new CancellationTokenSource();
        FaultInjector injector = FaultInjector.Over(real);
        if (interruption == "save-deadline")
        {
            injector.Hang("InsertOneAsync", 1); // held until the 2 s PersistenceTimeout cancels the insert's token
        }
        else if (interruption.StartsWith("save-cancelled-after-insert", StringComparison.Ordinal))
        {
            injector.OnCallCompleted("InsertOneAsync", 1, () =>
            {
                cancellation.Cancel();
                return Task.CompletedTask;
            });
        }
        else
        {
            injector.OnCall("InsertOneAsync", 1, () =>
            {
                cancellation.Cancel();
                return Task.CompletedTask;
            });
        }

        await using var interrupted = Store(
            injector.Collection,
            persistenceTimeout: interruption == "save-deadline" ? TimeSpan.FromSeconds(2) : null);
        JsonElement payload = JsonSerializer.SerializeToElement("x");
        if (interruption == "save-deadline")
        {
            await Assert.ThrowsAsync<MongoDBTimeoutException>(() =>
                interrupted.SaveCheckpointAsync("s", "x", payload));
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                interrupted.SaveCheckpointAsync("s", "x", payload, cancellationToken: cancellation.Token));
        }

        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertOneAsync"], injector.Calls);

        using MongoClient otherApplication = RecordingClients.Unshared();
        Assert.NotSame(interruptedApplication.Cluster, otherApplication.Cluster);
        // Connect first, so the deadline below measures only the wait for a stranded transaction (60 to 90 s when
        // stranded), not client start-up under load.
        await otherApplication.GetDatabase(database).RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1));
        await using var next = Store(
            otherApplication.GetDatabase(database).GetCollection<BsonDocument>(CollectionName),
            persistenceTimeout: TimeSpan.FromSeconds(20));

        MongoDBCheckpointRecord saved = await next.SaveCheckpointAsync("s", "y", JsonSerializer.SerializeToElement("y"));

        // The interrupted save was rolled back, so its sequence value was never used.
        Assert.Equal(2L, saved.Sequence);
    }

    private static MongoDBCheckpointStore Store(IMongoCollection<BsonDocument> collection, TimeSpan? persistenceTimeout) =>
        new(
            collection,
            new MongoDBCheckpointStoreOptions
            {
                WorkflowId = "stranding",
                ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
                PersistenceTimeout = persistenceTimeout,
            });
}
