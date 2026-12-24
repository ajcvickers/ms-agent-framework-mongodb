using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Observability;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Diagnostics;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// Branches of the batched clear the first test file leaves open: the batch-size boundary, an unacknowledged batch
/// delete, scope isolation, the count reported to telemetry.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryBatchedClearBranchTests : HistoryRealServerTestBase
{
    [Theory(Timeout = 60_000)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task TheBatchSizeBoundaryDeletesEveryMessageAndReportsTheFullCount(int offset)
    {
        await PrepareAsync();
        int total = MongoDBChatHistoryProvider.ClearBatchSize + offset;
        await SeedAsync(total);
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        await using MongoDBChatHistoryProvider provider = CreateProvider(RecordingCollection(recording));
        using var activities = new ActivityCapture(MongoDBTelemetry.ActivitySourceName);
        using var scope = new TelemetryTestScope();

        long cleared = await provider.ClearMessagesAsync(new("session"));

        Assert.Equal(total, cleared);
        Assert.Empty(await AllDocumentsAsync());
        // Exactly one batch is deleted outside the transaction when the session holds a batch or more, none below.
        Assert.Equal(offset >= 0 ? 1 : 0, NonTransactionalDeletes(recorder));
        Activity activity = Assert.Single(activities.StoppedUnder(scope));
        Assert.Equal(MongoDBTelemetryOutcome.Success, activity.GetTagItem("outcome"));
        Assert.Equal(total, activity.GetTagItem("result_count"));
    }

    [Fact(Timeout = 60_000)]
    public async Task AnUnacknowledgedBatchDeleteFailsTheClearBeforeTheTransaction()
    {
        await PrepareAsync();
        await SeedAsync(TwoBatchesAndFive);
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        // The batch delete forces majority write concern, so a real server always acknowledges it; the injector
        // forwards the first batch delete and reports it unacknowledged. The server did delete the batch.
        var injector = FaultInjector.Over(RecordingCollection(recording))
            .ReplaceResult<DeleteResult>("DeleteManyAsync", 1, _ => DeleteResult.Unacknowledged.Instance);
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.ClearMessagesAsync(new("session")));

        Assert.Contains("not acknowledged", exception.Message, StringComparison.Ordinal);
        Assert.Null(exception.InnerException);
        // The batch read, the support check and one batch delete; nothing after it.
        Assert.Equal(["FindAsync", "FindAsync", "DeleteManyAsync"], injector.Calls);
        // Only the read-only support check ran; the clearing transaction never started.
        Assert.Equal(1, Transactions(recorder));
        Assert.Equal(1, NonTransactionalDeletes(recorder));
        Assert.Equal(1, Count(recorder, "delete"));
        // So the counter, which only that transaction removes, is still there.
        Assert.Single(await AllDocumentsAsync(), static document => document["_kind"] == "sequence");
    }

    [Fact(Timeout = 60_000)]
    public async Task ALargeClearLeavesAnotherSessionAndAnotherTenantAlone()
    {
        await PrepareAsync();
        await using (MongoDBChatHistoryProvider setup = CreateProvider())
        {
            await setup.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        }

        BsonDocument template = Assert.Single(await MessageDocumentsAsync());
        // Foreign messages are inserted first and sit at the lowest sequences, so an unscoped batch would take them
        // first whether it walked the collection or sorted by sequence.
        var foreign = new List<BsonDocument>();
        for (int index = 0; index < 5; index++)
        {
            BsonDocument otherSession = template.DeepClone().AsBsonDocument;
            otherSession["_id"] = otherSession["stable_message_id"] = $"other-session-{index}";
            otherSession["session_id"] = "another-session";
            otherSession["sequence"] = index + 1L;
            foreign.Add(otherSession);
            BsonDocument otherTenant = template.DeepClone().AsBsonDocument;
            otherTenant["_id"] = otherTenant["stable_message_id"] = $"other-tenant-{index}";
            otherTenant["scope_discriminator"] = "another-tenant";
            otherTenant["sequence"] = index + 1L;
            foreign.Add(otherTenant);
        }

        await Collection.DeleteOneAsync(new BsonDocument("_id", template["_id"]));
        await Collection.InsertManyAsync(foreign);
        await Collection.InsertOneAsync(template);
        await LargeHistory.InsertAsync(Collection, LargeHistory.Copies(template, TwoBatchesAndFive));
        await Collection.UpdateOneAsync(
            new BsonDocument("_kind", "sequence"),
            Builders<BsonDocument>.Update.Set("sequence", (long)TwoBatchesAndFive));
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        long cleared = await provider.ClearMessagesAsync(new("session"));

        Assert.Equal(TwoBatchesAndFive, cleared);
        List<BsonDocument> left = await AllDocumentsAsync();
        Assert.Equal(10, left.Count(static document => document["_kind"] == "message"));
        Assert.All(
            left,
            static document => Assert.StartsWith("other-", document["_id"].AsString, StringComparison.Ordinal));
    }

    [Fact(Timeout = 60_000)]
    public async Task ADriverTimeoutOnSaveLeavesTheReservedPositionReusableByTheRetry()
    {
        await PrepareAsync();
        var timeout = new TimeoutException("server selection");
        string? failedId = null;
        // Records the position identity the provider derived, then fails the insert before it is sent.
        var injector = FaultInjector.Over(Collection).OnCall("InsertManyAsync", 1, args =>
        {
            failedId = args.OfType<IEnumerable<BsonDocument>>().First().Single()["stable_message_id"].AsString;
            return Task.FromException(timeout);
        });
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        MongoDBPersistenceException failure = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "same")]));
        Assert.Same(timeout, failure.InnerException);
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"], injector.Calls);
        Assert.Empty(await AllDocumentsAsync());
        Assert.NotNull(failedId);

        await provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "same")]);

        // The timeout is a retryable failure, so the retry of the same batch keeps its message ID.
        BsonDocument stored = Assert.Single(await MessageDocumentsAsync());
        Assert.Equal(failedId, stored["stable_message_id"].AsString);
        Assert.Equal(1L, stored["sequence"].AsInt64);
    }

    // Builds before L-038 wrote reservation documents; the package is unreleased, so a clear no longer looks for them
    // (no History index covers them, so that delete scanned the whole collection). It still removes the session's
    // messages and counter, and leaves any reservation document, the session's own and another session's, in place.
    [Fact(Timeout = 60_000)]
    public async Task ClearLeavesLegacyReservationDocumentsAndSendsNoQueryForThem()
    {
        await PrepareAsync();
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        await using MongoDBChatHistoryProvider provider = CreateProvider(RecordingCollection(recording));
        await provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]);
        BsonDocument template = Assert.Single(await MessageDocumentsAsync());
        BsonDocument own = template.DeepClone().AsBsonDocument;
        own["_id"] = "own-reservation";
        own["_kind"] = "reservation";
        BsonDocument other = template.DeepClone().AsBsonDocument;
        other["_id"] = "other-reservation";
        other["_kind"] = "reservation";
        other["session_id"] = "another-session";
        await Collection.InsertManyAsync([own, other]);
        recorder.Clear();

        Assert.Equal(1, await provider.ClearMessagesAsync(new("session")));

        Assert.Equal(
            ["other-reservation", "own-reservation"],
            (await AllDocumentsAsync()).Select(static d => d["_id"].AsString).OrderBy(static id => id, StringComparer.Ordinal));
        Assert.False(SentReservationQuery(recorder));
    }

    // Saves one message through the provider, then copies it to sequences 2..total and raises the counter to match.
    private async Task SeedAsync(int total)
    {
        await using (MongoDBChatHistoryProvider setup = CreateProvider())
        {
            await setup.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        }

        await LargeHistory.SeedAsync(Collection, total);
    }

}
