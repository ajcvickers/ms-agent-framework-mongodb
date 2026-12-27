using System.Diagnostics;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.RAG;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Observability;

/// <summary>Setup and validation of search indexes are one operation each in telemetry, without index names.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-index-management")]
[FreshDatabase("Its tests create search indexes.")]
public sealed class SearchIndexSetupTelemetryTests : RAGRealServerTestBase
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private IMongoDBIndexSetup Component(
        string component, IMongoCollection<BsonDocument> collection, RecordingLogger<MongoDBRetriever>? rag = null,
        RecordingLogger<MongoDBMemoryProvider>? memory = null) =>
        component == "memory"
            ? new MongoDBMemoryProvider(
                collection,
                new RecordingEmbeddingGenerator(),
                new MongoDBMemoryProviderOptions { ApplicationId = "app", VectorDimensions = 3 },
                memory)
            : CreateProvider(new() { SearchMode = MongoDBSearchMode.HybridRrf }, collection: collection, logger: rag);

    [Theory]
    [InlineData("memory")]
    [InlineData("rag")]
    public async Task ASetupThatWaitsIsOneSuccessfulOperation(string component)
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();

        await Component(component, Collection).EnsureIndexesAsync(cancellationToken: Token);

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.EnsureIndex, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("rag")]
    public async Task AValidationThatFailsSaysSoWithoutTheIndexName(string component)
    {
        var rag = new RecordingLogger<MongoDBRetriever>();
        var memory = new RecordingLogger<MongoDBMemoryProvider>();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(
            () => Component(component, Collection, rag, memory).ValidateIndexesAsync(Token));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.ValidateIndex, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.NotNull(activity.GetTagItem("error.type"));
        RecordedLogEntry log = Assert.Single(component == "memory" ? memory.Entries : rag.Entries);
        Assert.DoesNotContain("agent_framework", log.Message, StringComparison.Ordinal);
        Assert.All(log.State, pair => Assert.NotEqual("index_name", pair.Key));
    }

    [Theory(Timeout = 30_000)]
    [InlineData("memory", false)]
    [InlineData("memory", true)]
    [InlineData("rag", false)]
    [InlineData("rag", true)]
    public async Task ACanceledCallIsRecordedAsCanceled(string component, bool ensure)
    {
        // Memory checks its ordinary indexes before it lists the search indexes.
        await Component(component, Collection).EnsureIndexesAsync(new() { WaitUntilReady = false }, Token);
        var injector = FaultInjector.Over(Collection).Hang("SearchIndexes.ListAsync", 1);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        using var cancellation = new CancellationTokenSource();
        IMongoDBIndexSetup setup = Component(component, injector.Collection);

        Task call = ensure
            ? setup.EnsureIndexesAsync(cancellationToken: cancellation.Token)
            : setup.ValidateIndexesAsync(cancellation.Token);
        await injector.WaitUntilReachedAsync("SearchIndexes.ListAsync", 1, call);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Cancelled, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Null(activity.GetTagItem("error.type"));
    }
}
