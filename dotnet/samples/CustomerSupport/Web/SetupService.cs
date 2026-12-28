namespace CustomerSupport.Web;

/// <summary>
/// Prepares the database in the background, retrying while it or the model server is still starting. After that it
/// finishes refunds that got stuck, once a minute.
/// </summary>
public sealed class SetupService(
    DatabaseSetup database, RefundService refunds, ILogger<SetupService> logger, TimeProvider? clock = null) : BackgroundService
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
                await database.InitializeAsync(stoppingToken);
                _ready.SetResult();
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LastError = exception.Message;
                logger.LogWarning(exception, "The database is not ready yet.");
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }

        using var everyMinute = new PeriodicTimer(TimeSpan.FromMinutes(1), clock ?? TimeProvider.System);
        do
        {
            try
            {
                await refunds.RecoverAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Some refunds are still not finished.");
            }
        }
        while (await everyMinute.WaitForNextTickAsync(stoppingToken));
    }
}
