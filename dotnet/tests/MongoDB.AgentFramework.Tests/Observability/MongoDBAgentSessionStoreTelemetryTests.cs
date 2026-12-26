using Microsoft.Extensions.Logging;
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

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.Observability;

/// <summary>
/// Proves <see cref="MongoDBAgentSessionStore"/>'s meaningful public operations each emit exactly one telemetry
/// activity/log using only the authorized fields, that a sentinel secret embedded in a simulated driver failure
/// never reaches any log field/message or activity tag, and that cancellation is always recorded as its own
/// distinct outcome rather than a failure. Every operation runs against a real server; the driver failure is injected
/// (<see cref="FaultInjector"/>). The cancellation test never reaches a server, so it is in the fast loop:
/// <see cref="MongoDBAgentSessionStoreCancellationTelemetryTests"/>.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
public sealed class MongoDBAgentSessionStoreTelemetryTests : IAsyncLifetime
{
    private const string SentinelSecret = "SENTINEL-SECRET-9d4e2a71f8c63b0a95d7e1f4a2b8c6d0";
    private const string CollectionName = "sessions";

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
    public async Task CreateAsync_OnSuccess_RecordsPersistOutcomeAndCount()
    {
        var logger = new RecordingLogger<MongoDBAgentSessionStore>();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBAgentSessionStore store = CreateStore(logger: logger);

        await store.CreateAsync(new("session-1"), new TestSession(), new FakeSessionAgent());

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryFeature.SessionStore, activity.GetTagItem("mongodb.agentframework.feature"));
        Assert.Equal(MongoDBTelemetryOperation.Persist, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));

        RecordedLogEntry log = Assert.Single(logger.Entries);
        Dictionary<string, object?> fields = log.State.ToDictionary(pair => pair.Key, pair => pair.Value);
        Assert.Equal(MongoDBTelemetryOperation.Persist, fields["operation"]);
        Assert.Equal(MongoDBTelemetryOutcome.Success, fields["outcome"]);
    }

    [Fact]
    public async Task SetAsync_OnSuccess_RecordsPersistOutcomeAndCount()
    {
        MongoDBAgentSessionStore seeder = CreateStore();
        var agent = new FakeSessionAgent();
        await seeder.CreateAsync(new("session-2"), new TestSession(), agent);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBAgentSessionStore store = CreateStore();

        await store.SetAsync(new("session-2"), new TestSession(), agent);

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.Persist, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));
    }

    [Fact]
    public async Task GetAsync_OnSuccess_RecordsLoadOutcomeAndCount()
    {
        MongoDBAgentSessionStore seeder = CreateStore();
        var agent = new FakeSessionAgent();
        await seeder.CreateAsync(new("session-3"), new TestSession(), agent);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBAgentSessionStore store = CreateStore();

        MongoDBAgentSessionRecord? record = await store.GetAsync(new("session-3"), agent);

        Assert.NotNull(record);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.Load, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));
    }

    [Fact]
    public async Task GetAsync_WhenAbsent_RecordsEmptyOutcome()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBAgentSessionStore store = CreateStore();

        MongoDBAgentSessionRecord? record = await store.GetAsync(new("missing-session"), new FakeSessionAgent());

        Assert.Null(record);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Empty, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(0, activity.GetTagItem("mongodb.agentframework.result_count"));
    }

    [Fact]
    public async Task DeleteAsync_OnSuccess_RecordsDeleteOutcomeAndCount()
    {
        MongoDBAgentSessionStore seeder = CreateStore();
        await seeder.CreateAsync(new("session-4"), new TestSession(), new FakeSessionAgent());
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBAgentSessionStore store = CreateStore();

        bool deleted = await store.DeleteAsync(new("session-4"));

        Assert.True(deleted);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.Delete, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));
    }

    [Fact]
    public async Task DeleteAsync_WhenAbsent_RecordsEmptyOutcome()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBAgentSessionStore store = CreateStore();

        bool deleted = await store.DeleteAsync(new("missing-session"));

        Assert.False(deleted);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Empty, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(0, activity.GetTagItem("mongodb.agentframework.result_count"));
    }

    [Fact]
    public async Task ListAsync_OnSuccess_RecordsListOutcomeAndCount()
    {
        MongoDBAgentSessionStore seeder = CreateStore();
        await seeder.CreateAsync(new("session-5"), new TestSession(), new FakeSessionAgent());
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBAgentSessionStore store = CreateStore();

        MongoDBAgentSessionPage page = await store.ListAsync(null, limit: 10);

        Assert.Single(page.Items);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.List, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));
    }

    [Fact]
    public async Task ListAsync_WhenEmpty_RecordsEmptyOutcome()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBAgentSessionStore store = CreateStore();

        MongoDBAgentSessionPage page = await store.ListAsync(null, limit: 10);

        Assert.Empty(page.Items);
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
        MongoDBAgentSessionStore store = CreateStore();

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
        MongoDBAgentSessionStore seeder = CreateStore();
        await seeder.EnsureIndexesAsync();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBAgentSessionStore store = CreateStore();

        await store.ValidateIndexesAsync();

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.ValidateIndex, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
    }

    [Fact]
    public async Task CreateAsync_WhenDriverThrowsWithSentinelSecret_NeverLeaksSecretAndClassifiesFailure()
    {
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("InsertOneAsync", 1, OfflineException(SentinelSecret));
        var logger = new RecordingLogger<MongoDBAgentSessionStore>();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBAgentSessionStore store = CreateStore(logger: logger, collection: injector.Collection);

        await Assert.ThrowsAsync<MongoDBUnavailableException>(
            () => store.CreateAsync(new("session-6"), new TestSession(), new FakeSessionAgent()));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal("unavailable", activity.GetTagItem("error.type"));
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

    // An agent's own deserializer failure is not a retrieval failure (R-059), even when it throws a driver exception
    // type, so it is classified like any other exception the store doesn't map.

    public static TheoryData<Exception> AgentDeserializerFailures => new()
    {
        OfflineException("the agent's own"),
        new TimeoutException("the agent's own"),
    };

    [Theory]
    [MemberData(nameof(AgentDeserializerFailures))]
    public async Task GetAsync_WhenTheAgentsDeserializerThrows_ClassifiesTheLoadFailureAsUnknown(Exception failure)
    {
        await CreateStore().CreateAsync(new("session-8"), new TestSession(), new FakeSessionAgent());
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBAgentSessionStore store = CreateStore();

        Exception thrown = await Assert.ThrowsAnyAsync<Exception>(
            () => store.GetAsync(new("session-8"), new FakeSessionAgent { DeserializeFailure = failure }));

        Assert.Same(failure, thrown);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.Load, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal("unknown", activity.GetTagItem("error.type"));
    }

    // A driver failure in the read a write makes after a conflict or a no-match is a persistence failure (R-059).

    [Theory]
    [InlineData("create")]
    [InlineData("set")]
    [InlineData("delete")]
    public async Task AWrite_WhenItsFollowUpReadFails_ClassifiesTheFailureAsUnavailable(string trigger)
    {
        FollowUpRead write = await SessionStoreFollowUpReads.ArrangeAsync(_db.Collection(CollectionName), trigger);
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindAsync", 1, OfflineException("simulated connection failure"));
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBAgentSessionStore store = CreateStore(collection: injector.Collection);

        await Assert.ThrowsAsync<MongoDBUnavailableException>(() => write.Run(store, CancellationToken.None));

        Assert.Equal([write.Write, "FindAsync"], injector.Calls);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(
            trigger == "delete" ? MongoDBTelemetryOperation.Delete : MongoDBTelemetryOperation.Persist,
            activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal("unavailable", activity.GetTagItem("error.type"));
    }

    private MongoDBAgentSessionStore CreateStore(
        ILogger<MongoDBAgentSessionStore>? logger = null,
        IMongoCollection<BsonDocument>? collection = null) =>
        new(
            collection ?? _db.Collection(CollectionName),
            new MongoDBAgentSessionStoreOptions { ApplicationId = "app", AgentId = "agent" },
            logger: logger);

    private static MongoConnectionException OfflineException(string message) =>
        new(
            new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            message);
}
