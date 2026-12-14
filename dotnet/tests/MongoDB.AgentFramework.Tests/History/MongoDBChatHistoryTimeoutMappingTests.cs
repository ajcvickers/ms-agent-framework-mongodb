using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// The driver throws a plain <see cref="TimeoutException"/> when it cannot select a server in time; it surfaces as
/// the same documented exception types as any other driver failure.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryTimeoutMappingTests : HistoryRealServerTestBase
{
    [Fact]
    public async Task ADriverTimeoutIsReportedAsAPersistenceOrRetrievalFailure()
    {
        await PrepareAsync();
        await using (MongoDBChatHistoryProvider seeder = CreateProvider())
        {
            await seeder.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        }

        // Each operation's first call is a read: the retrieval itself, the save's pre-check, the clear's batch read.
        FaultInjector retrieval = TimeoutOnFirstFind();
        await using (MongoDBChatHistoryProvider provider = CreateProvider(retrieval.Collection))
        {
            MongoDBRetrievalException exception = await Assert.ThrowsAsync<MongoDBRetrievalException>(
                () => provider.GetMessagesAsync("session"));
            Assert.IsType<TimeoutException>(exception.InnerException);
        }

        Assert.Equal(["FindAsync"], retrieval.Calls);

        FaultInjector save = TimeoutOnFirstFind();
        await using (MongoDBChatHistoryProvider provider = CreateProvider(save.Collection))
        {
            MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
                () => provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]));
            Assert.IsType<TimeoutException>(exception.InnerException);
        }

        Assert.Equal(["FindAsync"], save.Calls);

        FaultInjector clear = TimeoutOnFirstFind();
        await using (MongoDBChatHistoryProvider provider = CreateProvider(clear.Collection))
        {
            MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
                () => provider.ClearMessagesAsync("session"));
            Assert.IsType<TimeoutException>(exception.InnerException);
        }

        Assert.Equal(["FindAsync"], clear.Calls);

        // Nothing was written or deleted: only the seeded message is stored.
        BsonDocument stored = Assert.Single(await MessageDocumentsAsync());
        Assert.Equal("seed", stored["stable_message_id"].AsString);
    }

    private FaultInjector TimeoutOnFirstFind() =>
        FaultInjector.Over(Collection).FailBefore("FindAsync", 1, new TimeoutException("server selection"));
}
