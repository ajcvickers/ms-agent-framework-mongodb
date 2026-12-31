using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Tests.Infrastructure;

namespace MongoDB.AgentFramework.Tests.Internal.IndexManagement;

/// <summary>
/// Public-seam tests for <see cref="BoundedExponentialPolling.RunAsync{T}"/>: bounded exponential backoff,
/// non-transient fail-fast, a stable last-transient-exception as timeout context, and cancellation semantics that
/// distinguish the caller's own token from the per-attempt/overall deadline (docs/spec/features/index-management.md).
/// Timing runs on a fake clock, so no test depends on wall-clock milliseconds (R-056).
/// </summary>
public sealed class BoundedExponentialPollingTests
{
    private sealed class MarkerException(string message) : Exception(message);

    [Fact]
    public async Task RunAsync_returns_immediately_when_the_first_attempt_succeeds()
    {
        int attempts = 0;
        int result = await BoundedExponentialPolling.RunAsync(
            _ => { attempts++; return Task.FromResult(42); },
            static _ => true,
            static exception => exception,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(1),
            TimeSpan.FromMilliseconds(50),
            TimeProvider.System,
            CancellationToken.None);

        Assert.Equal(42, result);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task RunAsync_retries_a_transient_failure_until_it_succeeds()
    {
        var clock = new FakeTimeProvider();
        int attempts = 0;

        int result = await clock.RunAsync(() => BoundedExponentialPolling.RunAsync(
            _ =>
            {
                attempts++;
                return attempts < 3
                    ? throw new MarkerException("not ready yet")
                    : Task.FromResult(99);
            },
            static exception => exception is MarkerException,
            static exception => exception,
            TimeSpan.FromMinutes(5),
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(50),
            clock,
            CancellationToken.None));

        Assert.Equal(99, result);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task RunAsync_rethrows_a_non_transient_failure_immediately_without_retrying()
    {
        int attempts = 0;

        await Assert.ThrowsAsync<MarkerException>(() => BoundedExponentialPolling.RunAsync<int>(
            _ => { attempts++; throw new MarkerException("actionable, not transient"); },
            static _ => false,
            static exception => exception,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(1),
            TimeSpan.FromMilliseconds(50),
            TimeProvider.System,
            CancellationToken.None));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task RunAsync_calls_onTimeout_with_the_last_transient_exception_when_the_deadline_elapses()
    {
        var clock = new FakeTimeProvider();
        var lastException = new MarkerException("still not ready");

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => clock.RunAsync(() => BoundedExponentialPolling.RunAsync<int>(
                _ => throw lastException,
                static exception => exception is MarkerException,
                exception => new InvalidOperationException("bounded timeout", exception),
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(5),
                clock,
                CancellationToken.None)));

        // The stable, actual last transient failure is preserved as context rather than being replaced by a
        // generic TimeoutException once the deadline elapses.
        Assert.Same(lastException, exception.InnerException);
    }

    [Fact]
    public async Task RunAsync_backs_off_exponentially_up_to_the_maximum_interval()
    {
        var clock = new FakeTimeProvider();
        var attemptTimes = new List<TimeSpan>();
        DateTimeOffset start = clock.GetUtcNow();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => clock.RunAsync(
                () => BoundedExponentialPolling.RunAsync<int>(
                    _ =>
                    {
                        attemptTimes.Add(clock.GetUtcNow() - start);
                        throw new MarkerException("not yet");
                    },
                    static exception => exception is MarkerException,
                    exception => new InvalidOperationException("bounded timeout", exception),
                    TimeSpan.FromSeconds(20),
                    TimeSpan.FromSeconds(1),
                    TimeSpan.FromSeconds(4),
                    clock,
                    CancellationToken.None),
                step: TimeSpan.FromMilliseconds(100)));

        // Delays are 1 s, 2 s, 4 s, 4 s, ... (capped), so attempts start at about 0, 1, 3, 7, 11 seconds. The
        // step is 100 ms, so each observed time may drift by up to one step.
        Assert.InRange(attemptTimes.Count, 5, 7);
        AssertNear(TimeSpan.FromSeconds(0), attemptTimes[0]);
        AssertNear(TimeSpan.FromSeconds(1), attemptTimes[1]);
        AssertNear(TimeSpan.FromSeconds(3), attemptTimes[2]);
        AssertNear(TimeSpan.FromSeconds(7), attemptTimes[3]);
        AssertNear(TimeSpan.FromSeconds(11), attemptTimes[4]);

        static void AssertNear(TimeSpan expected, TimeSpan actual) =>
            Assert.InRange(actual, expected, expected + TimeSpan.FromMilliseconds(400));
    }

    [Fact]
    public async Task RunAsync_reports_the_timeout_when_the_clock_jumps_past_the_deadline_between_attempts()
    {
        var clock = new FakeTimeProvider();
        var lastException = new MarkerException("still not ready");
        int attempts = 0;

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => clock.RunAsync(
                () => BoundedExponentialPolling.RunAsync<int>(
                    _ =>
                    {
                        attempts++;
                        throw lastException;
                    },
                    static exception => exception is MarkerException,
                    exception => new InvalidOperationException("bounded timeout", exception),
                    TimeSpan.FromSeconds(30),
                    TimeSpan.FromSeconds(1),
                    TimeSpan.FromSeconds(5),
                    clock,
                    CancellationToken.None),
                step: TimeSpan.FromHours(1)));

        Assert.Same(lastException, exception.InnerException);
        Assert.True(attempts >= 1);
    }

