using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Tests.Infrastructure;

namespace MongoDB.AgentFramework.Tests.Internal;

public sealed class TimeProviderExtensionsTests
{
    [Fact]
    public void CreateDeadlineSource_cancels_only_when_the_provider_clock_reaches_the_timeout()
    {
        var clock = new FakeTimeProvider();
        using CancellationTokenSource source = clock.CreateDeadlineSource(TimeSpan.FromSeconds(10));

        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.False(source.IsCancellationRequested);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(source.IsCancellationRequested);
    }

    [Fact]
    public async Task DelayAsync_completes_only_when_the_provider_clock_reaches_the_delay()
    {
        var clock = new FakeTimeProvider();
        Task delay = clock.DelayAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.False(delay.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(1));
        await delay;
    }

    [Fact]
    public async Task DelayAsync_observes_cancellation_without_advancing_the_clock()
    {
        var clock = new FakeTimeProvider();
        using var cancellation = new CancellationTokenSource();
        Task delay = clock.DelayAsync(TimeSpan.FromHours(1), cancellation.Token);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delay);
    }

    [Fact]
    public async Task RunAsync_advances_virtual_time_until_the_operation_finishes()
    {
        var clock = new FakeTimeProvider();
        DateTimeOffset start = clock.GetUtcNow();

        await clock.RunAsync(() => clock.DelayAsync(TimeSpan.FromSeconds(30), CancellationToken.None));

        Assert.True(clock.GetUtcNow() - start >= TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task RunAsync_rethrows_the_operations_exception()
    {
        var clock = new FakeTimeProvider();

        await Assert.ThrowsAsync<InvalidOperationException>(() => clock.RunAsync(async () =>
        {
            await clock.DelayAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
            throw new InvalidOperationException("boom");
        }));
    }

    [Fact]
    public async Task RunAsync_gives_up_after_maxSteps_when_the_operation_never_finishes()
    {
        var clock = new FakeTimeProvider();
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await Assert.ThrowsAsync<TimeoutException>(() => clock.RunAsync(() => never.Task, maxSteps: 5));
    }
}
