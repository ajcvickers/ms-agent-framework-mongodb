using Microsoft.Extensions.AI;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// The driver throws a plain <see cref="TimeoutException"/> when it cannot select a server in time; it surfaces as
/// the same documented exception types as any other driver failure.
/// </summary>
public sealed class MongoDBChatHistoryTimeoutMappingTests
{
    [Fact]
    public async Task ADriverTimeoutIsReportedAsAPersistenceOrRetrievalFailure()
    {
        var state = new HistoryCollectionState { Failure = new TimeoutException("server selection") };
        var provider = new MongoDBChatHistoryProvider(
            HistoryCollectionProxy.Create(state),
            new MongoDBChatHistoryProviderOptions { ApplicationId = "app", AgentId = "agent", SessionId = "session" });

        MongoDBRetrievalException retrieval = await Assert.ThrowsAsync<MongoDBRetrievalException>(
            () => provider.GetMessagesAsync("session"));
        Assert.IsType<TimeoutException>(retrieval.InnerException);

        MongoDBPersistenceException save = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]));
        Assert.IsType<TimeoutException>(save.InnerException);

        MongoDBPersistenceException clear = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.ClearMessagesAsync("session"));
        Assert.IsType<TimeoutException>(clear.InnerException);
    }
}
