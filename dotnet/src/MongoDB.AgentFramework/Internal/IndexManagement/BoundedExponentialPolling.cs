namespace MongoDB.AgentFramework.Internal.IndexManagement;

/// <summary>
/// A bounded exponential-backoff retry loop shared by every index-readiness polling path (docs/spec/features/
/// index-management.md: "use a monotonic deadline", "use a bounded interval", "support cancellation on every
/// request and delay"). Callers decide which failures should be retried (for example "not ready yet") versus
/// rethrown immediately (for example a definition mismatch, which polling can never resolve), so a definitively
/// wrong outcome fails fast instead of being retried until the deadline.
/// </summary>
internal static class BoundedExponentialPolling
{
    /// <summary>
    /// Repeatedly invokes <paramref name="attempt"/> until it completes without throwing, the monotonic
    /// <paramref name="timeout"/> deadline elapses, or <paramref name="cancellationToken"/> is cancelled. The
    /// delay between attempts doubles after each retry starting from <paramref name="initialInterval"/>, capped at
    /// <paramref name="maxInterval"/> and never made to exceed the remaining time before the deadline. Each
    /// attempt receives a token linking <paramref name="cancellationToken"/> with a per-attempt deadline set to
    /// the remaining overall budget, so a single hung MongoDB call can never keep this loop (or the underlying
    /// request) alive past <paramref name="timeout"/> even if that individual call never itself observes
    /// cancellation promptly. A cancellation caused by <paramref name="cancellationToken"/> itself always
    /// propagates immediately as <see cref="OperationCanceledException"/>, distinct from a cancellation caused
    /// only by the per-attempt deadline, which is instead treated as a bounded-timeout condition (via
    /// <paramref name="onTimeout"/>), exactly like a transient exception still failing at the deadline.
    /// </summary>
    /// <param name="attempt">The operation to retry, given a token that is cancelled at the per-attempt deadline or by <paramref name="cancellationToken"/>.</param>
    /// <param name="isTransient">
    /// Decides whether a thrown exception should be retried. Returning <see langword="false"/> for a given
    /// exception rethrows it immediately without waiting for the deadline.
    /// </param>
    /// <param name="onTimeout">
    /// Builds the exception raised when the deadline elapses while the last attempt's failure is still
    /// transient (or the last attempt was still running when its per-attempt deadline fired), receiving a
    /// <see cref="TimeoutException"/> as context (for example as an inner exception).
    /// </param>
    /// <param name="timeout">The total bounded deadline, starting from the first call.</param>
    /// <param name="initialInterval">The delay before the first retry.</param>
    /// <param name="maxInterval">The maximum delay between retries after exponential growth.</param>
    /// <param name="timeProvider">The clock that measures the deadline, the per-attempt deadline and the delays between attempts.</param>
    /// <param name="cancellationToken">A token checked before every attempt and delay, and linked into every per-attempt token.</param>
    public static async Task<T> RunAsync<T>(
        Func<CancellationToken, Task<T>> attempt,
        Func<Exception, bool> isTransient,
        Func<Exception, Exception> onTimeout,
        TimeSpan timeout,
        TimeSpan initialInterval,
        TimeSpan maxInterval,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (timeout <= TimeSpan.Zero || initialInterval <= TimeSpan.Zero || maxInterval <= TimeSpan.Zero)
        {
            throw new MongoDBConfigurationException(
                "timeout, initialInterval, and maxInterval must all be positive.");
        }

        long startTimestamp = timeProvider.GetTimestamp();
        TimeSpan delay = initialInterval < maxInterval ? initialInterval : maxInterval;
        Exception? lastTransientException = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TimeSpan remainingForAttempt = timeout - timeProvider.GetElapsedTime(startTimestamp);
            if (remainingForAttempt <= TimeSpan.Zero)
            {
                throw onTimeout(lastTransientException ?? new TimeoutException(
                    $"The operation exceeded its {timeout} deadline."));
            }

            using CancellationTokenSource attemptDeadline = timeProvider.CreateDeadlineSource(remainingForAttempt);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, attemptDeadline.Token);
            Task<T>? attemptTask = null;
            try
            {
                // An attempt that ignores its token must not keep the loop alive, so the wait for it has the token too.
                attemptTask = attempt(linked.Token);
                return await attemptTask.WaitUntilCanceledAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
            {
                ObserveFailure(attemptTask);
                throw new OperationCanceledException(exception.Message, exception, cancellationToken);
            }
            catch (OperationCanceledException) when (attemptDeadline.IsCancellationRequested)
            {
                ObserveFailure(attemptTask);
                throw onTimeout(lastTransientException ?? new TimeoutException(
                    $"The operation exceeded its {timeout} deadline while the last attempt was still in progress."));
            }
            catch (Exception exception) when (isTransient(exception))
            {
                lastTransientException = exception;
            }

            TimeSpan remaining = timeout - timeProvider.GetElapsedTime(startTimestamp);
            if (remaining <= TimeSpan.Zero)
            {
                throw onTimeout(lastTransientException);
            }

            await timeProvider.DelayAsync(delay < remaining ? delay : remaining, cancellationToken).ConfigureAwait(false);
            TimeSpan doubled = delay + delay;
            delay = doubled < maxInterval ? doubled : maxInterval;
        }
    }

    // An abandoned attempt can still fail, and nobody else would look at it.
    private static void ObserveFailure(Task? attempt) =>
        attempt?.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
}
