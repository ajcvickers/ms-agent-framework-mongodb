using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// Only the two shapes an unsupported deployment produces are capability errors; any other code-20 reply or
/// <see cref="NotSupportedException"/> is not, so a real failure is never reported as "no transactions here". The
/// look-alikes are injected at the first command inside each real transaction (the save's counter update, the clear's
/// counter delete), so they leave the transaction body as a real "no transactions" reply would. The Checkpoint Store's
/// counterparts are in <c>MongoDBCheckpointStoreBehaviorTests</c>.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class TransactionUnsupportedGuardTests : HistoryRealServerTestBase
{
    [Fact]
    public async Task HistoryOtherCodeTwentyRepliesAreNotCapabilityErrors()
    {
        MongoCommandException injected = ServerErrors.CommandFailed(20, "IllegalOperation: something else");
        (FaultInjector injector, CommandRecorder recorder, MongoClient recording) = await PrepareFailingAsync(injected);
        using (recording)
        {
            await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

            MongoDBPersistenceException save = await Assert.ThrowsAsync<MongoDBPersistenceException>(
                () => provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]));
            MongoDBPersistenceException clear = await Assert.ThrowsAsync<MongoDBPersistenceException>(
                () => provider.ClearMessagesAsync(new("session")));

            Assert.Same(injected, save.InnerException);
            Assert.Same(injected, clear.InnerException);
            await AssertNothingTransactionalReachedTheServerAsync(injector, recorder);
        }
    }

    [Fact]
    public async Task HistoryAnUnrelatedNotSupportedExceptionIsNotACapabilityError()
    {
        var injected = new NotSupportedException("something else");
        (FaultInjector injector, CommandRecorder recorder, MongoClient recording) = await PrepareFailingAsync(injected);
        using (recording)
        {
            await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

            NotSupportedException save = await Assert.ThrowsAsync<NotSupportedException>(
                () => provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]));
            NotSupportedException clear = await Assert.ThrowsAsync<NotSupportedException>(
                () => provider.ClearMessagesAsync(new("session")));

            Assert.Same(injected, save);
            Assert.Same(injected, clear);
            await AssertNothingTransactionalReachedTheServerAsync(injector, recorder);
        }
    }

    // Stores one message (so a clear has something it must not delete), then fails the first command inside the
    // save's and the clear's transactions with the injected exception.
    private async Task<(FaultInjector Injector, CommandRecorder Recorder, MongoClient Recording)> PrepareFailingAsync(
        Exception injected)
    {
        await PrepareAsync();
        await using (MongoDBChatHistoryProvider setup = CreateProvider())
        {
            await setup.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "kept") { MessageId = "kept" }]);
        }

        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        FaultInjector injector = FaultInjector.Over(
                recording.GetDatabase(Db.Name).GetCollection<BsonDocument>(CollectionName))
            .FailBefore("FindOneAndUpdateAsync", 1, injected)
            .FailBefore("DeleteOneAsync", 1, injected);
        return (injector, recorder, recording);
    }

    private async Task AssertNothingTransactionalReachedTheServerAsync(FaultInjector injector, CommandRecorder recorder)
    {
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "FindAsync", "DeleteOneAsync"], injector.Calls);
        // Only the reads before each transaction were sent; nothing was written, committed or aborted.
        Assert.Equal(["find", "find"], recorder.Commands);
        Assert.Equal(["kept"], (await MessageDocumentsAsync()).Select(d => d["message_id"].AsString));
    }
}
