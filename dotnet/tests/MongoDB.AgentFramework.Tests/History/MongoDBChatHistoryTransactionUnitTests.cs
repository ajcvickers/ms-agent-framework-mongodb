using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Runtime.CompilerServices;
using System.Text.Json;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.History;

public sealed class MongoDBChatHistoryTransactionUnitTests
{
    [Theory]
    [InlineData("client")]
    [InlineData("server")]
    public async Task SaveAndClearOnADeploymentWithoutTransactionsAreCapabilityErrors(string shape)
    {
        var state = new HistoryCollectionState
        {
            TransactionsUnsupportedException = shape == "client"
                ? new NotSupportedException("Standalone servers do not support transactions.")
                : ServerCodeTwenty(),
        };
        MongoDBChatHistoryProvider provider = CreateProvider(state);

        await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]));
        await Assert.ThrowsAsync<MongoDBCapabilityException>(() => provider.ClearMessagesAsync("session"));

        Assert.DoesNotContain(state.Documents, d => d["_kind"] == "message");
    }

    [Fact]
    public async Task BulkDuplicateKeyFromAnIdenticalConcurrentWriterConverges()
    {
        var state = new HistoryCollectionState();
        bool race = true;
        state.InsertHandler = (document, _) =>
        {
            if (race)
            {
                race = false;
                state.Documents.Add(document);
                return Task.FromException(TransactionTestInfrastructure.BulkDuplicateKey());
            }

            return Task.CompletedTask;
        };
        MongoDBChatHistoryProvider provider = CreateProvider(state);

        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]);

        Assert.Single(state.Documents, d => d["_kind"] == "message");
    }

    [Fact]
    public async Task DuplicateKeyWhenNoneOfTheBatchExistsIsAConflictNotConvergence()
    {
        var state = new HistoryCollectionState
        {
            InsertException = TransactionTestInfrastructure.BulkDuplicateKey(),
        };
        MongoDBChatHistoryProvider provider = CreateProvider(state);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]));

        Assert.Contains("not caused by a concurrent save", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExistingBatchIsReturnedByThePreCheckWithoutOpeningATransaction()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        ChatMessage[] batch = [new(ChatRole.User, "x") { MessageId = "x" }];
        await provider.SaveMessagesAsync("session", batch);
        int attempts = state.TransactionAttempts;

        await provider.SaveMessagesAsync("session", batch);

        Assert.Equal(attempts, state.TransactionAttempts);
    }

    [Fact]
    public async Task StaleReservationDocumentsAreIgnoredByReadsAndRemovedByClear()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]);
        BsonDocument stale = state.Documents.Single(d => d["_kind"] == "message").DeepClone().AsBsonDocument;
        stale["_id"] = "stale";
        stale["_kind"] = "reservation";
        state.Documents.Add(stale);

        Assert.Single(await provider.GetMessagesAsync("session"));
        await provider.ClearMessagesAsync("session");

        Assert.Empty(state.Documents);
    }

    [Fact]
    public async Task RetryStateWithoutATokenStillLoads()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        var session = new TestSession();
        session.StateBag.SetValue(
            provider.StateKeys.Single(),
            new
            {
                Version = 2,
                Batches = new Dictionary<string, object>
                {
                    ["old-fingerprint"] = new
                    {
                        Failed = new[] { new { Ids = new Dictionary<string, string> { ["0"] = "old-id" } } },
                        InFlight = new Dictionary<string, object>(),
                    },
                },
            });
        session = new TestSession(AgentSessionStateBag.Deserialize(session.StateBag.Serialize()));

        await provider.InvokedAsync(Invoked(session), default);

        Assert.Single(state.Documents, d => d["_kind"] == "message");
    }

    [Fact]
    public async Task RetryStateWrittenByThePreviousBuildWithATokenStillLoads()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        var session = new TestSession();
        session.StateBag.SetValue(
            provider.StateKeys.Single(),
            new
            {
                Version = 2,
                Batches = new Dictionary<string, object>
                {
                    ["old-fingerprint"] = new
                    {
                        Failed = new[] { new { Token = "old-token", Ids = new Dictionary<string, string> { ["0"] = "old-id" } } },
                        InFlight = new Dictionary<string, object>(),
                    },
                },
            });
        session = new TestSession(AgentSessionStateBag.Deserialize(session.StateBag.Serialize()));

        await provider.InvokedAsync(Invoked(session), default);

        Assert.Single(state.Documents, d => d["_kind"] == "message");
    }

    [Fact]
    public async Task APersistedRetryStateCarriesATokenSoOlderBuildsCanReadIt()
    {
        var state = new HistoryCollectionState { InsertException = Offline() };
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        var session = new TestSession();
        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.InvokedAsync(Invoked(session), default).AsTask());

        // The previous build rejects retry state without a token on every later save in the session.
        Assert.Matches(
            new System.Text.RegularExpressions.Regex(
                "\"token\"\\s*:\\s*\"[0-9a-f-]{36}\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase),
            session.StateBag.Serialize().GetRawText());
    }

    [Fact]
    public async Task DuplicateMessageIdsInOneBatchAreRejectedBeforeAnyWrite()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(
                "session",
                [new ChatMessage(ChatRole.User, "a") { MessageId = "dup" }, new ChatMessage(ChatRole.User, "b") { MessageId = "dup" }]));

        Assert.Contains("duplicate message ID", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(state.Documents);
        Assert.Equal(0, state.TransactionAttempts);
    }

    [Fact]
    public async Task ThePreCheckReadsLargeBatchesInBoundedChunks()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        ChatMessage[] batch = Enumerable.Range(0, 10_001)
            .Select(i => new ChatMessage(ChatRole.User, "m") { MessageId = "id-" + i }).ToArray();

        await provider.SaveMessagesAsync("session", batch);

        // 5,000 ids per read keeps the command far below the server's message size limit however large the batch.
        Assert.Equal(3, state.FindCount);
        Assert.Equal(10_001, state.Documents.Count(d => d["_kind"] == "message"));
    }

    [Fact]
    public async Task ARepairThatDoesNotCureTheDuplicateKeyStillEndsInAConflict()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        int attemptsBefore = state.TransactionAttempts;
        state.InsertException = TransactionTestInfrastructure.BulkDuplicateKey("history_scoped_sequence");

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "b") { MessageId = "b" }]));

        Assert.Contains("not caused by a concurrent save", exception.Message, StringComparison.Ordinal);
        Assert.Contains("raising the counter did not help", exception.Message, StringComparison.Ordinal);
        Assert.Single(state.Documents, d => d["_kind"] == "message");
        // The save, the repair and exactly one retry: two transactions, not an unbounded loop.
        Assert.Equal(attemptsBefore + 2, state.TransactionAttempts);
    }

    [Fact]
    public async Task ADuplicateOnAnotherIndexIsAConflictWithoutARepairOrRetry()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        int attemptsBefore = state.TransactionAttempts;
        state.InsertException = TransactionTestInfrastructure.BulkDuplicateKey("user_unique_index");

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "b") { MessageId = "b" }]));

        Assert.Contains("other than the sequence index", exception.Message, StringComparison.Ordinal);
        Assert.Equal(attemptsBefore + 1, state.TransactionAttempts);
    }

    private static ChatHistoryProvider.InvokedContext Invoked(AgentSession session) =>
        new(new StubAgent(), session, [new ChatMessage(ChatRole.User, "retry")], []);

    private static MongoDBChatHistoryProvider CreateProvider(HistoryCollectionState state) =>
        new(HistoryCollectionProxy.Create(state), new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "app",
            AgentId = "agent",
            SessionId = "session",
        });

    private static MongoCommandException ServerCodeTwenty() =>
        new(
            new MongoDB.Driver.Core.Connections.ConnectionId(
                new MongoDB.Driver.Core.Servers.ServerId(
                    new MongoDB.Driver.Core.Clusters.ClusterId(),
                    new System.Net.DnsEndPoint("localhost", 27017))),
            "insert",
            new BsonDocument(),
            new BsonDocument { { "ok", 0 }, { "code", 20 }, { "errmsg", "Transaction numbers are only allowed on a replica set member or mongos" } });

    private static MongoConnectionException Offline() =>
        new(
            new MongoDB.Driver.Core.Connections.ConnectionId(
                new MongoDB.Driver.Core.Servers.ServerId(
                    new MongoDB.Driver.Core.Clusters.ClusterId(),
                    new System.Net.DnsEndPoint("localhost", 27017))),
            "offline");

    private sealed class TestSession : AgentSession
    {
        public TestSession()
        {
        }

        public TestSession(AgentSessionStateBag stateBag)
            : base(stateBag)
        {
        }
    }

    private sealed class StubAgent : AIAgent
    {
        protected override ValueTask<AgentSession> CreateSessionCoreAsync(
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
            AgentSession session,
            JsonSerializerOptions? jsonSerializerOptions,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
            JsonElement serializedSession,
            JsonSerializerOptions? jsonSerializerOptions,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session,
            AgentRunOptions? options,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session,
            AgentRunOptions? options,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
