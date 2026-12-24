using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// A cancelled or timed-out save/clear must not leave its server transaction open, blocking the session for other
/// application instances until the server's 60 s transaction lifetime. The next write comes from a client with a
/// distinct appName: MongoClients built from the same settings share one driver cluster and server-session pool, so
/// a same-URI "other" client reuses the stranded server session, whose next transaction number aborts the stranded
/// transaction and hides the problem (so an interrupted provider must also have a private cluster).
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
[FreshDatabase("Each test deliberately strands a server transaction by interrupting a save or clear; a stranded one would block the next test's reset for 60 to 90 s.")]
public sealed class MongoDBChatHistoryCancelStrandingTests : IAsyncLifetime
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
    [InlineData("save-cancelled")]   // caller cancels after the counter findAndModify, before the insert
    [InlineData("save-deadline")]    // PersistenceTimeout fires after the counter findAndModify, before the insert
    [InlineData("clear-cancelled")]  // caller cancels after the counter delete (the clear's first command), before the message delete
    [InlineData("save-cancelled-strict-api")]  // as save-cancelled, on a Stable API strict client, which rejects killSessions
    public async Task AnInterruptedTransactionDoesNotBlockAnotherApplicationInstance(string interruption)
    {
        string database = _db.Name;
        // The interrupted instance gets a private cluster too, so no other test in this process can pick its stranded
        // server session from a shared pool (a new transaction number on that session aborts the stranded transaction).
        using MongoClient interruptedApplication =
            RecordingClients.Unshared(strictApi: interruption.EndsWith("strict-api", StringComparison.Ordinal));
        IMongoCollection<BsonDocument> real =
            interruptedApplication.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        await using var seed = new MongoDBChatHistoryProvider(real, Options());
        await seed.EnsureIndexesAsync();
        await seed.SaveMessagesAsync(new("s"), [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        using var cancellation = new CancellationTokenSource();
        Func<Task> cancel = () =>
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        };
        var injector = FaultInjector.Over(real);
        switch (interruption)
        {
            case "save-deadline":
                // Held until the 2 s PersistenceTimeout cancels the insert's token.
                injector.Hang("InsertManyAsync", 1);
                break;
            case "clear-cancelled":
                injector.OnCallCompleted("DeleteOneAsync", 1, cancel);
                break;
            default:
                injector.OnCall("InsertManyAsync", 1, cancel);
                break;
        }

        await using var interrupted = new MongoDBChatHistoryProvider(
            injector.Collection, Options() with { PersistenceTimeout = TimeSpan.FromSeconds(2) });

        switch (interruption)
        {
            case "save-cancelled":
            case "save-cancelled-strict-api":
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => interrupted.SaveMessagesAsync(
                    new("s"), [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }], cancellation.Token));
                break;
            case "save-deadline":
                await Assert.ThrowsAsync<MongoDBTimeoutException>(() => interrupted.SaveMessagesAsync(
                    new("s"), [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]));
                break;
            default:
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => interrupted.ClearMessagesAsync(new("s"), cancellation.Token));
                break;
        }

        Assert.Equal(
            interruption == "clear-cancelled"
                ? ["FindAsync", "DeleteOneAsync", "DeleteManyAsync"]
                : ["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"],
            injector.Calls);

        using MongoClient otherApplication = RecordingClients.Unshared();
        Assert.NotSame(interruptedApplication.Cluster, otherApplication.Cluster);
        // Connect first so the deadline below measures only the wait for a stranded transaction (60 to 90 s when
        // stranded), not client start-up under load.
        await otherApplication.GetDatabase(database).RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1));
        await using var next = new MongoDBChatHistoryProvider(
            otherApplication.GetDatabase(database).GetCollection<BsonDocument>("chat_history"),
            Options() with { PersistenceTimeout = TimeSpan.FromSeconds(20) });

        await next.SaveMessagesAsync(new("s"), [new ChatMessage(ChatRole.User, "y") { MessageId = "y" }]);
        Assert.Equal(2, await next.ClearMessagesAsync(new("s")));
    }

    private static MongoDBChatHistoryProviderOptions Options() =>
        new() { ApplicationId = "stranding", AgentId = "stranding" };
}
