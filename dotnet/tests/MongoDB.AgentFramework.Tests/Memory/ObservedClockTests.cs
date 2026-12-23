namespace MongoDB.AgentFramework.Tests.Memory;

public sealed class ObservedClockTests
{
    // A test advances the clock as soon as it sees the timer. If the timer were visible before it is registered, that
    // advance could come first, and the timer would then never fire. A due time of zero runs the callback during the
    // registration, which is how this test can look at that moment.
    [Fact]
    public void ATimerIsNotVisibleUntilItIsRegistered()
    {
        var clock = new ObservedClock();
        bool? visibleDuringRegistration = null;

        using ITimer timer = clock.CreateTimer(
            _ => visibleDuringRegistration = clock.HasTimerDue(TimeSpan.Zero), null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);

        Assert.False(visibleDuringRegistration);
        Assert.True(clock.HasTimerDue(TimeSpan.Zero));
    }
}
