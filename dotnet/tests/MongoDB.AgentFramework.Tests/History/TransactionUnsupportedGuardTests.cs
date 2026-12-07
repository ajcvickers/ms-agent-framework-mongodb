using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Persistence;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// Only the two shapes an unsupported deployment produces are capability errors; any other code-20 reply or
/// <see cref="NotSupportedException"/> is not, so a real failure is never reported as "no transactions here".
/// </summary>
public sealed class TransactionUnsupportedGuardTests
{
    private static MongoCommandException CodeTwenty(string message) =>
        new(
            new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            "insert",
            new BsonDocument(),
            new BsonDocument { { "ok", 0 }, { "code", 20 }, { "errmsg", message } });

    [Fact]
    public async Task HistoryOtherCodeTwentyRepliesAreNotCapabilityErrors()
    {
        var state = new HistoryCollectionState { TransactionsUnsupportedException = CodeTwenty("IllegalOperation: something else") };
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

    [Fact]
    public async Task CheckpointOtherCodeTwentyRepliesAreNotCapabilityErrors()
    {
        var state = new CheckpointCollectionState { TransactionsUnsupportedException = CodeTwenty("IllegalOperation: something else") };
        MongoDBCheckpointStore store = CreateStore(state);

        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => store.SaveCheckpointAsync("s", "c", JsonSerializer.SerializeToElement("v")));
    }

    [Fact]
    public async Task CheckpointAnUnrelatedNotSupportedExceptionIsNotACapabilityError()
    {
        var state = new CheckpointCollectionState { TransactionsUnsupportedException = new NotSupportedException("something else") };
        MongoDBCheckpointStore store = CreateStore(state);

        await Assert.ThrowsAsync<NotSupportedException>(
            () => store.SaveCheckpointAsync("s", "c", JsonSerializer.SerializeToElement("v")));
    }

    private static MongoDBCheckpointStore CreateStore(CheckpointCollectionState state) =>
        new(
            CheckpointCollectionProxy.Create(state),
            new MongoDBCheckpointStoreOptions
            {
                WorkflowId = "workflow",
                ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
            });
}
