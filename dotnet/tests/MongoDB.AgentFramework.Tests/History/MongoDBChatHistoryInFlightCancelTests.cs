using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// Cancellation that lands while a transaction command is on the wire (not between commands, as every other cancel
/// test does). The driver may surface that as something other than OperationCanceledException; the transaction must
/// still not be left open on the server, and the caller must still see a cancellation.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
[FreshDatabase("A save cancelled while its insert is on the wire may leave a transaction open, which would block the next test's reset.")]
public sealed class MongoDBChatHistoryInFlightCancelTests : IAsyncLifetime
{
    private RealDatabase _db = null!;

    public async ValueTask InitializeAsync() =>
        _db = await HistoryRealServerTestBase.OpenSharedAsync(GetType());

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(5)]
    [InlineData(20)]
    [InlineData(60)]
    public async Task ASaveCancelledDuringItsInsertIsACancellationAndDoesNotBlockAnotherApplicationInstance(int delayMs)
    {
        string database = _db.Name;
        using MongoClient interruptedApplication = PrivateClient("interrupted");
        IMongoCollection<BsonDocument> real =
            interruptedApplication.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        await using var seed = new MongoDBChatHistoryProvider(real, Options());
        await seed.EnsureIndexesAsync();
        await seed.SaveMessagesAsync("s", [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        using var cancellation = new CancellationTokenSource();
        // Start the cancel timer as the insert is about to be sent, so it fires while the insert is on the wire.
        var injector = FaultInjector.Over(real).OnCall(
            "InsertManyAsync",
            1,
            () =>
            {
                cancellation.CancelAfter(delayMs);
                return Task.CompletedTask;
            });
        await using var interrupted = new MongoDBChatHistoryProvider(injector.Collection, Options());
        ChatMessage[] large = Enumerable.Range(0, 40)
            .Select(i => new ChatMessage(ChatRole.User, new string('x', 1024 * 1024)) { MessageId = $"big{i}" })
            .ToArray();

        Exception? thrown = await Record.ExceptionAsync(
            () => interrupted.SaveMessagesAsync("s", large, cancellation.Token));

        TestContext.Current.TestOutputHelper?.WriteLine($"outcome: {thrown?.GetType().FullName ?? "committed"}");
        // Either the save won the race (committed) or the caller sees a cancellation.
        Assert.True(thrown is null or OperationCanceledException, thrown?.ToString());
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"], injector.Calls);

        using MongoClient otherApplication = PrivateClient("other");
        await using var next = new MongoDBChatHistoryProvider(
            otherApplication.GetDatabase(database).GetCollection<BsonDocument>("chat_history"),
            Options() with { PersistenceTimeout = TimeSpan.FromSeconds(5) });
        await next.SaveMessagesAsync("s", [new ChatMessage(ChatRole.User, "y") { MessageId = "y" }]);
    }

    private static MongoClient PrivateClient(string name)
    {
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(MongoTestEnvironment.Uri);
        settings.ApplicationName = $"{name}-{Guid.NewGuid():N}";
        return new MongoClient(settings);
    }

    private static MongoDBChatHistoryProviderOptions Options() =>
        new() { ApplicationId = "inflight", AgentId = "inflight", SessionId = "s", MaxMessages = 100 };
}
