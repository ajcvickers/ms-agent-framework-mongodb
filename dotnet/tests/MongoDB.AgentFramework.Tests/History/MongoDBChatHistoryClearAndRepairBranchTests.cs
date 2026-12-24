using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>Branches of the transactional clear and the sequence-counter repair that other tests do not reach.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryClearAndRepairBranchTests : HistoryRealServerTestBase
{
    // A clear whose delete the server did not acknowledge is a failure, not "0 messages cleared".
    [Fact(Timeout = 30_000)]
    public async Task AClearWhoseDeleteIsNotAcknowledgedFailsInsteadOfReportingSuccess()
    {
        await PrepareAsync();
        await using (MongoDBChatHistoryProvider setup = CreateProvider())
        {
            await setup.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]);
        }

        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        // Deletes inside a transaction are always acknowledged, so the injector forwards the transaction's message
        // delete and reports it unacknowledged.
        var injector = FaultInjector.Over(RecordingCollection(recording))
            .ReplaceResult<DeleteResult>("DeleteManyAsync", 1, _ => DeleteResult.Unacknowledged.Instance);
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.ClearMessagesAsync(new("session")));

        Assert.Contains("not acknowledged", exception.Message, StringComparison.Ordinal);
        Assert.Null(exception.InnerException);
        // The batch read, then the transaction's counter and message deletes; nothing for legacy reservations.
        Assert.Equal(["FindAsync", "DeleteOneAsync", "DeleteManyAsync"], injector.Calls);
        Assert.False(SentReservationQuery(recorder));
        // The failure aborts the transaction, so its deletes are rolled back and nothing is committed.
        Assert.Equal(1, Count(recorder, "abortTransaction"));
        Assert.Equal(0, Count(recorder, "commitTransaction"));
        Assert.Equal(["x"], (await MessageDocumentsAsync()).Select(static d => d["message_id"].AsString));
    }

    // The sequence-index duplicate is recognized whatever exception type carries it, so the counter repair runs.
    // A regression that retries the repair without a bound would recurse forever, so this fails by timeout instead of hanging.
    // InsertManyAsync on a real server always reports a duplicate as a MongoBulkWriteException, so these two shapes are
    // produced by real commands that hit the real sequence index (an upserting findAndModify and a single insert) and
    // the captured exceptions are replayed at the save's insert and at the retry's.
    [Theory(Timeout = 30_000)]
    [InlineData("command")]
    [InlineData("write")]
    public async Task ASequenceIndexDuplicateReportedAsACommandOrWriteExceptionStillTriggersTheRepairAndOneRetry(string shape)
    {
        await PrepareAsync();
        await using (MongoDBChatHistoryProvider setup = CreateProvider())
        {
            await setup.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        }

        MongoException duplicate = shape == "command" ? await CommandDuplicateAsync() : await WriteDuplicateAsync();
        Assert.Contains("index: history_scoped_sequence", duplicate.Message, StringComparison.Ordinal);
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        var injector = FaultInjector.Over(RecordingCollection(recording))
            .FailBefore("InsertManyAsync", 1, duplicate)
            .FailBefore("InsertManyAsync", 2, duplicate);
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "b") { MessageId = "b" }]));

        Assert.True(exception.Message.Contains("raising the counter did not help", StringComparison.Ordinal), exception.Message);
        Assert.Same(duplicate, exception.InnerException);
        // The save, the repair (its read and its non-transactional counter upsert) and exactly one retry.
        Assert.Equal(
            [
                "FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync", "FindAsync",
                "FindAsync", "FindOneAndUpdateAsync",
                "FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync", "FindAsync",
            ],
            injector.Calls);
        // Two transactions, not an unbounded loop; both aborted, neither committed.
        Assert.Equal(2, Transactions(recorder));
        Assert.Equal(2, Count(recorder, "abortTransaction"));
        Assert.Equal(0, Count(recorder, "commitTransaction"));
        Assert.Equal(["a"], (await MessageDocumentsAsync()).Select(static d => d["message_id"].AsString));
        Assert.Equal(
            1L,
            Assert.Single(await AllDocumentsAsync(), static d => d["_kind"] == "sequence")["sequence"].ToInt64());
    }

    // A real MongoCommandException: an upserting findAndModify that would insert a second message at sequence 1.
    private async Task<MongoException> CommandDuplicateAsync()
    {
        BsonDocument copy = await DuplicateOfTheStoredMessageAsync();
        return await Assert.ThrowsAsync<MongoCommandException>(
            () => Collection.FindOneAndReplaceAsync(
                new BsonDocument("_id", copy["_id"]),
                copy,
                new FindOneAndReplaceOptions<BsonDocument> { IsUpsert = true }));
    }

    // A real MongoWriteException: a single insert of a second message at sequence 1.
    private async Task<MongoException> WriteDuplicateAsync()
    {
        BsonDocument copy = await DuplicateOfTheStoredMessageAsync();
        return await Assert.ThrowsAsync<MongoWriteException>(() => Collection.InsertOneAsync(copy));
    }

    // A copy of the stored message under a new id, so its only clash is the sequence.
    private async Task<BsonDocument> DuplicateOfTheStoredMessageAsync()
    {
        BsonDocument copy = Assert.Single(await MessageDocumentsAsync()).DeepClone().AsBsonDocument;
        copy["_id"] = copy["stable_message_id"] = copy["message_id"] = "probe";
        return copy;
    }

}

