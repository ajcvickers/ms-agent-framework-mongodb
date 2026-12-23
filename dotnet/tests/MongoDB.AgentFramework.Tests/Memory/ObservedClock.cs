using Microsoft.Extensions.Time.Testing;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// A fake clock that remembers the due time of every timer created on it. Only observes; time still moves only when
/// the test advances it. Used to learn that code under test is sitting in a delay before the test advances the clock,
/// so the clock never moves while a real server call is in flight.
/// </summary>
internal sealed class ObservedClock : FakeTimeProvider
{
    private readonly List<TimeSpan> _dueTimes = [];

    public bool HasTimerDue(TimeSpan dueTime) => CountTimersDue(dueTime) > 0;

    /// <summary>How many timers have ever been created with exactly this due time.</summary>
    public int CountTimersDue(TimeSpan dueTime)
    {
        lock (_dueTimes)
        {
            return _dueTimes.Count(d => d == dueTime);
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        // Registered first: a test advances the clock as soon as it sees the timer, and a timer registered after that
        // advance would never fire.
        ITimer timer = base.CreateTimer(callback, state, dueTime, period);
        lock (_dueTimes)
        {
            _dueTimes.Add(dueTime);
        }

        return timer;
    }

    /// <summary>
    /// Waits (bounded, real time) until the code under test is sitting in its <paramref name="count"/>th poll-interval
    /// delay: that many timers due exactly after <paramref name="pollInterval"/> exist (the per-attempt deadline timers are
    /// due after the remaining budget, never after the interval).
    /// </summary>
    public static async Task WaitForPollDelayAsync(ObservedClock clock, TimeSpan pollInterval, int count = 1)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (clock.CountTimersDue(pollInterval) < count)
        {
            Assert.True(DateTime.UtcNow < deadline, $"The code under test did not start poll-interval delay number {count} within 10 s.");
            await Task.Delay(TimeSpan.FromMilliseconds(5));
        }
    }
}
