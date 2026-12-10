using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;

namespace MongoDB.AgentFramework.Tests.Internal;

/// <summary>
/// Pins the behaviour around the deadline seam that a plain conversion of the old 20 ms tests would not exercise
/// (R-056): a caller's own cancellation is never reported as a timeout, and the default (real) clock still bounds a
/// hung operation. The third pin, that an idle clock never times an operation out, runs on a real server:
/// <c>MongoDBCheckpointStoreBehaviorTests.DeadlineDoesNotFireWhenTheOperationCompletesBeforeTheClockAdvances</c>.
/// </summary>
public sealed class DeadlineClockTests
{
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
