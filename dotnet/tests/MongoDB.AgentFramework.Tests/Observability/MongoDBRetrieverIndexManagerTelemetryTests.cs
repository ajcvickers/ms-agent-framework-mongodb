using Microsoft.Extensions.Logging;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.RAG;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Diagnostics;

namespace MongoDB.AgentFramework.Tests.Observability;

/// <summary>
/// Proves <see cref="MongoDBRetrieverIndexManager"/>'s public entry points each emit exactly one telemetry
/// activity/log using only the authorized operation vocabulary, that the Hybrid variants
/// (<see cref="MongoDBRetrieverIndexManager.ValidateHybridAsync"/>, <see cref="MongoDBRetrieverIndexManager.CreateHybridAsync"/>,
/// <see cref="MongoDBRetrieverIndexManager.EnsureHybridAsync"/>) which internally drive both the Vector and Search
/// index operations never record more than the outer, single activity/log, and that no index name is ever
/// exposed as a telemetry tag or log field. These run on a real Atlas Local server.
/// </summary>
/// <remarks>
/// Differences from the hand-written double: indexes are real, so a new index lists as PENDING (not queryable) right after
/// it is created; tests that validate an index they created wait for it to be queryable first (before the capture starts),
/// and the create/ensure tests check the real listing afterwards (both Hybrid indexes exist, which is what makes "exactly
/// one activity" meaningful). The old cancellation test cancelled before the call; here the real listing call is in flight
/// (held by <c>Hang</c>) when the token is cancelled. Activities are isolated from parallel tests by the
/// <see cref="TelemetryTestScope"/> trace root, as before.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Category", "integration-index-management")]
[FreshDatabase("Its tests create, list and drop vector and search indexes.")]
public sealed class MongoDBRetrieverIndexManagerTelemetryTests : RAGRealServerTestBase
{
    private const string VectorName = "facade_vector";
    private const string SearchName = "facade_search";
    private const string List = "SearchIndexes.ListAsync";
    private static readonly TimeSpan IndexDeadline = TimeSpan.FromSeconds(30);

