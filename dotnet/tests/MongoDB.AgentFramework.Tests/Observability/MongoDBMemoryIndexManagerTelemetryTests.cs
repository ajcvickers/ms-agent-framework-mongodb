using Microsoft.Extensions.Logging;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Diagnostics;

namespace MongoDB.AgentFramework.Tests.Observability;

/// <summary>
/// Proves <see cref="MongoDBMemoryIndexManager"/>'s public entry points each emit exactly one telemetry
/// activity/log using only the authorized operation vocabulary, that <see cref="MongoDBMemoryIndexManager.EnsureIndexAsync"/>
/// waiting for readiness never produces a duplicate nested activity/log for its internal wait, and that no
/// index name is ever exposed as a telemetry tag or log field. These run on a real Atlas Local server.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-index-management")]
[FreshDatabase("Its tests create, list and drop a vector search index.")]
public sealed class MongoDBMemoryIndexManagerTelemetryTests : MemoryRealServerTestBase
{
    [Fact]
    public async Task ListIndexesAsync_RecordsListOperationAndCount()
    {
        await PrepareAsync();
        await CreateRealIndexAsync();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBMemoryIndexManager manager = CreateManager();

        await manager.ListIndexesAsync();

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryFeature.Memory, activity.GetTagItem("mongodb.agentframework.feature"));
        Assert.Equal(MongoDBTelemetryOperation.List, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));
        Assert.All(activity.TagObjects, tag => Assert.NotEqual("index_name", tag.Key));
    }

    [Fact]
    public async Task GetIndexAsync_WhenMissing_RecordsEmptyOutcome()
    {
        await PrepareAsync();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBMemoryIndexManager manager = CreateManager();

        MongoDBIndexInfo? index = await manager.GetIndexAsync();

        Assert.Null(index);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.List, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Empty, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(0, activity.GetTagItem("mongodb.agentframework.result_count"));
    }

    [Fact]
    public async Task ValidateIndexAsync_WhenMissing_RecordsFailedOutcome()
    {
        await PrepareAsync();
        var logger = new RecordingLogger<MongoDBMemoryIndexManager>();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBMemoryIndexManager manager = CreateManager(logger: logger);

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => manager.ValidateIndexAsync());

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.ValidateIndex, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.NotNull(activity.GetTagItem("error.type"));

        RecordedLogEntry log = Assert.Single(logger.Entries);
        // The failure the caller gets names the index (MongoDBIndexMissingException: "Vector Search index 'facade_vector'
        // does not exist"), so this guards against the log copying the exception message. It is a leak guard on a
        // fixed log template, not proof of what the template says; the field check below covers the structured state.
        Assert.DoesNotContain(FacadeIndex, log.Message, StringComparison.Ordinal);
        Assert.All(log.State, pair => Assert.NotEqual("index_name", pair.Key));
    }

    [Fact]
    public async Task EnsureIndexAsync_WithWaitUntilReady_RecordsExactlyOneActivityNotTwo()
    {
        await PrepareAsync();
        // Listing calls: 1 finds the index missing, 2 re-inspects it after the create, 3 onward are the readiness wait.
        // Calls 3 and 4 are replaced with a BUILDING listing (the server's own reply is read and discarded), so the wait
        // has to poll at least twice more whatever the real index is doing; the real listing is back from call 5.
        BsonDocument building = MemoryIndexDocuments.ValidVectorIndex(
            FacadeIndex, "embedding", 3, status: "BUILDING", queryable: false);
        var injector = FaultInjector.Over(Collection);
        foreach (int call in new[] { 3, 4 })
        {
            injector.ReplaceResult<IAsyncCursor<BsonDocument>>(
                "SearchIndexes.ListAsync",
                call,
                real =>
                {
                    real.Dispose();
                    return new ListCursor<BsonDocument>([building]);
                });
        }

        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        await manager.EnsureIndexAsync(
            waitUntilReady: true, timeout: TimeSpan.FromMinutes(2), pollInterval: TimeSpan.FromMilliseconds(50));

        // The internal readiness wait must reuse EnsureIndexAsync's own outer activity/log rather than
        // recording a second, nested one for WaitUntilReadyCoreAsync.
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.EnsureIndex, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        // The wait looped: it saw both replaced BUILDING listings before the real one.
        Assert.True(injector.CallCount("SearchIndexes.ListAsync") >= 5);
        Assert.True((await ListRealIndexesAsync()).Single()["queryable"].ToBoolean());
    }

    [Fact]
    public async Task DropIndexAsync_RecordsDeleteOutcomeAndOmitsIndexName()
    {
        await PrepareAsync();
        await CreateRealIndexAsync();
        await WaitQueryableAsync(FacadeIndex);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBMemoryIndexManager manager = CreateManager();

        await manager.DropIndexAsync();

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.Delete, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.All(activity.TagObjects, tag => Assert.NotEqual("index_name", tag.Key));
    }

    [Fact(Timeout = 30_000)]
    public async Task ValidateIndexAsync_WhenCanceled_RecordsCancelledOutcomeDistinctFromFailed()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection).Hang("SearchIndexes.ListAsync", 1);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);
        using var cts = new CancellationTokenSource();

        // The caller cancels while the validation is parked in the hung listing call.
        Task validate = manager.ValidateIndexAsync(cancellationToken: cts.Token);
        await injector.WaitUntilReachedAsync("SearchIndexes.ListAsync", 1, validate);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => validate);

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Cancelled, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Null(activity.GetTagItem("error.type"));
    }

    private MongoDBMemoryIndexManager CreateManager(
        IMongoCollection<BsonDocument>? collection = null, ILogger<MongoDBMemoryIndexManager>? logger = null) =>
        new(collection ?? Collection, new MongoDBVectorSearchIndexDefinition(FacadeIndex, "embedding", 3), logger);
}
