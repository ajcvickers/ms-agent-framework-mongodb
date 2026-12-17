using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Persistence;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.Observability;

/// <summary>
/// Proves <see cref="MongoDBCheckpointStore"/>'s meaningful public operations each emit exactly one telemetry
/// activity/log using only the authorized fields, that a sentinel secret embedded in a simulated driver
/// failure never reaches any log field/message or activity tag, and that cancellation is always recorded as
/// its own distinct outcome rather than a failure. Every operation runs against a real server; the driver failure
/// and the hung call are injected (<see cref="FaultInjector"/>). The cancellation test never reaches a server, so it
/// is in the fast loop: <see cref="MongoDBCheckpointStoreCancellationTelemetryTests"/>.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
public sealed class MongoDBCheckpointStoreTelemetryTests : IAsyncLifetime
{
    private const string SentinelSecret = "SENTINEL-SECRET-3f7b1e9c5a2d8046b9e3f1c7a5d0b2e8";
    private const string CollectionName = "checkpoints";

    private RealDatabase _db = null!;

    public async ValueTask InitializeAsync() =>
        _db = await RealDatabase.ForSharedTestAsync(GetType(), CollectionName);

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    public async Task SaveCheckpointAsync_OnSuccess_RecordsPersistOutcomeAndCount()
    {
        var logger = new RecordingLogger<MongoDBCheckpointStore>();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore(logger: logger);

        await store.SaveCheckpointAsync("session-1", "checkpoint-1", JsonSerializer.SerializeToElement("value"));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryFeature.CheckpointStore, activity.GetTagItem("feature"));
        Assert.Equal(MongoDBTelemetryOperation.Persist, activity.GetTagItem("operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("outcome"));
        Assert.Equal(1, activity.GetTagItem("result_count"));

        RecordedLogEntry log = Assert.Single(logger.Entries);
        Dictionary<string, object?> fields = log.State.ToDictionary(pair => pair.Key, pair => pair.Value);
        Assert.Equal(MongoDBTelemetryOperation.Persist, fields["operation"]);
        Assert.Equal(MongoDBTelemetryOutcome.Success, fields["outcome"]);
    }

    [Fact]
    public async Task LoadCheckpointAsync_OnSuccess_RecordsLoadOutcomeAndCount()
    {
        MongoDBCheckpointStore seeder = CreateStore();
        await seeder.SaveCheckpointAsync("session-2", "checkpoint-1", JsonSerializer.SerializeToElement("value"));
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore();

        MongoDBCheckpointRecord? record = await store.LoadCheckpointAsync("session-2", "checkpoint-1");

        Assert.NotNull(record);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.Load, activity.GetTagItem("operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("outcome"));
        Assert.Equal(1, activity.GetTagItem("result_count"));
    }

    [Fact]
    public async Task LoadCheckpointAsync_WhenAbsent_RecordsEmptyOutcome()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore();

        MongoDBCheckpointRecord? record = await store.LoadCheckpointAsync("session-3", "missing-checkpoint");

        Assert.Null(record);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Empty, activity.GetTagItem("outcome"));
        Assert.Equal(0, activity.GetTagItem("result_count"));
    }

    [Fact]
    public async Task GetLatestCheckpointAsync_OnSuccess_RecordsLoadOutcomeAndCount()
    {
        MongoDBCheckpointStore seeder = CreateStore();
        await seeder.SaveCheckpointAsync("session-4", "checkpoint-1", JsonSerializer.SerializeToElement("value"));
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore();

        MongoDBCheckpointRecord? record = await store.GetLatestCheckpointAsync("session-4");

        Assert.NotNull(record);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.Load, activity.GetTagItem("operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("outcome"));
        Assert.Equal(1, activity.GetTagItem("result_count"));
    }

    [Fact]
    public async Task ListCheckpointsAsync_OnSuccess_RecordsListOutcomeAndCount()
    {
        MongoDBCheckpointStore seeder = CreateStore();
        await seeder.SaveCheckpointAsync("session-5", "checkpoint-1", JsonSerializer.SerializeToElement("value"));
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore();

        MongoDBCheckpointPage page = await store.ListCheckpointsAsync("session-5", limit: 10);

        Assert.Single(page.Items);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.List, activity.GetTagItem("operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("outcome"));
        Assert.Equal(1, activity.GetTagItem("result_count"));
    }

    [Fact]
    public async Task ListCheckpointsAsync_WhenEmpty_RecordsEmptyOutcome()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore();

        MongoDBCheckpointPage page = await store.ListCheckpointsAsync("session-6", limit: 10);

        Assert.Empty(page.Items);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Empty, activity.GetTagItem("outcome"));
        Assert.Equal(0, activity.GetTagItem("result_count"));
    }

