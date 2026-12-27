using Microsoft.Extensions.Logging;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.AgentFramework.Tests.RAG;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Diagnostics;
using System.Net;
using static MongoDB.AgentFramework.Tests.RAG.RAGChunkDocuments;

namespace MongoDB.AgentFramework.Tests.Observability;

/// <summary>
/// Proves <see cref="MongoDBRetriever"/>'s meaningful public operations each emit exactly one telemetry
/// activity/log with the authorized fields, that Hybrid's internal capability pre-check records its own
/// distinct <c>validate_index</c> operation rather than being folded into <c>retrieve</c>, that a sentinel
/// secret embedded in a driver failure never leaks, and that cancellation is recorded distinctly. These run on a real
/// Atlas Local server (each test carries <c>Integration</c> and the category of its search mode); the injected faults
/// (a connection failure, hung calls) go through a <see cref="FaultInjector"/> over the real collection.
/// </summary>
/// <remarks>
/// Differences from the hand-written double: searches run over real indexes and documents. A search is first polled to
/// its settled answer through a separate provider before the activity capture starts, so the measured search is a single
/// call by a fresh provider (Hybrid's capability pre-check runs once per provider, so the fresh one still records it).
/// The old cancellation test cancelled inside the embedding call; here the real aggregate is in flight (held by
/// <c>Hang</c>) when the token is cancelled, and the old deadline test hung the embedding call on a fake clock; here the
/// aggregate is hung and the clock moves only once the search sits in it. The empty full-text result is a real one,
/// proven genuine by a control query the same index answers. Activities are isolated from parallel tests by the
/// <see cref="TelemetryTestScope"/> trace root, as before.
/// </remarks>
public sealed class MongoDBRetrieverTelemetryTests : RAGRealServerTestBase
{
    private const string SentinelSecret = "SENTINEL-SECRET-4e1a9c7b3d5f4a2e8b6c0d9f1a3e5b7c";
    private const string Aggregate = "AggregateAsync";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    [Fact(Timeout = 90_000)]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-rag")]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task SearchAsync_WithVectorAnn_RecordsRetrieveAnnModeAndCandidateBucket()
    {
        await SeedAsync(Chunk("c1"));
        await ProvisionAsync(vector: true, search: false);
        var options = new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.VectorAnn, NumCandidates = 50 };
        MongoDBRetriever settle = CreateProvider(options);
        await RAGSearchHelpers.SearchUntilCountAsync(settle, "query", 1, Deadline);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBRetriever provider = CreateProvider(options);

        IReadOnlyList<MongoDBSearchResult> results = await provider.SearchAsync("query");

