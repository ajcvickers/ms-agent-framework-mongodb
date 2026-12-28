namespace CustomerSupport.Web;

/// <summary>
/// Reads what a page shows again whenever it is asked to: one read at a time, so that an older answer never replaces a newer
/// one, and again after a failure until a read succeeds or the page is closed.
/// </summary>
/// <remarks>For one component, on its own dispatcher. That is why nothing is locked.</remarks>
public sealed class Refresher(Func<Task> read, ILogger logger) : IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(3);

    private readonly CancellationTokenSource _closed = new();
    private Task _reading = Task.CompletedTask;
    private bool _asked;

    /// <summary>Completes when a read that started after this call has succeeded, or the page is closed.</summary>
    public Task RefreshAsync()
    {
        _asked = true;
        return _reading.IsCompleted ? _reading = ReadAsync() : _reading;
    }

    public void Dispose() => _closed.Cancel();

    private async Task ReadAsync()
    {
        while (_asked && !_closed.IsCancellationRequested)
        {
            _asked = false;
            try
            {
                await read();
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "The page could not be refreshed and tries again.");
                _asked = true;
                await Task.Delay(RetryDelay, _closed.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            }
        }
    }
}
