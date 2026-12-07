using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>Unit tests (no Docker) for edge cases of the transactional History save path.</summary>
public sealed class MongoDBChatHistoryTransactionEdgeCaseUnitTests
{
    // a duplicate-key error from the counter findAndModify must not enter message convergence: it is an
    // ordinary retryable persistence failure (fallback ids kept), per the spec's "distinguish by the failing operation".
    [Fact]
    public async Task DuplicateKeyFromTheCounterIsARetryableFailureNotConvergence()
    {
        var state = new HistoryCollectionState();
        bool fail = true;
        IMongoCollection<BsonDocument> collection = InterceptingCollectionProxy.Create(
            HistoryCollectionProxy.Create(state),
            before: (name, _) =>
            {
                if (name == "FindOneAndUpdateAsync" && fail)
                {
                    fail = false;
                    return Task.FromException(HistoryCollectionProxy.HistoryDuplicateKey());
                }

                return Task.CompletedTask;
            });
        var provider = new MongoDBChatHistoryProvider(collection, Options());
        var session = new MongoDBChatHistoryTransactionEdgeCaseTests.EdgeCaseSession();

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.InvokedAsync(Invoked(session), default).AsTask());

        Assert.Equal("MongoDB History persistence failed.", exception.Message);
        Assert.IsType<MongoCommandException>(exception.InnerException);
        Assert.Equal(1, session.StateBag.Count);   // retryable: fallback id kept for the retry
        Assert.Empty(state.InsertAttempts);

        await provider.InvokedAsync(Invoked(session), default);
        Assert.Equal(0, session.StateBag.Count);
        Assert.Single(state.Documents, d => d["_kind"] == "message");
    }

    // in a fully stored multi-message batch, an incompatible message that is not the first is still rejected.
    [Fact]
    public async Task IncompatibleLaterMessageInAFullyStoredBatchIsRejected()
    {
        var state = new HistoryCollectionState();
        var provider = new MongoDBChatHistoryProvider(HistoryCollectionProxy.Create(state), Options());
        ChatMessage[] batch =
        [
            new(ChatRole.User, "a") { MessageId = "a" },
            new(ChatRole.Assistant, "b") { MessageId = "b" },
        ];
        await provider.SaveMessagesAsync("session", batch);
        BsonDocument second = state.Documents.Single(d => d["_kind"] == "message" && d["message_id"] == "b");
        second["message"] = new BsonBinaryData(
            System.Text.Encoding.UTF8.GetBytes("""{"role":"assistant","contents":[]}"""),
            BsonBinarySubType.Binary);
        int attempts = state.TransactionAttempts;

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync("session", batch));

        Assert.Contains("incompatible stored data", exception.Message, StringComparison.Ordinal);
        Assert.Equal(attempts, state.TransactionAttempts);   // rejected by the pre-check, no transaction
    }

    private static ChatHistoryProvider.InvokedContext Invoked(AgentSession session) =>
        new(new MongoDBChatHistoryTransactionEdgeCaseTests.EdgeCaseAgent(), session, [new ChatMessage(ChatRole.User, "no id")], []);

    private static MongoDBChatHistoryProviderOptions Options() =>
        new()
        {
            ApplicationId = "app",
            AgentId = "agent",
            SessionId = "session",
        };
}