    [Fact]
    public async Task RunAsync_reports_the_timeout_with_the_transient_failure_when_the_attempt_itself_used_the_whole_budget()
    {
        // The attempt fails transiently, but only after the clock has already passed the deadline: there is no budget
        // left for a delay, so the transient failure is the timeout's inner exception (no further attempt).
        var clock = new FakeTimeProvider();
        var failure = new MarkerException("failed after the deadline");
        int attempts = 0;

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => BoundedExponentialPolling.RunAsync<int>(
                _ =>
                {
                    attempts++;
                    clock.Advance(TimeSpan.FromSeconds(60));
                    throw failure;
                },
                static exception => exception is MarkerException,
                exception => new InvalidOperationException("bounded timeout", exception),
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(5),
                clock,
                CancellationToken.None));

        Assert.Same(failure, exception.InnerException);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task RunAsync_reports_a_timeout_not_a_cancellation_when_the_attempt_self_cancels_at_the_deadline()
    {
        // The attempt observes its deadline token, which fires because the clock passed the deadline during the attempt:
        // that is the bounded timeout (a TimeoutException context), never retried and never surfaced as a cancellation.
        var clock = new FakeTimeProvider();
        int attempts = 0;

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => BoundedExponentialPolling.RunAsync<int>(
                token =>
                {
                    attempts++;
                    clock.Advance(TimeSpan.FromSeconds(60));
                    token.ThrowIfCancellationRequested();
                    return Task.FromResult(0);
                },
                static _ => true,
                exception => new InvalidOperationException("bounded timeout", exception),
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(5),
                clock,
                CancellationToken.None));

        TimeoutException inner = Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.Contains("still in progress", inner.Message);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task RunAsync_propagates_caller_cancellation_immediately_distinct_from_a_timeout()
    {
        using var cancellation = new CancellationTokenSource();
        bool onTimeoutCalled = false;

        Task<int> task = BoundedExponentialPolling.RunAsync<int>(
            async token =>
            {
                cancellation.Cancel();
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                return 0;
            },
            static exception => exception is MarkerException,
            exception =>
            {
                onTimeoutCalled = true;
                return new InvalidOperationException("should not be reached", exception);
            },
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(1),
            TimeSpan.FromMilliseconds(50),
            TimeProvider.System,
            cancellation.Token);

        OperationCanceledException canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        // The caller's own token, so that the caller can tell its cancellation from another one.
        Assert.Equal(cancellation.Token, canceled.CancellationToken);
        Assert.False(onTimeoutCalled);
    }

