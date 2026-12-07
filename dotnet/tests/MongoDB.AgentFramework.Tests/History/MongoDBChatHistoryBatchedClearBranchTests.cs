using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.AgentFramework.Tests.Observability;
using MongoDB.Bson;
using System.Diagnostics;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// Branches of the batched clear the first test file leaves open: the batch-size boundary, an unacknowledged batch
/// delete, scope isolation, the count reported to telemetry.
/// </summary>
public sealed class MongoDBChatHistoryBatchedClearBranchTests
{
    [Theory(Timeout = 60_000)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task TheBatchSizeBoundaryDeletesEveryMessageAndReportsTheFullCount(int offset)
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        int total = MongoDBChatHistoryProvider.ClearBatchSize + offset;
        Seed(state, total, atStart: false);
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();

        long cleared = await provider.ClearMessagesAsync("session");

        Assert.Equal(total, cleared);
        Assert.Empty(state.Documents);
        // Exactly one batch is deleted outside the transaction when the session holds a batch or more, none below.
        Assert.Equal(offset >= 0 ? 1 : 0, state.DeleteManyCalls.Count(static call => !call.InTransaction));
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("outcome"));
        Assert.Equal(total, activity.GetTagItem("result_count"));
    }

    [Fact(Timeout = 60_000)]
    public async Task AnUnacknowledgedBatchDeleteFailsTheClearBeforeTheTransaction()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        Seed(state, (MongoDBChatHistoryProvider.ClearBatchSize * 2) + 5, atStart: false);
        int attemptsBefore = state.TransactionAttempts;
        state.UnacknowledgedDeletes = true;

        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.ClearMessagesAsync("session"));

        // Only the read-only support check ran; the clearing transaction never started.
        Assert.Equal(attemptsBefore + 1, state.TransactionAttempts);
        Assert.Single(state.DeleteManyCalls, static call => !call.InTransaction);
    }

    [Fact(Timeout = 60_000)]
    public async Task ALargeClearLeavesAnotherSessionAndAnotherTenantAlone()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        int total = (MongoDBChatHistoryProvider.ClearBatchSize * 2) + 5;
        Seed(state, total, atStart: false);
        int ownBefore = state.Documents.Count;
        // Foreign messages sit first in the collection, so an unscoped batch would take them first.
        BsonDocument template = state.Documents.First(static document => document["_kind"] == "message");
        for (int index = 0; index < 5; index++)
        {
            BsonDocument otherSession = template.DeepClone().AsBsonDocument;
            otherSession["_id"] = $"other-session-{index}";
            otherSession["session_id"] = "another-session";
            state.Documents.Insert(0, otherSession);
            BsonDocument otherTenant = template.DeepClone().AsBsonDocument;
            otherTenant["_id"] = $"other-tenant-{index}";
            otherTenant["scope_discriminator"] = "another-tenant";
            state.Documents.Insert(0, otherTenant);
        }


        long cleared = await provider.ClearMessagesAsync("session");

        Assert.Equal(total, cleared);
        Assert.Equal(10, state.Documents.Count(static document => document["_kind"] == "message"));
        Assert.All(
            state.Documents.Where(static document => document["_kind"] == "message"),
            static document => Assert.StartsWith("other-", document["_id"].AsString, StringComparison.Ordinal));
        Assert.True(ownBefore > 0);
    }

    [Fact(Timeout = 60_000)]
    public async Task ADriverTimeoutOnSaveLeavesTheFallbackIdsReusableByTheRetry()
    {
        var state = new HistoryCollectionState { InsertException = new TimeoutException("server selection") };
        MongoDBChatHistoryProvider provider = CreateProvider(state);

        MongoDBPersistenceException failure = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "same")]));
        Assert.IsType<TimeoutException>(failure.InnerException);
        string failedId = state.InsertAttempts[0]["stable_message_id"].AsString;

        state.InsertException = null;
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "same")]);

        // The timeout is a retryable failure, so the retry of the same batch keeps its message ID.
        Assert.Equal(failedId, state.InsertAttempts[1]["stable_message_id"].AsString);
    }

    [Fact(Timeout = 60_000)]
    public async Task ClearRemovesOnlyTheSessionsOwnLegacyReservationDocuments()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]);
        BsonDocument template = state.Documents.Single(static document => document["_kind"] == "message");
        BsonDocument own = template.DeepClone().AsBsonDocument;
        own["_id"] = "own-reservation";
        own["_kind"] = "reservation";
        BsonDocument other = template.DeepClone().AsBsonDocument;
        other["_id"] = "other-reservation";
        other["_kind"] = "reservation";
        other["session_id"] = "another-session";
        state.Documents.Add(own);
        state.Documents.Add(other);

        await provider.ClearMessagesAsync("session");

        Assert.Equal("other-reservation", Assert.Single(state.Documents)["_id"].AsString);
    }

    private static void Seed(HistoryCollectionState state, int total, bool atStart)
    {
        BsonDocument template = state.Documents.Single(static document => document["_kind"] == "message");
        for (int index = 1; index < total; index++)
        {
            BsonDocument clone = template.DeepClone().AsBsonDocument;
            clone["_id"] = $"seeded-{index}";
            clone["sequence"] = index + 1L;
            if (atStart)
            {
                state.Documents.Insert(0, clone);
            }
            else
            {
                state.Documents.Add(clone);
            }
        }
    }

    private static MongoDBChatHistoryProvider CreateProvider(HistoryCollectionState state) =>
        new(HistoryCollectionProxy.Create(state), new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "app",
            AgentId = "agent",
            SessionId = "session",
        });
}
