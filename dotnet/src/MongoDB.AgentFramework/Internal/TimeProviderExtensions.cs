namespace MongoDB.AgentFramework.Internal;

/// <summary>
/// The two <see cref="TimeProvider"/>-aware primitives the deadline and polling code needs. In-box on modern
/// .NET; on net472 they come from Microsoft.Bcl.TimeProvider's <c>TimeProviderTaskExtensions</c> (the package has
/// no <c>CancellationTokenSource</c> constructor or <c>Task.Delay</c> overload taking a provider). One place keeps
/// the difference out of feature code.
/// </summary>
internal static class TimeProviderExtensions
{
    /// <summary>A source that cancels once <paramref name="timeout"/> has elapsed on <paramref name="timeProvider"/>'s clock.</summary>
    public static CancellationTokenSource CreateDeadlineSource(this TimeProvider timeProvider, TimeSpan timeout) =>
#if NET
        new(timeout, timeProvider);
#else
        System.Threading.Tasks.TimeProviderTaskExtensions.CreateCancellationTokenSource(timeProvider, timeout);
#endif

    /// <summary>A delay measured on <paramref name="timeProvider"/>'s clock.</summary>
    public static Task DelayAsync(this TimeProvider timeProvider, TimeSpan delay, CancellationToken cancellationToken) =>
#if NET
        Task.Delay(delay, timeProvider, cancellationToken);
#else
        System.Threading.Tasks.TimeProviderTaskExtensions.Delay(timeProvider, delay, cancellationToken);
#endif

    /// <summary>Runs <paramref name="operation"/> with a token that is cancelled after <paramref name="timeout"/>, if there is one.</summary>
    /// <exception cref="MongoDBTimeoutException">The time passed, and the caller had not cancelled.</exception>
    public static async Task<T> WithDeadlineAsync<T>(
        this TimeProvider timeProvider,
        Func<CancellationToken, Task<T>> operation,
        TimeSpan? timeout,
        string timeoutMessage,
        CancellationToken cancellationToken)
    {
        if (timeout is null)
        {
            return await operation(cancellationToken).ConfigureAwait(false);
        }

        using CancellationTokenSource deadline = timeProvider.CreateDeadlineSource(timeout.Value);
        using CancellationTokenSource linked =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await operation(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MongoDBTimeoutException(timeoutMessage, exception);
        }
    }

    /// <inheritdoc cref="WithDeadlineAsync{T}"/>
    public static Task WithDeadlineAsync(
        this TimeProvider timeProvider,
        Func<CancellationToken, Task> operation,
        TimeSpan? timeout,
        string timeoutMessage,
        CancellationToken cancellationToken) =>
        timeProvider.WithDeadlineAsync(
            async token =>
            {
                await operation(token).ConfigureAwait(false);
                return true;
            },
            timeout,
            timeoutMessage,
            cancellationToken);

    /// <summary>Waits for the task, but no longer than until the token is cancelled.</summary>
    public static Task<T> WaitUntilCanceledAsync<T>(this Task<T> task, CancellationToken cancellationToken) =>
#if NET
        task.WaitAsync(cancellationToken);
#else
        System.Threading.Tasks.TimeProviderTaskExtensions.WaitAsync(
            task, Timeout.InfiniteTimeSpan, TimeProvider.System, cancellationToken);
#endif
}
