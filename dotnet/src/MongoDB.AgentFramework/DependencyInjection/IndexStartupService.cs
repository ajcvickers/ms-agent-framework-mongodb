using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MongoDB.AgentFramework;

internal sealed class IndexStartupOptions
{
    public bool Ensure { get; set; }
}

// Sets up or checks the indexes before any other hosted service starts, a web server among them.
internal sealed class IndexStartupService(
    IEnumerable<IMongoDBIndexSetup> components,
    IOptions<IndexStartupOptions> startup,
    IOptions<MongoDBIndexSetupOptions> setup,
    ILogger<IndexStartupService> logger) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken)
    {
        if (!startup.Value.Ensure)
        {
            return MongoDBIndexSetup.ValidateIndexesAsync(components, cancellationToken);
        }

        MongoDBIndexSetupOptions configured = setup.Value;
        return MongoDBIndexSetup.EnsureIndexesAsync(
            components,
            new MongoDBIndexSetupOptions
            {
                WaitUntilReady = configured.WaitUntilReady,
                Timeout = configured.Timeout,
                Progress = configured.Progress ?? new LoggedProgress(logger),
            },
            cancellationToken);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private sealed class LoggedProgress(ILogger logger) : IProgress<MongoDBIndexSetupProgress>
    {
        public void Report(MongoDBIndexSetupProgress value) => logger.LogInformation(
            "Search index {IndexName} on {CollectionName}: {State}",
            value.IndexName,
            value.CollectionName,
            value.State);
    }
}
