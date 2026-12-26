using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.AgentFramework.Tests.History;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Diagnostics;
using System.Net;

namespace MongoDB.AgentFramework.Tests.Observability;

/// <summary>
/// Proves <see cref="MongoDBChatHistoryProvider"/>'s meaningful public operations each emit exactly one
/// telemetry activity/log using only the authorized fields, that a sentinel secret embedded in a simulated
/// driver failure never reaches any log field/message or activity tag, and that cancellation is always
/// recorded as its own distinct outcome rather than a failure. These run on a real server; the operations that end
/// before any server call are in <see cref="MongoDBChatHistoryProviderTelemetryInputTests"/>.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryProviderTelemetryTests : HistoryRealServerTestBase
{
    private const string SentinelSecret = "SENTINEL-SECRET-6a1c9f3e2b7d4a80b5e1c3f9a7d2e4b6";

    [Fact]
    public async Task SaveMessagesAsync_OnSuccess_RecordsPersistOutcomeAndCount()
    {
        await PrepareAsync();
        var logger = new RecordingLogger<MongoDBChatHistoryProvider>();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBChatHistoryProvider provider = CreateProvider(Collection, logger);

        await provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "hello")]);

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryFeature.History, activity.GetTagItem("mongodb.agentframework.feature"));
        Assert.Equal(MongoDBTelemetryOperation.Persist, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));

        RecordedLogEntry log = Assert.Single(logger.Entries);
        Dictionary<string, object?> fields = log.State.ToDictionary(pair => pair.Key, pair => pair.Value);
        Assert.Equal(MongoDBTelemetryOperation.Persist, fields["operation"]);
        Assert.Equal(MongoDBTelemetryOutcome.Success, fields["outcome"]);
        Assert.Single(await MessageDocumentsAsync());
    }

    [Fact]
    public async Task GetMessagesAsync_OnSuccess_RecordsLoadOutcomeAndCount()
    {
        await PrepareAsync();
        {
            MongoDBChatHistoryProvider seeder = CreateProvider(Collection);
            await seeder.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "hi")]);
        }

        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBChatHistoryProvider provider = CreateProvider(Collection);

        IReadOnlyList<ChatMessage> messages = await provider.GetMessagesAsync(new("session"));

        Assert.Single(messages);
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.Load, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));
    }

    [Fact]
    public async Task GetMessagesAsync_WithNoMessages_RecordsEmptyOutcome()
    {
        await PrepareAsync();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBChatHistoryProvider provider = CreateProvider(Collection);

        await provider.GetMessagesAsync(new("session"));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Empty, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(0, activity.GetTagItem("mongodb.agentframework.result_count"));
    }

    [Fact]
    public async Task ClearMessagesAsync_RecordsDeleteOutcomeAndCount()
    {
        await PrepareAsync();
        {
            MongoDBChatHistoryProvider seeder = CreateProvider(Collection);
            await seeder.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "hi")]);
        }

        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBChatHistoryProvider provider = CreateProvider(Collection);

        await provider.ClearMessagesAsync(new("session"));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.Delete, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(1, activity.GetTagItem("mongodb.agentframework.result_count"));
        Assert.Empty(await AllDocumentsAsync());
    }

    [Fact]
    public async Task EnsureIndexesAsync_RecordsEnsureIndexOperationAndOmitsIndexName()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBChatHistoryProvider provider = CreateProvider(Collection);

        await provider.EnsureIndexesAsync();

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOperation.EnsureIndex, activity.GetTagItem("mongodb.agentframework.operation"));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.All(activity.TagObjects, tag => Assert.NotEqual("index_name", tag.Key));
    }

    [Fact]
    public async Task SaveMessagesAsync_WhenDriverThrowsWithSentinelSecret_NeverLeaksSecretAndClassifiesUnavailable()
    {
        await PrepareAsync();
        // The counter runs on the real server; the insert, inside the transaction, fails with the
        // secret in the driver exception's message.
        var injector = FaultInjector.Over(Collection)
            .FailBefore("InsertManyAsync", 1, OfflineException(SentinelSecret));
        var logger = new RecordingLogger<MongoDBChatHistoryProvider>();
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection, logger);

        MongoDBUnavailableException exception = await Assert.ThrowsAsync<MongoDBUnavailableException>(
            () => provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "hello")]));

        // The secret is in the exception the caller gets, so the test proves telemetry drops it rather than never
        // seeing it.
        Assert.Contains(SentinelSecret, exception.InnerException!.Message, StringComparison.Ordinal);
        Assert.Equal(["FindOneAndUpdateAsync", "InsertManyAsync"], injector.Calls);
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

        Assert.Empty(await AllDocumentsAsync());
    }

    [Fact]
    public async Task GetMessagesAsync_WithACorruptStoredPayload_ClassifiesMapping()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider(Collection);
        await provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "hello") { MessageId = "m" }]);
        UpdateResult corrupted = await Collection.UpdateOneAsync(
            new BsonDocument("_kind", "message"),
            Builders<BsonDocument>.Update.Set("message", "{"));
        Assert.Equal(1, corrupted.ModifiedCount);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();

        await Assert.ThrowsAsync<MongoDBMappingException>(() => provider.GetMessagesAsync(new("session")));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal("mapping", activity.GetTagItem("error.type"));
    }

    private static MongoDBChatHistoryProvider CreateProvider(
        IMongoCollection<BsonDocument> collection,
        ILogger<MongoDBChatHistoryProvider>? logger = null) =>
        new(collection, Options(), logger);

    private static MongoConnectionException OfflineException(string message) =>
        new(
            new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            message);
}

/// <summary>
/// The History telemetry for operations that end before any server call. The provider sits on a real collection with
/// no server behind it (<see cref="LazyCollection"/>), seen through a <see cref="FaultInjector"/> whose call log proves
/// nothing was sent, so these run in the fast loop without Docker.
/// </summary>
public sealed class MongoDBChatHistoryProviderTelemetryInputTests
{
    private readonly FaultInjector _injector = FaultInjector.Over(LazyCollection.Create());

    [Fact]
    public async Task SaveMessagesAsync_WithEmptyBatch_RecordsEmptyOutcome()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBChatHistoryProvider provider = CreateProvider();

        await provider.SaveMessagesAsync(new("session"), []);

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Empty, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal(0, activity.GetTagItem("mongodb.agentframework.result_count"));
        Assert.Empty(_injector.Calls);
    }

    [Fact]
    public async Task SaveMessagesAsync_WithAnUnserializableValue_ClassifiesMappingAndWritesNothing()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBChatHistoryProvider provider = CreateProvider();
        var message = new ChatMessage(ChatRole.User, "hello")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["p"] = double.NaN },
        };

        await Assert.ThrowsAsync<MongoDBMappingException>(() => provider.SaveMessagesAsync(new("session"), [message]));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Failed, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Equal("mapping", activity.GetTagItem("error.type"));
        Assert.Empty(_injector.Calls);
    }

    [Fact]
    public async Task GetMessagesAsync_WhenCanceled_RecordsCancelledOutcomeDistinctFromFailed()
    {
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();
        MongoDBChatHistoryProvider provider = CreateProvider();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetMessagesAsync(new("session"), cts.Token));

        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Cancelled, activity.GetTagItem("mongodb.agentframework.outcome"));
        Assert.Null(activity.GetTagItem("error.type"));
        Assert.Empty(_injector.Calls);
    }

    private MongoDBChatHistoryProvider CreateProvider() =>
        new(_injector.Collection, new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "app",
            AgentId = "agent",
        });
}
