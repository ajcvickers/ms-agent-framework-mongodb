using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// Only the two shapes an unsupported deployment produces are capability errors; any other code-20 reply or
/// <see cref="NotSupportedException"/> is not, so a real failure is never reported as "no transactions here". The
/// Checkpoint Store's counterparts run inside a real transaction in <c>MongoDBCheckpointStoreBehaviorTests</c>.
/// </summary>
public sealed class TransactionUnsupportedGuardTests
{
    [Fact]
    public async Task HistoryOtherCodeTwentyRepliesAreNotCapabilityErrors()
    {
        var state = new HistoryCollectionState { TransactionsUnsupportedException = ServerErrors.CommandFailed(20, "IllegalOperation: something else") };
        var provider = new MongoDBChatHistoryProvider(
            HistoryCollectionProxy.Create(state),
            new MongoDBChatHistoryProviderOptions { ApplicationId = "app", AgentId = "agent", SessionId = "session" });

        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]));
        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.ClearMessagesAsync("session"));
    }

    [Fact]
    public async Task HistoryAnUnrelatedNotSupportedExceptionIsNotACapabilityError()
    {
        var state = new HistoryCollectionState { TransactionsUnsupportedException = new NotSupportedException("something else") };
        var provider = new MongoDBChatHistoryProvider(
            HistoryCollectionProxy.Create(state),
            new MongoDBChatHistoryProviderOptions { ApplicationId = "app", AgentId = "agent", SessionId = "session" });

        await Assert.ThrowsAsync<NotSupportedException>(
            () => provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]));
        await Assert.ThrowsAsync<NotSupportedException>(() => provider.ClearMessagesAsync("session"));
    }
}