/// <summary>Cancellation aborts the transaction, on Atlas Local.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryCancelAbortTests : HistoryRealServerTestBase
{
    // A cancelled transaction is aborted on the server by the provider itself (abortTransaction is sent with its own
    // deadline) and never committed, before and after the write the cancel interrupts. The kill-session backstop alone
    // would also unblock the next save, so the existing stranding tests cannot tell these apart.
    [Theory]
    [InlineData("save", "before-insert")]
    [InlineData("save", "after-insert")]
    [InlineData("clear", "before-delete")]
    [InlineData("clear", "after-delete")]
    public async Task ACancelledTransactionIsAbortedNotCommitted(string operation, string when)
    {
        await PrepareAsync();
        await using (MongoDBChatHistoryProvider seed = CreateProvider())
        {
            await seed.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        }

        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        using var cancellation = new CancellationTokenSource();
        Func<Task> cancel = () =>
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        };
        var injector = FaultInjector.Over(RecordingCollection(recording));
        // "after-delete" for a clear fires after the LAST delete (the message delete), so only the explicit check
        // before the commit can notice the cancellation. The "after" cases cancel once the server has completed
        // the write inside the transaction.
        string[] expectedCalls;
        switch (operation, when)
        {
            case ("save", "before-insert"):
                injector.OnCall("InsertManyAsync", 1, cancel);
                expectedCalls = ["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"];
                break;
            case ("save", _):
                injector.OnCallCompleted("InsertManyAsync", 1, cancel);
                expectedCalls = ["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"];
                break;
            case (_, "before-delete"):
                injector.OnCall("DeleteManyAsync", 1, cancel);
                expectedCalls = ["FindAsync", "DeleteOneAsync", "DeleteManyAsync"];
                break;
            default:
                injector.OnCallCompleted("DeleteManyAsync", 1, cancel);
                expectedCalls = ["FindAsync", "DeleteOneAsync", "DeleteManyAsync"];
                break;
        }

        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => operation == "save"
                ? provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }], cancellation.Token)
                : provider.ClearMessagesAsync(new("session"), cancellation.Token));

        Assert.Equal(expectedCalls, injector.Calls);
        Assert.False(SentReservationQuery(recorder));
        // The abort is awaited before the cancellation propagates, so no polling is needed.
        Assert.Contains("abortTransaction", recorder.Commands);
        Assert.DoesNotContain("commitTransaction", recorder.Commands);
        // Nothing the transaction wrote or deleted persists.
        Assert.Equal(["seed"], (await MessageDocumentsAsync()).Select(static d => d["message_id"].AsString));
        Assert.Equal(
            1L,
            Assert.Single(await AllDocumentsAsync(), static d => d["_kind"] == "sequence")["sequence"].ToInt64());
    }

    // The provider's own abort can fail. Here the transaction is already aborted when the provider aborts it, so the
    // driver rejects the second abort client-side (InvalidOperationException) without sending it. The failure is
    // swallowed: the caller still sees a cancellation, and a framework save of id-less messages stays retryable, so the
    // retry reuses the reserved position and stores the message once. The hook runs once the write inside the transaction has
    // completed on the server (for a clear, the last delete), so the provider's own check before the commit cancels.
    [Theory]
    [InlineData("save")]
    [InlineData("clear")]
    public async Task ACancelledTransactionWhoseOwnAbortFailsStillSurfacesAsCancellation(string operation)
    {
        await PrepareAsync();
        await using (MongoDBChatHistoryProvider seed = CreateProvider())
        {
            await seed.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        }

        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        using var cancellation = new CancellationTokenSource();
        string? attemptedId = null;
        Func<object?[], Task> abortThenCancel = async args =>
        {
            attemptedId = args.OfType<IEnumerable<BsonDocument>>().FirstOrDefault()?.Single()["stable_message_id"].AsString;
            var handle = (IClientSessionHandle)args[0]!;
            await handle.AbortTransactionAsync();
            // The premise: a second abort is rejected client-side.
            await Assert.ThrowsAsync<InvalidOperationException>(() => handle.AbortTransactionAsync());
            cancellation.Cancel();
        };
        var injector = FaultInjector.Over(RecordingCollection(recording));
        string[] expectedCalls;
        if (operation == "save")
        {
            injector.OnCallCompleted("InsertManyAsync", 1, abortThenCancel);
            expectedCalls = ["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"];
        }
        else
        {
            injector.OnCallCompleted("DeleteManyAsync", 1, abortThenCancel);
            expectedCalls = ["FindAsync", "DeleteOneAsync", "DeleteManyAsync"];
        }

        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);
        var session = new MongoDBChatHistoryTransactionEdgeCaseTests.EdgeCaseSession("session");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => operation == "save"
                ? provider.InvokedAsync(Invoked(session), cancellation.Token).AsTask()
                : provider.ClearMessagesAsync(new("session"), cancellation.Token));

        Assert.Equal(expectedCalls, injector.Calls);
        Assert.False(SentReservationQuery(recorder));
        // Only the hook's abort reached the server; the provider's was rejected before it was sent. Nothing committed.
        Assert.Equal(1, Count(recorder, "abortTransaction"));
        Assert.Equal(0, Count(recorder, "commitTransaction"));
        Assert.Equal(["seed"], (await MessageDocumentsAsync()).Select(static d => d["message_id"].AsString));
        Assert.Equal(
            1L,
            Assert.Single(await AllDocumentsAsync(), static d => d["_kind"] == "sequence")["sequence"].ToInt64());
        if (operation == "save")
        {
            // A cancellation is retryable: the failed attempt keeps its reserved position (base 0) for the retry.
            Assert.NotNull(attemptedId);
            Assert.Equal(2, session.StateBag.Count);
            System.Text.Json.JsonElement state = session.StateBag.Serialize().GetProperty(provider.StateKeys.Single());
            Assert.Equal(1L, state.GetProperty("next").GetInt64());
            string lineage = state.GetProperty("lineage").GetString()!;
            System.Text.Json.JsonElement failed = Assert.Single(
                state.GetProperty("batches").EnumerateObject()).Value.GetProperty("failed");
            Assert.Equal(0L, Assert.Single(failed.EnumerateArray()).GetProperty("base").GetInt64());
            Assert.Equal(MongoDBChatHistoryProvider.PositionMessageId(lineage, 0), attemptedId);

            await provider.InvokedAsync(Invoked(session), default);

            List<BsonDocument> stored = await MessageDocumentsAsync();
            Assert.Equal(2, stored.Count);
            Assert.Equal(attemptedId, stored[1]["stable_message_id"].AsString);
            // After the committed retry only the cursor stays; no batch is pending.
            Assert.Equal(2, session.StateBag.Count);
            Assert.Empty(session.StateBag.Serialize().GetProperty(provider.StateKeys.Single())
                .GetProperty("batches").EnumerateObject());
        }
    }

    // One id-less message, so the save reserves a position in the session's retry state.
    private static ChatHistoryProvider.InvokedContext Invoked(AgentSession session) =>
        new(
            new MongoDBChatHistoryTransactionEdgeCaseTests.EdgeCaseAgent(),
            session,
            [new ChatMessage(ChatRole.User, "retry me")],
            []);
}
