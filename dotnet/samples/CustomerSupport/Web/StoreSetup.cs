namespace CustomerSupport.Web;

/// <summary>Prepares the store in the background, retrying while the database or the model server is still starting.</summary>
public sealed class StoreSetup(ISupportStore store, RefundService refunds, ILogger<StoreSetup> logger) : BackgroundService
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Ready => _ready.Task;

    public string? LastError { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!Ready.IsCompleted)
        {
            try
            {
                await store.InitializeAsync(stoppingToken);
                await refunds.RecoverAsync(stoppingToken);
                _ready.SetResult();
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LastError = exception.Message;
                logger.LogWarning(exception, "The store is not ready yet.");
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }
    }
}
