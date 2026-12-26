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
    public async Task CreateCheckpointAsync_OnSuccess_RecordsPersistOutcomeAndCount()
    {
        var logger = new RecordingLogger<MongoDBCheckpointStore>();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore(logger: logger);

        await store.CreateCheckpointAsync("session-1", JsonSerializer.SerializeToElement("value"));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryFeature.CheckpointStore, activity.GetTagItem("mongodb.agentframework.feature"));
        Assert.Equal(MongoDBTelemetryOperation.Persist, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));

        RecordedLogEntry log = Assert.Single(logger.Entries);
        Dictionary<string, object?> fields = log.State.ToDictionary(pair => pair.Key, pair => pair.Value);
        Assert.Equal(MongoDBTelemetryOperation.Persist, fields["operation"]);
        Assert.Equal(MongoDBTelemetryOutcome.Success, fields["outcome"]);
    }

    [Fact]
    public async Task RetrieveCheckpointAsync_OnSuccess_RecordsLoadOutcomeAndCount()
    {
        MongoDBCheckpointStore seeder = CreateStore();
        CheckpointInfo saved = await seeder.CreateCheckpointAsync("session-2", JsonSerializer.SerializeToElement("value"));
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore();

        await store.RetrieveCheckpointAsync("session-2", saved);

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.Load, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));
    }

    [Fact]
    public async Task RetrieveCheckpointAsync_WhenAbsent_RecordsEmptyOutcome()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore();

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            store.RetrieveCheckpointAsync("session-3", new CheckpointInfo("session-3", "missing")).AsTask());

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Empty, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(0, activity.GetTagItem("mongodb.agentframework.result_count"));
    }

    [Fact]
    public async Task RetrieveIndexAsync_OnSuccess_RecordsListOutcomeAndCount()
    {
        await CreateStore().CreateCheckpointAsync("session-5", JsonSerializer.SerializeToElement("value"));
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore();

        Assert.Single(await store.RetrieveIndexAsync("session-5"));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.List, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));
    }

    [Fact]
    public async Task RetrieveIndexAsync_WhenEmpty_RecordsEmptyOutcome()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore();

        Assert.Empty(await store.RetrieveIndexAsync("session-6"));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Empty, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(0, activity.GetTagItem("mongodb.agentframework.result_count"));
    }

    [Fact]
    public async Task DeleteCheckpointsAsync_OnSuccess_RecordsDeleteOutcomeAndCount()
    {
        MongoDBCheckpointStore seeder = CreateStore();
        await seeder.CreateCheckpointAsync("session-7", JsonSerializer.SerializeToElement("value"));
        await seeder.CreateCheckpointAsync("session-7", JsonSerializer.SerializeToElement("value"));
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore();

        await store.DeleteCheckpointsAsync("session-7");

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.Delete, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(2, activity.GetTagItem("mongodb.agentframework.result_count"));
    }

    [Fact]
    public async Task DeleteCheckpointsAsync_WhenAbsent_RecordsEmptyOutcome()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore();

        Assert.Equal(0, await store.DeleteCheckpointsAsync("session-8"));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Empty, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(0, activity.GetTagItem("mongodb.agentframework.result_count"));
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
        Assert.Equal(MongoDBTelemetryOperation.EnsureIndex, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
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
        Assert.Equal(MongoDBTelemetryOperation.ValidateIndex, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
    }

    [Fact]
    public async Task CreateCheckpointAsync_WhenDriverThrowsWithSentinelSecret_NeverLeaksSecretAndClassifiesPersistence()
    {
        // The insert runs inside the save's transaction, after the sequence allocation.
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("InsertOneAsync", 1, OfflineException(SentinelSecret));
        var logger = new RecordingLogger<MongoDBCheckpointStore>();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore(logger: logger, collection: injector.Collection);

        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => store.CreateCheckpointAsync("session-9", JsonSerializer.SerializeToElement("value")).AsTask());

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal("persistence", activity.GetTagItem("error.type"));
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
    public async Task CreateCheckpointAsync_WhenPersistenceDeadlineElapses_RecordsFailedTimeoutNotCancelled()
    {
        // The save's first call, the sequence allocation, hangs and only completes once the deadline fires (the
        // framework hook takes no cancellation token): telemetry must see the translated MongoDBTimeoutException, not
        // the deadline's OperationCanceledException.
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName)).Hang("FindOneAndUpdateAsync", 1);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBCheckpointStore store = CreateStore(
            persistenceTimeout: TimeSpan.FromSeconds(30), collection: injector.Collection);
        var clock = new FakeTimeProvider();
        store.TimeProvider = clock;

        Task<CheckpointInfo> create = store.CreateCheckpointAsync(
            "session-timeout-2", JsonSerializer.SerializeToElement("value")).AsTask();
        await injector.WaitUntilReachedAsync("FindOneAndUpdateAsync", 1, create);

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => clock.RunAsync(() => create));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal("timeout", activity.GetTagItem("error.type"));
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
                PersistenceTimeout = persistenceTimeout,
            },
            logger: logger);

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
