using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.AgentFramework.Internal;

namespace MongoDB.AgentFramework;

// Deletes, once the host has started, the files that nothing refers to. A clean-up that fails is one to run again, not
// a reason for an application to stop.
internal sealed class AttachmentCleanupService(
    IEnumerable<IMongoDBIndexSetup> components,
    ILogger<AttachmentCleanupService> logger) : IHostedLifecycleService
{
    public async Task StartedAsync(CancellationToken cancellationToken)
    {
        foreach (IKeepsAttachments component in components.OfType<IKeepsAttachments>())
        {
            if (!component.KeepsAttachments)
            {
                continue;
            }

            string name = component.GetType().Name;
            try
            {
                long deleted = await component.DeleteUnreferencedAttachmentsAsync(olderThan: null, cancellationToken)
                    .ConfigureAwait(false);
                logger.LogInformation("Deleted {Count} unreferenced file(s) of {Component}.", deleted, name);
            }
            catch (MongoDBAgentFrameworkException exception)
            {
                logger.LogWarning(
                    "Could not delete the unreferenced files of {Component}: {Reason}", name, exception.Message);
            }
        }
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
