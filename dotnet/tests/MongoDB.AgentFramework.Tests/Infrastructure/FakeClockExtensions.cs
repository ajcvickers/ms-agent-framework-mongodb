using Microsoft.Extensions.Time.Testing;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// Drives code that waits on a <see cref="FakeTimeProvider"/>. The clock only moves when the test advances it, and
/// the short real pause before each advance (about 1 ms, up to about 15 ms on Windows) gives in-flight
/// continuations a chance to register their next timer. <c>maxSteps</c> is a hang guard counted in iterations,
/// never in time.
/// <para>
/// Invariant the tests rely on: between one timer registration and the next, the code under test continues inline
/// (the fakes complete synchronously and timer callbacks run inside <c>Advance</c>), so virtual time stays accurate.
/// If a thread-pool hop is introduced (<c>Task.Yield</c>, <c>RunContinuationsAsynchronously</c>, a truly async
/// double), virtual time can run ahead under load, and assertions with tight virtual margins (the backoff schedule
/// in <c>BoundedExponentialPollingTests</c>, the hybrid shared deadline) could flake again.
/// </para>
/// </summary>
internal static class FakeClockExtensions
{
    public static async Task RunAsync(
        this FakeTimeProvider clock,
        Func<Task> operation,
        TimeSpan? step = null,
        int maxSteps = 10_000)
    {
        TimeSpan advance = step ?? TimeSpan.FromSeconds(1);
        Task task = operation();
        for (int i = 0; !task.IsCompleted; i++)
        {
            if (i == maxSteps)
            {
                throw new TimeoutException(
                    $"The operation had not completed after {maxSteps} advances of {advance} on the fake clock.");
            }

            await Task.WhenAny(task, Task.Delay(1)).ConfigureAwait(false);
            clock.Advance(advance);
        }

        await task.ConfigureAwait(false);
    }

    public static async Task<T> RunAsync<T>(
        this FakeTimeProvider clock,
        Func<Task<T>> operation,
        TimeSpan? step = null,
        int maxSteps = 10_000)
    {
        Task<T> task = null!;
        // The cast picks the non-generic overload; without it this call would resolve to this method and recurse.
        await clock.RunAsync((Func<Task>)(() => task = operation()), step, maxSteps).ConfigureAwait(false);
        return await task.ConfigureAwait(false);
    }
}