    [Fact]
    public async Task DeleteCheckpointAsync_OnSuccess_RecordsDeleteOutcomeAndCount()
    {
        MongoDBCheckpointStore seeder = CreateStore();
        await seeder.SaveCheckpointAsync("session-7", "checkpoint-1", JsonSerializer.SerializeToElement("value"));
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore();

        bool deleted = await store.DeleteCheckpointAsync("session-7", "checkpoint-1");

        Assert.True(deleted);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.Delete, activity.GetTagItem("operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("outcome"));
        Assert.Equal(1, activity.GetTagItem("result_count"));
    }

    [Fact]
    public async Task DeleteCheckpointAsync_WhenAbsent_RecordsEmptyOutcome()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore();

        bool deleted = await store.DeleteCheckpointAsync("session-8", "missing-checkpoint");

        Assert.False(deleted);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Empty, activity.GetTagItem("outcome"));
        Assert.Equal(0, activity.GetTagItem("result_count"));
    }

    [Fact]
    [FreshDatabase("It creates the store's indexes, which the shared database's structure check would report.")]
    public async Task EnsureIndexesAsync_RecordsEnsureIndexOperationAndOmitsIndexName()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore();

        await store.EnsureIndexesAsync();

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.EnsureIndex, activity.GetTagItem("operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("outcome"));
        Assert.All(activity.TagObjects, tag => Assert.NotEqual("index_name", tag.Key));
    }

    [Fact]
    [FreshDatabase("It creates the store's indexes, which the shared database's structure check would report.")]
    public async Task ValidateIndexesAsync_RecordsValidateIndexOperation()
    {
        MongoDBCheckpointStore seeder = CreateStore();
        await seeder.EnsureIndexesAsync();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore();

        await store.ValidateIndexesAsync();

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.ValidateIndex, activity.GetTagItem("operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("outcome"));
    }

    [Fact]
    public async Task SaveCheckpointAsync_WhenDriverThrowsWithSentinelSecret_NeverLeaksSecretAndClassifiesPersistence()
    {
        // The insert runs inside the save's transaction, after the sequence allocation.
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("InsertOneAsync", 1, OfflineException(SentinelSecret));
        var logger = new RecordingLogger<MongoDBCheckpointStore>();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore(logger: logger, collection: injector.Collection);

        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => store.SaveCheckpointAsync("session-9", "checkpoint-1", JsonSerializer.SerializeToElement("value")));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("outcome"));
        Assert.Equal("persistence", activity.GetTagItem("error_category"));
        foreach (KeyValuePair<string, string?> tag in activity.TagObjects.Select(
            t => new KeyValuePair<string, string?>(t.Key, t.Value?.ToString())))
        {
            Assert.DoesNotContain(SentinelSecret, tag.Value ?? string.Empty, StringComparison.Ordinal);
        }

        RecordedLogEntry log = Assert.Single(logger.Entries);
        Assert.Null(log.Exception); // the caught driver exception is never handed to the logger
        Assert.DoesNotContain(SentinelSecret, log.Message, StringComparison.Ordinal);
        foreach (object? value in log.State.Select(pair => pair.Value))
        {
            Assert.DoesNotContain(SentinelSecret, value?.ToString() ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SaveCheckpointAsync_WhenPersistenceDeadlineElapses_RecordsFailedTimeoutNotCancelled()
    {
        // The save's first call, its pre-check read (before any session or transaction), hangs and only ever
        // completes once the deadline-linked token fires (the caller's own token is never cancelled here): telemetry
        // must observe the already-translated MongoDBTimeoutException, not the raw deadline-driven
        // OperationCanceledException.
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName)).Hang("FindAsync", 1);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore(
            persistenceTimeout: TimeSpan.FromSeconds(30), collection: injector.Collection);
        var clock = new FakeTimeProvider();
        store.TimeProvider = clock;

        Task<MongoDBCheckpointRecord> save = store.SaveCheckpointAsync(
            "session-timeout", "checkpoint-1", JsonSerializer.SerializeToElement("value"));
        await injector.WaitUntilReachedAsync("FindAsync", 1, save);

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => clock.RunAsync(() => save));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("outcome"));
        Assert.Equal("timeout", activity.GetTagItem("error_category"));
    }

    [Fact]
    public async Task CreateCheckpointAsync_WhenPersistenceDeadlineElapses_RecordsFailedTimeoutNotCancelled()
    {
        // As above, through the framework hook, which takes no cancellation token at all.
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName)).Hang("FindAsync", 1);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore(
            persistenceTimeout: TimeSpan.FromSeconds(30), collection: injector.Collection);
        var clock = new FakeTimeProvider();
        store.TimeProvider = clock;

        Task<CheckpointInfo> create = store.CreateCheckpointAsync(
            "session-timeout-2", JsonSerializer.SerializeToElement("value")).AsTask();
        await injector.WaitUntilReachedAsync("FindAsync", 1, create);

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => clock.RunAsync(() => create));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("outcome"));
        Assert.Equal("timeout", activity.GetTagItem("error_category"));
    }

    private MongoDBCheckpointStore CreateStore(
        ILogger<MongoDBCheckpointStore>? logger = null,
        TimeSpan? persistenceTimeout = null,
        IMongoCollection<BsonDocument>? collection = null) =>
        new(
            collection ?? _db.Collection(CollectionName),
            new MongoDBCheckpointStoreOptions
            {
                WorkflowId = "workflow",
                ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
                PersistenceTimeout = persistenceTimeout,
            },
            logger);

    // The secret is both the exception's message and the server's errmsg, so a leak of either is caught.
    private static MongoCommandException OfflineException(string message) =>
        new(
            new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            message,
            new BsonDocument(),
            new BsonDocument
            {
                { "ok", 0 },
                { "code", 50 },
                { "errmsg", message },
            });
}
