using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.AgentFramework.Tests.Persistence;

namespace MongoDB.AgentFramework.Tests.Internal;

/// <summary>
/// Pins the behaviour around the deadline seam that a plain conversion of the old 20 ms tests would not exercise
/// (R-056): an idle clock never times an operation out, a caller's own cancellation is never reported as a
/// timeout, and the default (real) clock still bounds a hung operation.
/// </summary>
public sealed class DeadlineClockTests
{
    [Fact(Timeout = 30_000)]
    public async Task DeadlineDoesNotFireWhenTheOperationCompletesBeforeTheClockAdvances()
    {
        var clock = new FakeTimeProvider();
        var store = new MongoDBCheckpointStore(
            CheckpointCollectionProxy.Create(new CheckpointCollectionState()),
            new MongoDBCheckpointStoreOptions
            {
                WorkflowId = "workflow",
                ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
                RetrievalTimeout = TimeSpan.FromSeconds(30),
            })
        {
            TimeProvider = clock,
        };

        // Nothing advances the clock; the operation has no reason to wait, so it must simply finish.
        var index = await store.RetrieveIndexAsync("no-such-session");

        Assert.Empty(index);
    }

    [Fact(Timeout = 30_000)]
    public async Task CallerCancellationIsNotReportedAsATimeoutEvenThoughTheClockNeverAdvances()
    {
        var clock = new FakeTimeProvider();
        using var cancellation = new CancellationTokenSource();
        var state = new MemoryCollectionState
        {
            InsertHandler = async (_, token) =>
            {
                cancellation.Cancel();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            },
        };
        MongoDBMemoryProvider provider = CreateProvider(state, TimeSpan.FromSeconds(30));
        provider.TimeProvider = clock;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.StoreAsync(
            [new ChatMessage(ChatRole.User, "blue preference")],
            new MongoDBMemoryScope(userId: "u"),
            cancellation.Token));
    }

    [Fact(Timeout = 30_000)]
    public async Task RealClockStillBoundsAHungOperation()
    {
        // Deliberately the one real-clock test: with the seam left at its default (TimeProvider.System), a
        // never-completing operation must still time out. The only wall-clock dependence is "eventually", with no
        // margin to flake on, and it fails if the seam were ever wired to a stale or fake default.
        var state = new MemoryCollectionState
        {
            InsertHandler = async (_, token) => await Task.Delay(Timeout.InfiniteTimeSpan, token),
        };
        MongoDBMemoryProvider provider = CreateProvider(state, TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => provider.StoreAsync(
            [new ChatMessage(ChatRole.User, "blue preference")],
            new MongoDBMemoryScope(userId: "u")));
    }

    private static MongoDBMemoryProvider CreateProvider(MemoryCollectionState state, TimeSpan persistenceTimeout) =>
        new(
            MemoryCollectionProxy.Create(state),
            new RecordingEmbeddingGenerator(),
            3,
            _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope(userId: "u")),
            new MongoDBMemoryProviderOptions { PersistenceTimeout = persistenceTimeout });
}