    [Fact]
    public async Task RunAsync_bounds_a_hung_attempt_by_the_remaining_overall_deadline()
    {
        // The attempt only observes the per-attempt/deadline-linked token it is given (never the caller's own
        // token directly, and never returning on its own), simulating a MongoDB call that never itself notices
        // cancellation promptly; RunAsync must still bound the overall wait to `timeout`.
        var clock = new FakeTimeProvider();
        DateTimeOffset start = clock.GetUtcNow();
        int attempts = 0;
        TimeSpan? cancelledAfter = null;

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => clock.RunAsync(
                () => BoundedExponentialPolling.RunAsync<int>(
                    async token =>
                    {
                        attempts++;
                        // The token is cancelled by the per-attempt deadline timer, whose callback runs inside
                        // clock.Advance, so this is the virtual time at which the deadline fired. Measuring the
                        // clock after RunAsync returns would also count the advances that RunAsync makes while the
                        // loop's thread-pool continuation is still pending, which grows with the load on the host.
                        token.Register(() => cancelledAfter = clock.GetUtcNow() - start);
                        await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                        return 0;
                    },
                    static _ => false,
                    exception => new InvalidOperationException("bounded timeout", exception),
                    TimeSpan.FromSeconds(50),
                    TimeSpan.FromSeconds(1),
                    TimeSpan.FromSeconds(50),
                    clock,
                    CancellationToken.None),
                step: TimeSpan.FromSeconds(1)));

        Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.Equal(1, attempts);
        Assert.NotNull(cancelledAfter);
        Assert.InRange(cancelledAfter.Value, TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(51));
        Assert.True(clock.GetUtcNow() - start >= TimeSpan.FromSeconds(50));
    }

    [Fact]
    public async Task RunAsync_bounds_a_truly_uncooperative_attempt_that_ignores_its_token()
    {
        // Unlike the test above (whose attempt still observes its token and self-cancels), this attempt never
        // looks at the token it is given and never completes, simulating a MongoDB call that genuinely never
        // notices cancellation. RunAsync must still return at the deadline by racing the attempt against its own
        // bound instead of trusting the callback to cooperate.
        var clock = new FakeTimeProvider();
        var never = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => clock.RunAsync(() => BoundedExponentialPolling.RunAsync<int>(
                _ =>
                {
                    Interlocked.Increment(ref attempts);
                    return never.Task;
                },
                static _ => false,
                exception => new InvalidOperationException("bounded timeout", exception),
                TimeSpan.FromSeconds(50),
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(50),
                clock,
                CancellationToken.None)));

        Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.Equal(1, attempts);
    }

    [Fact(Timeout = 30_000)]
    public async Task RunAsync_propagates_caller_cancellation_even_when_the_uncooperative_attempt_ignores_its_token()
    {
        // Distinguishes caller cancellation from a bounded timeout even when the attempt itself never observes
        // any token and the clock never advances: the caller's own cancellationToken firing must still surface
        // as OperationCanceledException, never as onTimeout's exception.
        var clock = new FakeTimeProvider();
        using var cancellation = new CancellationTokenSource();
        var never = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool onTimeoutCalled = false;

        Task<int> task = BoundedExponentialPolling.RunAsync<int>(
            _ =>
            {
                cancellation.Cancel();
                return never.Task;
            },
            static _ => false,
            exception =>
            {
                onTimeoutCalled = true;
                return new InvalidOperationException("should not be reached", exception);
            },
            TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(50),
            clock,
            cancellation.Token);

        OperationCanceledException canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        // The caller's own token, so that the caller can tell its cancellation from another one.
        Assert.Equal(cancellation.Token, canceled.CancellationToken);
        Assert.False(onTimeoutCalled);
    }

    [Fact]
    public async Task RunAsync_rejects_a_non_positive_timeout_configuration()
    {
        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => BoundedExponentialPolling.RunAsync<int>(
            static _ => Task.FromResult(0),
            static _ => true,
            static exception => exception,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(1),
            TimeSpan.FromMilliseconds(50),
            TimeProvider.System,
            CancellationToken.None));
    }
}
