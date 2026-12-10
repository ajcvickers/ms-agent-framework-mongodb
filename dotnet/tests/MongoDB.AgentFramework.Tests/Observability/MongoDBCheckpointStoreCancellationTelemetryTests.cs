using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Persistence;
using System.Diagnostics;

namespace MongoDB.AgentFramework.Tests.Observability;

/// <summary>
/// The <see cref="MongoDBCheckpointStore"/> telemetry test that never reaches a server: an already-cancelled call is
/// recorded as cancelled, not failed. The store sits on a real collection with no server behind it
/// (<see cref="LazyCollection"/>), so this runs in the fast loop without Docker. The rest are in
/// <see cref="MongoDBCheckpointStoreTelemetryTests"/>.
/// </summary>
public sealed class MongoDBCheckpointStoreCancellationTelemetryTests
{
    [Fact]
    public async Task LoadCheckpointAsync_WhenCanceled_RecordsCancelledOutcomeDistinctFromFailed()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = new(
            LazyCollection.Create(),
            new MongoDBCheckpointStoreOptions
            {
                WorkflowId = "workflow",
                ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
            });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.LoadCheckpointAsync("session-10", "checkpoint-1", cts.Token));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Cancelled, activity.GetTagItem("outcome"));
        Assert.Null(activity.GetTagItem("error_category"));
    }
}
