using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Reflection;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>Branches of the transactional clear and the sequence-counter repair that other tests do not reach.</summary>
public sealed class MongoDBChatHistoryClearAndRepairBranchTests
{
    // Unit: a clear whose delete the server did not acknowledge is a failure, not "0 messages cleared".
    [Fact(Timeout = 30_000)]
    public async Task AClearWhoseDeleteIsNotAcknowledgedFailsInsteadOfReportingSuccess()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]);
        state.UnacknowledgedDeletes = true;

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.ClearMessagesAsync("session"));

        Assert.Contains("not acknowledged", exception.Message, StringComparison.Ordinal);
    }

    // Unit: the sequence-index duplicate is recognized whatever exception type carries it, so the counter repair runs.
    // A regression that retries the repair without a bound would recurse forever, so this fails by timeout instead of hanging.
    [Theory(Timeout = 30_000)]
    [InlineData("command")]
    [InlineData("write")]
    public async Task ASequenceIndexDuplicateReportedAsACommandOrWriteExceptionStillTriggersTheRepairAndOneRetry(string shape)
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        int attemptsBefore = state.TransactionAttempts;
        state.InsertException = shape == "command" ? CommandDuplicate() : WriteDuplicate();

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "b") { MessageId = "b" }]));

        Assert.True(exception.Message.Contains("raising the counter did not help", StringComparison.Ordinal), exception.Message);
        Assert.Equal(attemptsBefore + 2, state.TransactionAttempts);
    }

    private static MongoDBChatHistoryProvider CreateProvider(HistoryCollectionState state) =>
        new(HistoryCollectionProxy.Create(state), new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "app",
            AgentId = "agent",
            SessionId = "session",
        });

    private static MongoDB.Driver.Core.Connections.ConnectionId ConnectionId() =>
        new(new MongoDB.Driver.Core.Servers.ServerId(
            new MongoDB.Driver.Core.Clusters.ClusterId(),
            new System.Net.DnsEndPoint("localhost", 27017)));

    private static MongoCommandException CommandDuplicate() =>
        new(
            ConnectionId(),
            "E11000 duplicate key error collection: t.chat_history index: history_scoped_sequence dup key: { }",
            new BsonDocument(),
            new BsonDocument
            {
                { "ok", 0 },
                { "code", 11000 },
                { "errmsg", "E11000 duplicate key error collection: t.chat_history index: history_scoped_sequence dup key: { }" },
            });

    private static MongoWriteException WriteDuplicate()
    {
        // WriteError has no public constructor.
        ConstructorInfo constructor = typeof(WriteError).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            [typeof(ServerErrorCategory), typeof(int), typeof(string), typeof(BsonDocument)],
            modifiers: null)
            ?? throw new InvalidOperationException("MongoDB.Driver changed WriteError's internal constructor.");
        var error = (WriteError)constructor.Invoke(
            [ServerErrorCategory.DuplicateKey, 11000, "E11000 duplicate key error index: history_scoped_sequence dup key: { }", new BsonDocument()]);
        return new MongoWriteException(ConnectionId(), error, writeConcernError: null!, innerException: null!);
    }
}

/// <summary>Integration half of the branch tests: cancellation aborts the transaction, on Atlas Local.</summary>
public sealed class MongoDBChatHistoryCancelAbortTests : IAsyncLifetime
{
    private readonly List<string> _databases = [];
    private MongoClient _admin = null!;

    public async ValueTask InitializeAsync()
    {
        await AtlasLocalFixture.EnsureStartedAsync();
        _admin = new MongoClient(MongoTestEnvironment.Uri);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (string database in _databases)
        {
            await _admin.DropDatabaseAsync(database);
        }

        _admin?.Dispose();
    }

    // Integration: a cancelled transaction is aborted on the server by the provider itself (abortTransaction is sent
    // with its own deadline) and never committed, before and after the write the cancel interrupts. The kill-session
    // backstop alone would also unblock the next save, so the existing stranding tests cannot tell these apart.
    [Theory]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    [InlineData("save", "before-insert")]
    [InlineData("save", "after-insert")]
    [InlineData("clear", "before-delete")]
    [InlineData("clear", "after-delete")]
    public async Task ACancelledTransactionIsAbortedNotCommitted(string operation, string when)
    {
        string database = "gap_" + Guid.NewGuid().ToString("N")[..12];
        _databases.Add(database);
        var recorder = new CommandRecorder { DatabaseName = database };
        using MongoClient client = TransactionTestInfrastructure.CreateRecordingClient(MongoTestEnvironment.Uri, recorder);
        IMongoCollection<BsonDocument> real = client.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        await using var seed = new MongoDBChatHistoryProvider(real, Options());
        await seed.EnsureIndexesAsync();
        await seed.SaveMessagesAsync("s", [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        recorder.Clear();
        using var cancellation = new CancellationTokenSource();
        string target = (operation, when) switch
        {
            ("save", _) => "InsertManyAsync",
            _ => "DeleteManyAsync",
        };
        bool cancelBefore = when.StartsWith("before", StringComparison.Ordinal);
        // "after-delete" for a clear fires after the LAST delete (the legacy-reservation one), so only the explicit
        // check before the commit can notice the cancellation.
        int deleteManyCalls = 0;
        IMongoCollection<BsonDocument> intercepting = InterceptingCollectionProxy.Create(
            real,
            after: (name, _) =>
            {
                if (!cancelBefore && name == target && (operation == "save" || ++deleteManyCalls == 2))
                {
                    cancellation.Cancel();
                }

                return Task.CompletedTask;
            },
            before: (name, _) =>
            {
                if (cancelBefore && name == target)
                {
                    cancellation.Cancel();
                }

                return Task.CompletedTask;
            });
        await using var provider = new MongoDBChatHistoryProvider(intercepting, Options());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => operation == "save"
                ? provider.SaveMessagesAsync("s", [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }], cancellation.Token)
                : provider.ClearMessagesAsync("s", cancellation.Token));

        // The abort is awaited before the cancellation propagates, so no polling is needed.
        Assert.Contains("abortTransaction", recorder.Commands);
        Assert.DoesNotContain("commitTransaction", recorder.Commands);
    }

    private static MongoDBChatHistoryProviderOptions Options() =>
        new() { ApplicationId = "gap", AgentId = "agent", SessionId = "s" };
}