        Assert.Single(results);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryFeature.Rag, activity.GetTagItem("mongodb.agentframework.feature"));
        Assert.Equal(MongoDBTelemetryOperation.Retrieve, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryMode.Ann, activity.GetTagItem("mongodb.agentframework.mode"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));
        Assert.Equal("11-100", activity.GetTagItem("mongodb.agentframework.candidate_bucket"));
    }

    [Fact(Timeout = 90_000)]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-rag-search")]
    [FreshDatabase("It creates and waits for a search index.")]
    public async Task SearchAsync_WithFullText_RecordsFullTextModeAndNoCandidateBucket()
    {
        // The search index maps tenant_id as a token and the text field "text". The stored chunk matches "blue widgets"
        // (the control) but not "zzzunmatched", so the measured empty result is genuine, not an index that is behind.
        await SeedAsync(Chunk("c1"));
        await ProvisionAsync(vector: false, search: true);
        MongoDBRetrieverOptions options = FullTextOptions();
        MongoDBRetriever control = CreateFullTextProvider(options);
        await RAGSearchHelpers.SearchUntilCountAsync(control, "blue widgets", 1, Deadline);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBRetriever provider = CreateFullTextProvider(options);

        IReadOnlyList<MongoDBSearchResult> results = await provider.SearchAsync("zzzunmatched");

        Assert.Empty(results);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryMode.FullText, activity.GetTagItem("mongodb.agentframework.mode"));
        Assert.Equal(MongoDBTelemetryOutcome.Empty, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(0, activity.GetTagItem("mongodb.agentframework.result_count"));
        Assert.Null(activity.GetTagItem("mongodb.agentframework.candidate_bucket"));
    }

    [Fact(Timeout = 90_000)]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-rag-hybrid")]
    [FreshDatabase("It creates and waits for vector and search indexes.")]
    public async Task SearchAsync_WithHybridRrf_RecordsDistinctRetrieveAndValidateIndexActivities()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        await SeedAsync(Chunk("c1"));
        await ProvisionAsync(vector: true, search: true);
        var options = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.HybridRrf,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        };
        MongoDBRetriever settle = CreateProvider(options);
        await RAGSearchHelpers.SearchUntilCountAsync(settle, "blue widgets", 1, Deadline);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBRetriever provider = CreateProvider(options);

        await provider.SearchAsync("blue widgets");

        IReadOnlyList<Activity> mine = activities.StoppedUnder(scope);
        Assert.Contains(mine, a => a.GetTagItem("mongodb.agentframework.operation") as string == MongoDBTelemetryOperation.Retrieve
            && a.GetTagItem("mongodb.agentframework.mode") as string == MongoDBTelemetryMode.HybridRrf);
        Assert.Contains(mine, a => a.GetTagItem("mongodb.agentframework.operation") as string == MongoDBTelemetryOperation.ValidateIndex);
    }

    [Fact(Timeout = 30_000)]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-rag")]
    public async Task SearchAsync_WhenDriverThrowsWithSentinelSecret_NeverLeaksSecretAndClassifiesUnavailable()
    {
        var injector = FaultInjector.Over(Collection).FailBefore(Aggregate, 1, OfflineException(SentinelSecret));
        var logger = new RecordingLogger<MongoDBRetriever>();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBRetriever provider = CreateProvider(collection: injector.Collection, logger: logger);

        MongoDBUnavailableException exception = await Assert.ThrowsAsync<MongoDBUnavailableException>(
            () => provider.SearchAsync("query"));

        // The secret is in the exception the caller gets, so the test proves telemetry drops it rather than never
        // seeing it; the call count proves the rule fired.
        Assert.Contains(SentinelSecret, exception.InnerException!.Message, StringComparison.Ordinal);
        Assert.Equal(1, injector.CallCount(Aggregate));
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal("unavailable", activity.GetTagItem("error.type"));
        foreach (KeyValuePair<string, string?> tag in activity.TagObjects.Select(
            t => new KeyValuePair<string, string?>(t.Key, t.Value?.ToString())))
        {
            Assert.DoesNotContain(SentinelSecret, tag.Value ?? string.Empty, StringComparison.Ordinal);
        }

        RecordedLogEntry log = Assert.Single(logger.Entries);
        Assert.DoesNotContain(SentinelSecret, log.Message, StringComparison.Ordinal);
        foreach (object? value in log.State.Select(pair => pair.Value))
        {
            Assert.DoesNotContain(SentinelSecret, value?.ToString() ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Fact(Timeout = 30_000)]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-rag")]
    public async Task SearchAsync_WhenCanceled_RecordsCancelledOutcomeDistinctFromFailed()
    {
        var injector = FaultInjector.Over(Collection).Hang(Aggregate, 1);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBRetriever provider = CreateProvider(collection: injector.Collection);
        using var cts = new CancellationTokenSource();

        // The caller cancels while the search is parked in the hung aggregate call.
        Task<IReadOnlyList<MongoDBSearchResult>> search = provider.SearchAsync("query", cts.Token);
        await injector.WaitUntilReachedAsync(Aggregate, 1, search);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);

        Assert.Equal(1, injector.CallCount(Aggregate));
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Cancelled, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Null(activity.GetTagItem("error.type"));
    }

    [Fact(Timeout = 30_000)]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-rag")]
    public async Task SearchAsync_WhenRetrievalDeadlineElapses_RecordsFailedTimeoutNotCancelled()
    {
        // A hung aggregate only ever completes once the deadline-linked token fires (the caller's own token is never
        // cancelled here): telemetry must observe the already-translated MongoDBTimeoutException rather than the raw
        // deadline-driven OperationCanceledException.
        var injector = FaultInjector.Over(Collection).Hang(Aggregate, 1);
        var clock = new ObservedClock();
        var timeout = TimeSpan.FromSeconds(30);
        var options = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            RetrievalTimeout = timeout,
        };
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBRetriever provider = CreateProvider(options, collection: injector.Collection, clock: clock);

        Task<IReadOnlyList<MongoDBSearchResult>> search = provider.SearchAsync("query");
        // The clock moves only once the search sits in the held aggregate call, with its deadline timer registered.
        await injector.WaitUntilReachedAsync(Aggregate, 1, search);
        Assert.Equal(1, clock.CountTimersDue(timeout));
        clock.Advance(timeout);

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => search);

        Assert.Equal(1, injector.CallCount(Aggregate));
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal("timeout", activity.GetTagItem("error.type"));
    }

    [Fact(Timeout = 60_000)]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-rag-search")]
    [FreshDatabase("It creates and waits for a search index.")]
    public async Task ValidateSearchIndexAsync_RecordsValidateIndexOperationAndOmitsIndexName()
    {
        // ProvisionAsync returns once the real search index is queryable, so validation (which requires readiness) passes.
        await ProvisionAsync(vector: false, search: true);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBRetriever provider = CreateFullTextProvider(FullTextOptions());

        await provider.ValidateSearchIndexAsync();

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.ValidateIndex, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.All(activity.TagObjects, tag => Assert.NotEqual("index_name", tag.Key));
    }

    private static MongoDBRetrieverOptions FullTextOptions() =>
        new()
        {
            SearchMode = MongoDBSearchMode.FullText,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        };

    private static MongoConnectionException OfflineException(string message) =>
        new(
            new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            message);
}

