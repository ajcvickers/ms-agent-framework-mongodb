using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MongoDB.AgentFramework;

// Deletes, once the host has started, the files that no message refers to. A clean-up that fails is one to run again, not
// a reason for an application to stop.
internal sealed class AttachmentCleanupService(
    IEnumerable<IMongoDBIndexSetup> components,
    ILogger<AttachmentCleanupService> logger) : IHostedLifecycleService
{
    public async Task StartedAsync(CancellationToken cancellationToken)
    {
        foreach (MongoDBChatHistoryProvider history in components.OfType<MongoDBChatHistoryProvider>())
        {
            if (!history.KeepsAttachments)
            {
                continue;
            }

            try
            {
                int deleted = await history.DeleteUnreferencedAttachmentsAsync(cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                logger.LogInformation("Deleted {Count} unreferenced file(s) of MongoDB Chat History.", deleted);
            }
            catch (MongoDBAgentFrameworkException exception)
            {
                logger.LogWarning(
                    "Could not delete the unreferenced files of MongoDB Chat History: {Reason}",
                    exception.Message);
            }
        }
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