    [Fact(Timeout = 60_000)]
    public async Task ListIndexesAsync_RecordsListOperationAndCount()
    {
        await ProvisionAsync(VectorDef(), null);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBRetrieverIndexManager manager = CreateVectorManager();

        IReadOnlyList<MongoDBIndexInfo> listed = await manager.ListIndexesAsync();

        Assert.Single(listed);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryFeature.Rag, activity.GetTagItem("mongodb.agentframework.feature"));
        Assert.Equal(MongoDBTelemetryOperation.List, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));
        Assert.All(activity.TagObjects, tag => Assert.NotEqual("index_name", tag.Key));
    }

    [Fact(Timeout = 60_000)]
    public async Task GetVectorSearchIndexAsync_WhenMissing_RecordsEmptyOutcome()
    {
        Assert.Empty(await RAGSearchHelpers.ListIndexesAsync(Collection));
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBRetrieverIndexManager manager = CreateVectorManager();

        MongoDBIndexInfo? index = await manager.GetVectorSearchIndexAsync();

        Assert.Null(index);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.List, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Empty, activity.GetTagItem("mongodb.agentframework.outcome"));
    }

    [Fact(Timeout = 60_000)]
    public async Task ValidateVectorSearchIndexAsync_WhenMissing_RecordsFailedOutcome()
    {
        var logger = new RecordingLogger<MongoDBRetrieverIndexManager>();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBRetrieverIndexManager manager = CreateVectorManager(logger: logger);

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => manager.ValidateVectorSearchIndexAsync());

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.ValidateIndex, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.NotNull(activity.GetTagItem("error.type"));

        RecordedLogEntry log = Assert.Single(logger.Entries);
        Assert.All(log.State, pair => Assert.NotEqual("index_name", pair.Key));
    }

    [Fact(Timeout = 60_000)]
    public async Task ValidateHybridAsync_OnSuccess_RecordsExactlyOneActivityNotTwoOrThree()
    {
        await ProvisionAsync(VectorDef(), SearchDef());
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBRetrieverIndexManager manager = CreateHybridManager();

        await manager.ValidateHybridAsync();

        // Must not record a nested activity/log for either the Vector or Search validation it internally
        // performs -- only the single outer Hybrid operation.
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.ValidateIndex, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
    }

    [Fact(Timeout = 60_000)]
    public async Task CreateHybridAsync_OnSuccess_RecordsExactlyOneActivityNotTwoOrThree()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBRetrieverIndexManager manager = CreateHybridManager();

        await manager.CreateHybridAsync();

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.EnsureIndex, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        // Both indexes were really created by that one call.
        await RAGSearchHelpers.WaitForIndexAsync(Collection, VectorName, queryable: false, IndexDeadline);
        await RAGSearchHelpers.WaitForIndexAsync(Collection, SearchName, queryable: false, IndexDeadline);
    }

    [Fact(Timeout = 60_000)]
    public async Task EnsureVectorSearchIndexAsync_WithWaitUntilReady_RecordsExactlyOneActivityNotTwo()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBRetrieverIndexManager manager = CreateVectorManager();

        MongoDBIndexInfo info = await manager.EnsureVectorSearchIndexAsync(waitUntilReady: true);

        // The internal readiness wait must reuse the outer activity rather than record a second, nested one.
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.EnsureIndex, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        // Real server: the wait returned only once the index was queryable.
        Assert.Equal(VectorName, info.Name);
        Assert.True((await RAGSearchHelpers.ListIndexesAsync(Collection)).Single()["queryable"].ToBoolean());
    }

    [Fact(Timeout = 60_000)]
    public async Task EnsureHybridAsync_OnSuccess_RecordsExactlyOneActivityNotThree()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBRetrieverIndexManager manager = CreateHybridManager();

        await manager.EnsureHybridAsync();

        // Internally drives both the vector and the search ensure (each of which could themselves wait for readiness);
        // only the outer Hybrid operation must be recorded.
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.EnsureIndex, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        await RAGSearchHelpers.WaitForIndexAsync(Collection, VectorName, queryable: false, IndexDeadline);
        await RAGSearchHelpers.WaitForIndexAsync(Collection, SearchName, queryable: false, IndexDeadline);
    }

    [Fact(Timeout = 60_000)]
    public async Task DropVectorSearchIndexAsync_RecordsDeleteOutcomeAndOmitsIndexName()
    {
        await ProvisionAsync(VectorDef(), null);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBRetrieverIndexManager manager = CreateVectorManager();

        await manager.DropVectorSearchIndexAsync();

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.Delete, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.All(activity.TagObjects, tag => Assert.NotEqual("index_name", tag.Key));
        await RAGSearchHelpers.WaitForIndexAbsentAsync(Collection, VectorName, IndexDeadline);
    }

    [Fact(Timeout = 30_000)]
    public async Task ValidateVectorSearchIndexAsync_WhenCanceled_RecordsCancelledOutcomeDistinctFromFailed()
    {
        var injector = FaultInjector.Over(Collection).Hang(List, 1);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBRetrieverIndexManager manager = CreateVectorManager(injector.Collection);
        using var cts = new CancellationTokenSource();

        // The caller cancels while the validation is parked in the hung listing call.
        Task validate = manager.ValidateVectorSearchIndexAsync(cancellationToken: cts.Token);
        await injector.WaitUntilReachedAsync(List, 1, validate);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => validate);

        Assert.Equal(1, injector.CallCount(List));
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Cancelled, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Null(activity.GetTagItem("error.type"));
    }

    private MongoDBRetrieverIndexManager CreateVectorManager(
        IMongoCollection<BsonDocument>? collection = null, ILogger<MongoDBRetrieverIndexManager>? logger = null) =>
        new(collection ?? Collection, VectorDef(), searchDefinition: null, logger);

    private MongoDBRetrieverIndexManager CreateHybridManager(ILogger<MongoDBRetrieverIndexManager>? logger = null) =>
        new(Collection, VectorDef(), SearchDef(), logger);

    private static MongoDBVectorSearchIndexDefinition VectorDef() => new(VectorName, "embedding", 3);

    private static MongoDBSearchIndexDefinition SearchDef() => new(SearchName, ["text"]);
}
