using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Persistence;
using System.Diagnostics;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.Observability;

/// <summary>
/// The <see cref="MongoDBAgentSessionStore"/> telemetry test that never reaches a server: an already-cancelled call is
/// recorded as cancelled, not failed. The store sits on a real collection with no server behind it
/// (<see cref="LazyCollection"/>), so this runs in the fast loop without Docker. The rest are in
/// <see cref="MongoDBAgentSessionStoreTelemetryTests"/>.
/// </summary>
public sealed class MongoDBAgentSessionStoreCancellationTelemetryTests
{
    [Fact]
    public async Task GetAsync_WhenCanceled_RecordsCancelledOutcomeDistinctFromFailed()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBAgentSessionStore store = new(
            LazyCollection.Create(),
            new MongoDBAgentSessionStoreOptions { ApplicationId = "app", AgentId = "agent" });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.GetAsync(new("session-7"), new FakeSessionAgent(), cancellationToken: cts.Token));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Cancelled, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Null(activity.GetTagItem("error.type"));
    }
}
