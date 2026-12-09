namespace MongoDB.AgentFramework.Internal;

/// <summary>
/// The two <see cref="TimeProvider"/>-aware primitives the deadline and polling code needs. In-box on net8.0 and
/// later; on net472 they come from Microsoft.Bcl.TimeProvider's <c>TimeProviderTaskExtensions</c> (the package has
/// no <c>CancellationTokenSource</c> constructor or <c>Task.Delay</c> overload taking a provider). One place keeps
/// the difference out of feature code.
/// </summary>
internal static class TimeProviderExtensions
{
    /// <summary>A source that cancels once <paramref name="timeout"/> has elapsed on <paramref name="timeProvider"/>'s clock.</summary>
    public static CancellationTokenSource CreateDeadlineSource(this TimeProvider timeProvider, TimeSpan timeout) =>
#if NET8_0_OR_GREATER
        new(timeout, timeProvider);
#else
        System.Threading.Tasks.TimeProviderTaskExtensions.CreateCancellationTokenSource(timeProvider, timeout);
#endif

    /// <summary>A delay measured on <paramref name="timeProvider"/>'s clock.</summary>
    public static Task DelayAsync(this TimeProvider timeProvider, TimeSpan delay, CancellationToken cancellationToken) =>
#if NET8_0_OR_GREATER
        Task.Delay(delay, timeProvider, cancellationToken);
#else
        System.Threading.Tasks.TimeProviderTaskExtensions.Delay(timeProvider, delay, cancellationToken);
#endif
}
