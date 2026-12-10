namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// Bounds a wait on a gate or signal in a test, so a gate that never opens fails the test with a message naming what
/// it waited for instead of hanging it, or failing it with a bare <see cref="TaskCanceledException"/>. A hang guard,
/// not a sleep: it only matters when something is already broken.
/// </summary>
public static class HangGuard
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Waits for <paramref name="signal"/> (rethrowing its own failure), or fails the test after
    /// <paramref name="timeout"/> (default <see cref="DefaultTimeout"/>) naming <paramref name="description"/>.
    /// </summary>
    public static async Task WaitAsync(Task signal, string description, TimeSpan? timeout = null)
    {
        TimeSpan bound = timeout ?? DefaultTimeout;
        using var guard = new CancellationTokenSource(bound);
        try
        {
            await signal.WaitAsync(guard.Token);
        }
        catch (OperationCanceledException) when (guard.IsCancellationRequested && !signal.IsCompleted)
        {
            Assert.Fail($"Timed out after {bound.TotalSeconds} s waiting for {description}.");
        }
    }
}
