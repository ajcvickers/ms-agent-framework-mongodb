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
        Assert.Equal(
            MongoDBChatHistoryProvider.StableMessageId(
                "seed",
                LosslessMessageFixtures.ExpectedBytes(new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" })),
            stored["stable_message_id"].AsString);
    }

    private FaultInjector TimeoutOnFirstFind() =>
        FaultInjector.Over(Collection).FailBefore("FindAsync", 1, new TimeoutException("server selection"));
}

/// <summary>
/// The index calls go through the collection's index manager, which <see cref="FaultInjector"/> doesn't wrap, so these
/// use a real client with no server behind it (<see cref="LazyCollection"/>): the driver's own server selection fails
/// or is cancelled. No Docker, so they run in the fast loop.
/// </summary>
public sealed class MongoDBChatHistoryIndexCallFailureTests
{
    [Fact]
    public async Task ADriverTimeoutWhileProvisioningOrValidatingIndexesIsAPersistenceOrRetrievalFailure()
    {
        await using var provider = new MongoDBChatHistoryProvider(LazyCollection.Create(), Options());

        MongoDBPersistenceException ensure =
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.EnsureIndexesAsync());
        Assert.IsType<TimeoutException>(ensure.InnerException);

        MongoDBRetrievalException validate =
            await Assert.ThrowsAsync<MongoDBRetrievalException>(() => provider.ValidateIndexesAsync());
        Assert.IsType<TimeoutException>(validate.InnerException);
    }

    // The caller's token reaches the index call itself: the method has passed its own up-front check and returned while
    // the driver selects a server (up to 500 ms), so cancelling now can only stop the driver. A call made without the
    // token would wait out the selection and fail as a provisioning or validation failure instead.
    [Fact]
    public async Task ACallerCancellationWhileTheDriverSelectsAServerSurfacesAsACancellation()
    {
        await using var provider = new MongoDBChatHistoryProvider(LazyCollection.Create(), Options());

        using (var cancellation = new CancellationTokenSource())
        {
            Task ensure = provider.EnsureIndexesAsync(cancellation.Token);
            Assert.False(ensure.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ensure);
        }

        using (var cancellation = new CancellationTokenSource())
        {
            Task validate = provider.ValidateIndexesAsync(cancellation.Token);
            Assert.False(validate.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => validate);
        }
    }

    private static MongoDBChatHistoryProviderOptions Options() =>
        new() { ApplicationId = "app", AgentId = "agent", SessionId = "session" };
}
