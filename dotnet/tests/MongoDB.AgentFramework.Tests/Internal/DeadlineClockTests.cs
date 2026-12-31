using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;

namespace MongoDB.AgentFramework.Tests.Internal;

/// <summary>
/// Pins the behaviour around the deadline seam that a plain conversion of the old 20 ms tests would not exercise
/// (R-056): a caller's own cancellation is never reported as a timeout, and the default (real) clock still bounds a
/// hung operation. Both run on a real server with the insert call held by a <see cref="FaultInjector"/>. The third
/// pin, that an idle clock never times an operation out, runs on a real server:
/// <c>MongoDBCheckpointStoreBehaviorTests.DeadlineDoesNotFireWhenTheOperationCompletesBeforeTheClockAdvances</c>.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
public sealed class DeadlineClockTests : MemoryRealServerTestBase
{
    private const string Insert = "InsertManyAsync";

    [Fact(Timeout = 30_000)]
    public async Task CallerCancellationIsNotReportedAsATimeoutEvenThoughTheClockNeverAdvances()
    {
        var clock = new FakeTimeProvider();
        using var cancellation = new CancellationTokenSource();
        var injector = FaultInjector.Over(Collection).Hang(Insert, 1);
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection,
            options: new MongoDBMemoryProviderOptions { PersistenceTimeout = TimeSpan.FromSeconds(30) },
            clock: clock);

        Task<int> store = provider.StoreAsync(
            [new ChatMessage(ChatRole.User, "blue preference")],
            new MongoDBMemoryScope { UserId = "u" },
            cancellation.Token);
        await injector.WaitUntilReachedAsync(Insert, 1, store);
        cancellation.Cancel();

        Exception exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store);
        ExceptionChain.AssertNoTimeout(exception);
        Assert.Empty(await AllDocumentsAsync());
    }

    [Fact(Timeout = 30_000)]
    public async Task RealClockStillBoundsAHungOperation()
    {
        // Deliberately the one real-clock test: with the seam left at its default (TimeProvider.System), a
        // never-completing operation must still time out. The only wall-clock dependence is "eventually", with no
        // margin to flake on, and it fails if the seam were ever wired to a stale or fake default.
        var injector = FaultInjector.Over(Collection).Hang(Insert, 1);
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection,
            options: new MongoDBMemoryProviderOptions { PersistenceTimeout = TimeSpan.FromMilliseconds(50) });

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => provider.StoreAsync(
            [new ChatMessage(ChatRole.User, "blue preference")],
            new MongoDBMemoryScope { UserId = "u" }));

        // No assertion on the insert call count: the persistence deadline also covers embedding and the work before the
        // insert, so under load a 50 ms deadline can expire before the insert is reached.
        Assert.Empty(await AllDocumentsAsync());
    }
}
