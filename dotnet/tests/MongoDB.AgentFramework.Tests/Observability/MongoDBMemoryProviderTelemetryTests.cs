using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Diagnostics;
using System.Net;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.Observability;

/// <summary>
/// Proves <see cref="MongoDBMemoryProvider"/>'s meaningful public operations each emit exactly one telemetry
/// activity/log using only the authorized fields, that a sentinel secret embedded in a simulated driver
/// failure never reaches any log field/message or activity tag, and that cancellation is always recorded as
/// its own distinct outcome rather than a failure. These run on a real Atlas Local server; the injected faults (a driver
/// connection failure, hung calls) go through a <see cref="FaultInjector"/> over the real collection.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
public sealed class MongoDBMemoryProviderTelemetryTests : MemoryRealServerTestBase
{
    private const string SentinelSecret = "SENTINEL-SECRET-9d3b7f2c4a1e4b6c8f0a2d5e7b9c1f3a";
    private const string Aggregate = "AggregateAsync";
    private const string Insert = "InsertManyAsync";

    private static MongoDBMemoryScope UserScope => new() { ApplicationId = "app", UserId = "u" };

    [Fact]
    public async Task StoreAsync_OnSuccess_RecordsPersistOutcomeAndCount()
    {
        await PrepareAsync();
        var logger = new RecordingLogger<MongoDBMemoryProvider>();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBMemoryProvider provider = CreateLoggingProvider(logger);

        await provider.StoreAsync([new ChatMessage(ChatRole.User, "blue preference")], UserScope);

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryFeature.Memory, activity.GetTagItem("mongodb.agentframework.feature"));
        Assert.Equal(MongoDBTelemetryOperation.Persist, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));

        RecordedLogEntry log = Assert.Single(logger.Entries);
        Dictionary<string, object?> fields = log.State.ToDictionary(pair => pair.Key, pair => pair.Value);
        Assert.Equal(MongoDBTelemetryOperation.Persist, fields["operation"]);
        Assert.Equal(MongoDBTelemetryOutcome.Success, fields["outcome"]);
        Assert.Equal(1, fields["result_count"]);
        Assert.Single(await AllDocumentsAsync());
    }

    [FreshDatabase("It creates and waits for a vector search index.")]
    [Fact]
    public async Task SearchAsync_OnSuccess_RecordsRetrieveOutcomeModeAndCandidateBucket()
    {
        await PrepareAsync();
        MongoDBMemoryProvider provider = CreateProvider();
        await EnsureQueryableIndexAsync(provider);
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "blue")], UserScope);
        // The vector index catches up asynchronously: wait until the stored document is searchable (these polling
        // searches finish before the telemetry scope below starts, so they are not under it).
        await SearchUntilAsync(provider, "blue", UserScope);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();

        IReadOnlyList<MongoDBMemorySearchResult> results = await provider.SearchAsync("blue", UserScope);

        Assert.Single(results);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.Retrieve, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryMode.Ann, activity.GetTagItem("mongodb.agentframework.mode"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));
        Assert.NotNull(activity.GetTagItem("mongodb.agentframework.candidate_bucket"));
    }

    [FreshDatabase("It creates and waits for a vector search index.")]
    [Fact]
    public async Task SearchAsync_WithNoMatches_RecordsEmptyOutcome()
    {
        await PrepareAsync();
        MongoDBMemoryProvider provider = CreateProvider();
        await EnsureQueryableIndexAsync(provider);
        // A genuine empty result: a queryable index over a collection that holds no documents.
        Assert.Empty(await AllDocumentsAsync());
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();

        await provider.SearchAsync("blue", UserScope);

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Empty, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(0, activity.GetTagItem("mongodb.agentframework.result_count"));
    }

    [Fact]
    public async Task SearchAsync_WhenDriverThrowsWithSentinelSecret_NeverLeaksSecretAndClassifiesUnavailable()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection).FailBefore(Aggregate, 1, OfflineException(SentinelSecret));
        var logger = new RecordingLogger<MongoDBMemoryProvider>();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBMemoryProvider provider = CreateLoggingProvider(logger, injector.Collection);

        MongoDBUnavailableException exception = await Assert.ThrowsAsync<MongoDBUnavailableException>(
            () => provider.SearchAsync("blue", UserScope));

        // The secret is in the exception the caller gets, so the test proves telemetry drops it rather than never
        // seeing it.
        Assert.Contains(SentinelSecret, exception.InnerException!.Message, StringComparison.Ordinal);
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
    public async Task SearchAsync_WhenCanceled_RecordsCancelledOutcomeDistinctFromFailed()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection).Hang(Aggregate, 1);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBMemoryProvider provider = CreateProvider(injector.Collection);
        using var cts = new CancellationTokenSource();

        // The caller cancels while the search is parked in the hung server call.
        Task<IReadOnlyList<MongoDBMemorySearchResult>> search =
            provider.SearchAsync("blue", UserScope, cancellationToken: cts.Token);
        await injector.WaitUntilReachedAsync(Aggregate, 1, search);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Cancelled, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Null(activity.GetTagItem("error.type"));
    }

    [Fact(Timeout = 30_000)]
    public async Task StoreAsync_WhenPersistenceDeadlineElapses_RecordsFailedTimeoutNotCancelled()
    {
        // A hung insert only ever completes once the deadline-linked token fires (never the caller's own
        // token, which is never cancelled here): telemetry must observe the already-translated
        // MongoDBTimeoutException, not the raw deadline-driven OperationCanceledException.
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection).Hang(Insert, 1);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        var clock = new FakeTimeProvider();
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection,
            options: new MongoDBMemoryProviderOptions { PersistenceTimeout = TimeSpan.FromSeconds(30) },
            clock: clock);

        Task<int> store = provider.StoreAsync([new ChatMessage(ChatRole.User, "blue preference")], UserScope);
        // The clock moves only once the store is parked in the hung server call, never while a real call is in flight.
        await injector.WaitUntilReachedAsync(Insert, 1, store);
        clock.Advance(TimeSpan.FromSeconds(31));

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => store);

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal("timeout", activity.GetTagItem("error.type"));
    }

    [Fact(Timeout = 30_000)]
    public async Task SearchAsync_WhenRetrievalDeadlineElapses_RecordsFailedTimeoutNotCancelled()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection).Hang(Aggregate, 1);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        var clock = new FakeTimeProvider();
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection,
            options: new MongoDBMemoryProviderOptions { RetrievalTimeout = TimeSpan.FromSeconds(30) },
            clock: clock);

        Task<IReadOnlyList<MongoDBMemorySearchResult>> search = provider.SearchAsync("blue", UserScope);
        await injector.WaitUntilReachedAsync(Aggregate, 1, search);
        clock.Advance(TimeSpan.FromSeconds(31));

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => search);

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal("timeout", activity.GetTagItem("error.type"));
    }

    [Fact]
    public async Task DeleteByIdAsync_RecordsDeleteOutcomeAndCount()
    {
        await PrepareAsync();
        MongoDBMemoryProvider provider = CreateProvider();
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "blue preference")], UserScope);
        string id = Assert.Single(await AllDocumentsAsync())["_id"].ToString()!;
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();

        await provider.DeleteByIdAsync(id, UserScope);

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.Delete, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));
        Assert.Empty(await AllDocumentsAsync());
    }

    [Fact]
    public async Task ListAsync_RecordsListOutcomeAndCount()
    {
        await PrepareAsync();
        MongoDBMemoryProvider provider = CreateProvider();
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "blue preference")], UserScope);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();

        MongoDBMemoryPage listed = await provider.ListAsync(UserScope);

        Assert.Single(listed.Items);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.List, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));
    }

    [FreshDatabase("It creates a vector search index and lists the indexes.")]
    [Fact]
    public async Task EnsureVectorSearchIndexAsync_RecordsEnsureIndexOperationAndOmitsIndexName()
    {
        await PrepareAsync();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBMemoryProvider provider = CreateProvider();

        await provider.EnsureVectorSearchIndexAsync();

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.EnsureIndex, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.All(activity.TagObjects, tag => Assert.NotEqual("index_name", tag.Key));
        Assert.Contains(await ListRealIndexesAsync(), index => index["name"] == IndexName);
    }

    // CreateProvider in the base has no logger parameter.
    private MongoDBMemoryProvider CreateLoggingProvider(
        ILogger<MongoDBMemoryProvider> logger, IMongoCollection<BsonDocument>? collection = null) =>
        new(
            collection ?? Collection,
            new RecordingEmbeddingGenerator(),
            new MongoDBMemoryProviderOptions
            {
                StateFactory = _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope
                {
                    ApplicationId = "app",
                    UserId = "u",
                }),
                NumCandidates = 10,
            },
            logger: logger);

    private static MongoConnectionException OfflineException(string message) =>
        new(
            new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            message);
}