/// <summary>
/// The embedding phase's telemetry outcomes. The embedder runs before any collection call, so these run over
/// <see cref="LazyCollection"/> with a <see cref="FaultInjector"/> proving no call reached it, and need no Docker.
/// </summary>
public sealed class MongoDBRetrieverEmbeddingTelemetryTests
{
    private static (MongoDBRetriever Provider, FaultInjector Injector) CreateProvider(
        MongoDB.AgentFramework.Tests.RAG.RecordingEmbeddingGenerator embeddings,
        TimeSpan? retrievalTimeout = null,
        TimeProvider? clock = null)
    {
        var injector = FaultInjector.Over(LazyCollection.Create());
        var provider = new MongoDBRetriever(
            injector.Collection,
            embeddings,
            new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.VectorAnn, RetrievalTimeout = retrievalTimeout });
        if (clock is not null)
        {
            provider.TimeProvider = clock;
        }

        return (provider, injector);
    }

    [Fact(Timeout = 30_000)]
    public async Task SearchAsync_WhenTheCallerCancelsDuringEmbedding_RecordsCancelledNotFailed()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        using var cancel = new CancellationTokenSource();
        (MongoDBRetriever provider, FaultInjector injector) =
            CreateProvider(new MongoDB.AgentFramework.Tests.RAG.RecordingEmbeddingGenerator { Cancel = cancel });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.SearchAsync("query", cancel.Token));

        Assert.Empty(injector.Calls);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Cancelled, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Null(activity.GetTagItem("error.type"));
    }

    [Fact(Timeout = 30_000)]
    public async Task SearchAsync_WhenTheDeadlineElapsesDuringEmbedding_RecordsFailedTimeout()
    {
        var clock = new ObservedClock();
        var embeddings = new MongoDB.AgentFramework.Tests.RAG.RecordingEmbeddingGenerator { Delay = TimeSpan.FromMinutes(5), Clock = clock };
        var timeout = TimeSpan.FromSeconds(30);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        (MongoDBRetriever provider, FaultInjector injector) = CreateProvider(embeddings, timeout, clock);

        Task<IReadOnlyList<MongoDBSearchResult>> search = provider.SearchAsync("query");
        // No real server call is in flight in the embedding phase, so the clock may move once the embedder sits in its delay.
        DateTime limit = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!clock.HasTimerDue(TimeSpan.FromMinutes(5)))
        {
            Assert.True(DateTime.UtcNow < limit, "The embedder did not start its delay within 10 s.");
            await Task.Delay(TimeSpan.FromMilliseconds(5));
        }

        clock.Advance(timeout + TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => HangGuard.WaitAsync(search, "the search", TimeSpan.FromSeconds(10)));

        Assert.Empty(injector.Calls);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal("timeout", activity.GetTagItem("error.type"));
    }
}
