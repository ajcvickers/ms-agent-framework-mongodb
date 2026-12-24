using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.History;

[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryTransactionUnitTests : HistoryRealServerTestBase
{
    // "client": a real standalone mongod. The pre-check has already connected, so the driver knows the server is
    // standalone and refuses the transaction itself with a NotSupportedException. "server": the server's own
    // "no transactions" reply (code 20), which a deployment the driver hasn't classified yet sends; no modern
    // container can be made to send it on demand, so it is injected at the first command inside each transaction.
    [Theory]
    [InlineData("client")]
    [InlineData("server")]
    public async Task SaveAndClearOnADeploymentWithoutTransactionsAreCapabilityErrors(string shape)
    {
        if (shape == "client")
        {
            await SaveAndClearOnAStandaloneServerAsync();
        }
        else
        {
            await SaveAndClearGivenTheServersNoTransactionsReplyAsync();
        }
    }

    [Fact]
    public async Task BulkDuplicateKeyFromAnIdenticalConcurrentWriterConverges()
    {
        await PrepareAsync();
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        ChatMessage[] batch = [new(ChatRole.User, "x") { MessageId = "x" }];
        await using MongoDBChatHistoryProvider competitor = CreateProvider();
        // Another writer saves the identical batch after this save's pre-check and before its transaction's first
        // command, so the transaction's snapshot sees it and the insert hits a real duplicate key on _id. (Started from
        // the insert instead, the competing save would wait on the counter this transaction already holds.)
        var injector = FaultInjector.Over(RecordingCollection(recording))
            .OnCall("FindOneAndUpdateAsync", 1, () => competitor.SaveMessagesAsync(new("session"), batch));
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        await provider.SaveMessagesAsync(new("session"), batch);

        // The duplicate, then the read that finds the batch stored and compatible.
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync", "FindAsync"], injector.Calls);
        // This save converged on the competitor's commit: its own transaction aborted and committed nothing.
        Assert.Equal(1, Count(recorder, "abortTransaction"));
        Assert.Equal(0, Count(recorder, "commitTransaction"));
        BsonDocument stored = Assert.Single(await MessageDocumentsAsync());
        Assert.Equal(1L, stored["sequence"].AsInt64);
        // The aborted transaction burned no sequence value.
        Assert.Equal(1L, (await CounterAsync())["sequence"].ToInt64());
    }

    [Fact]
    public async Task DuplicateKeyWhenNoneOfTheBatchExistsIsAConflictNotConvergence()
    {
        await PrepareAsync();
        ChatMessage[] batch = [new(ChatRole.User, "x") { MessageId = "x" }];
        await using (MongoDBChatHistoryProvider setup = CreateProvider())
        {
            await setup.SaveMessagesAsync(new("session"), batch);
        }

        // A document that is not a message holds the batch's _id, so the insert hits a real duplicate key on _id while
        // none of the batch is stored as a message (the pre-check and the read after the duplicate both find nothing).
        await Collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_kind", "message"),
            Builders<BsonDocument>.Update.Set("_kind", "foreign"));
        var injector = FaultInjector.Over(Collection);
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(new("session"), batch));

        Assert.Contains("not caused by a concurrent save", exception.Message, StringComparison.Ordinal);
        Assert.Contains("other than the sequence index", exception.Message, StringComparison.Ordinal);
        BulkWriteError error = Assert.Single(
            Assert.IsType<MongoBulkWriteException<BsonDocument>>(exception.InnerException).WriteErrors);
        Assert.Equal(ServerErrorCategory.DuplicateKey, error.Category);
        Assert.Contains("index: _id_", error.Message, StringComparison.Ordinal);
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync", "FindAsync"], injector.Calls);
        Assert.Empty(await MessageDocumentsAsync());
        // The aborted transaction burned no sequence value.
        Assert.Equal(1L, (await CounterAsync())["sequence"].ToInt64());
    }

    [Fact]
    public async Task ExistingBatchIsReturnedByThePreCheckWithoutOpeningATransaction()
    {
        await PrepareAsync();
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        await using MongoDBChatHistoryProvider provider = CreateProvider(RecordingCollection(recording));
        ChatMessage[] batch = [new(ChatRole.User, "x") { MessageId = "x" }];
        await provider.SaveMessagesAsync(new("session"), batch);
        Assert.Equal(1, Count(recorder, "commitTransaction"));
        Assert.Equal(0, Count(recorder, "abortTransaction"));
        recorder.Clear();

        await provider.SaveMessagesAsync(new("session"), batch);

        // Only the pre-check's read: no transaction was started, committed or aborted.
        Assert.Equal(["find"], recorder.Commands);
        Assert.Single(await MessageDocumentsAsync());
    }

    // A reservation document left by a build before L-038 is ignored by reads and by clear: the clear sends no query
    // for it (the package is unreleased, and no History index covers it, so that delete scanned the collection).
    [Fact]
    public async Task StaleReservationDocumentsAreIgnoredByReadsAndByClear()
    {
        await PrepareAsync();
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        await using MongoDBChatHistoryProvider provider = CreateProvider(RecordingCollection(recording));
        await provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]);
        BsonDocument stale = Assert.Single(await MessageDocumentsAsync()).DeepClone().AsBsonDocument;
        stale["_id"] = "stale";
        stale["_kind"] = "reservation";
        await Collection.InsertOneAsync(stale);

        Assert.Single(await provider.GetMessagesAsync(new("session")));
        recorder.Clear();
        // The reservation is not counted as a cleared message, and it is not removed.
        Assert.Equal(1, await provider.ClearMessagesAsync(new("session")));

        Assert.Equal("stale", Assert.Single(await AllDocumentsAsync())["_id"].AsString);
        Assert.False(SentReservationQuery(recorder));
    }

    [Fact]
    public async Task RetryStateWithoutATokenStillLoads()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new TestSession();
        session.StateBag.SetValue(
            provider.StateKeys.Single(),
            new
            {
                Version = 3,
                Lineage = "old-lineage",
                Next = 1,
                Batches = new Dictionary<string, object>
                {
                    ["old-fingerprint"] = new
                    {
                        Failed = new[] { new { Lineage = "old-lineage", Base = 0 } },
                        InFlight = new Dictionary<string, object>(),
                    },
                },
            });
        session = new TestSession(AgentSessionStateBag.Deserialize(session.StateBag.Serialize()));

        await provider.InvokedAsync(Invoked(session), default);

        // The restored cursor is used: the batch takes the next unreserved position under the restored lineage.
        Assert.Equal(
            MongoDBChatHistoryProvider.PositionMessageId("old-lineage", 1),
            Assert.Single(await MessageDocumentsAsync())["stable_message_id"].AsString);
    }

    [Fact]
    public async Task RetryStateWithAnUnknownPropertyStillLoads()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new TestSession();
        session.StateBag.SetValue(
            provider.StateKeys.Single(),
            new
            {
                Version = 3,
                Lineage = "old-lineage",
                Next = 1,
                Batches = new Dictionary<string, object>
                {
                    ["old-fingerprint"] = new
                    {
                        Failed = new[] { new { Token = "old-token", Lineage = "old-lineage", Base = 0 } },
                        InFlight = new Dictionary<string, object>(),
                    },
                },
            });
        session = new TestSession(AgentSessionStateBag.Deserialize(session.StateBag.Serialize()));

        await provider.InvokedAsync(Invoked(session), default);

        // The restored cursor is used: the batch takes the next unreserved position under the restored lineage.
        Assert.Equal(
            MongoDBChatHistoryProvider.PositionMessageId("old-lineage", 1),
            Assert.Single(await MessageDocumentsAsync())["stable_message_id"].AsString);
    }

    // An attempt reserved before the session started a new lineage (a stale state, C1) keeps its own lineage, so its
    // position may lie beyond the current lineage's cursor; the state loads and new batches use the current lineage.
    [Fact]
    public async Task RetryStateWithAnAttemptFromAnEarlierLineageStillLoads()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new TestSession();
        session.StateBag.SetValue(
            provider.StateKeys.Single(),
            new
            {
                Version = 3,
                Lineage = "new-lineage",
                Next = 1,
                Batches = new Dictionary<string, object>
                {
                    ["old-fingerprint"] = new
                    {
                        Failed = new[] { new { Lineage = "old-lineage", Base = 7 } },
                        InFlight = new Dictionary<string, object>(),
                    },
                },
            });
        session = new TestSession(AgentSessionStateBag.Deserialize(session.StateBag.Serialize()));

        await provider.InvokedAsync(Invoked(session), default);

        Assert.Equal(
            MongoDBChatHistoryProvider.PositionMessageId("new-lineage", 1),
            Assert.Single(await MessageDocumentsAsync())["stable_message_id"].AsString);
    }

    [Fact]
    public async Task APersistedRetryStateHasNoToken()
    {
        await PrepareAsync();
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        var injector = FaultInjector.Over(RecordingCollection(recording))
            .FailBefore("InsertManyAsync", 1, Offline());
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);
        var session = new TestSession();

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.InvokedAsync(Invoked(session), default).AsTask());

        Assert.IsType<MongoConnectionException>(exception.InnerException);
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"], injector.Calls);
        // The counter update was sent inside the transaction, so the failure aborts it on the server.
        Assert.Equal(1, Count(recorder, "abortTransaction"));
        Assert.Equal(0, Count(recorder, "commitTransaction"));
        Assert.Empty(await AllDocumentsAsync());
        // The state records the failed attempt, and carries no token (the reservation-based build is not supported).
        string state = session.StateBag.Serialize().GetRawText();
        Assert.Contains("\"base\":0", state, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", state, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Timeout = 60_000)]
    public async Task ThePreCheckReadsLargeBatchesInBoundedChunks()
    {
        await PrepareAsync();
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        var injector = FaultInjector.Over(RecordingCollection(recording));
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);
        ChatMessage[] batch = Enumerable.Range(0, 10_001)
            .Select(i => new ChatMessage(ChatRole.User, "m") { MessageId = "id-" + i }).ToArray();

        await provider.SaveMessagesAsync(new("session"), batch);

        // 5,000 ids per read keeps the command far below the server's message size limit however large the batch.
        Assert.Equal(3, injector.CallCount("FindAsync"));
        Assert.Equal(
            [5_000, 5_000, 1],
            recorder.Documents
                .Where(command => command.GetElement(0).Name == "find")
                .Select(find => find["filter"]["_id"]["$in"].AsBsonArray.Count));
        Assert.Equal(1, Count(recorder, "commitTransaction"));
        Assert.Equal(0, Count(recorder, "abortTransaction"));
        Assert.Equal(10_001, (await MessageDocumentsAsync()).Count);
    }

    [Fact(Timeout = 30_000)]
    public async Task ARepairThatDoesNotCureTheDuplicateKeyStillEndsInAConflict()
    {
        await PrepareAsync();
        await using (MongoDBChatHistoryProvider setup = CreateProvider())
        {
            await setup.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        }

        // The repair reads only sequences of BSON type int or long (`$type: [int, long]`), which this test relies on.
        // A foreign message stored at the next sequence as a double: the unique sequence index treats 2.0 and 2 as
        // equal, so the next save hits a real duplicate there, but the repair only reads integer sequences, so raising
        // the counter to the highest of them (1) cannot move it past the foreign document.
        BsonDocument foreign = Assert.Single(await MessageDocumentsAsync()).DeepClone().AsBsonDocument;
        foreign["_id"] = "foreign";
        foreign["stable_message_id"] = "foreign";
        foreign["message_id"] = "foreign";
        foreign["sequence"] = 2.0;
        await Collection.InsertOneAsync(foreign);
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        var injector = FaultInjector.Over(RecordingCollection(recording));
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "b") { MessageId = "b" }]));

        Assert.Contains("not caused by a concurrent save", exception.Message, StringComparison.Ordinal);
        Assert.Contains("raising the counter did not help", exception.Message, StringComparison.Ordinal);
        Assert.Contains(
            "index: history_scoped_sequence",
            Assert.Single(Assert.IsType<MongoBulkWriteException<BsonDocument>>(exception.InnerException).WriteErrors).Message,
            StringComparison.Ordinal);
        // The save, the repair (its read and its non-transactional counter upsert) and exactly one retry.
        Assert.Equal(
            [
                "FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync", "FindAsync",
                "FindAsync", "FindOneAndUpdateAsync",
                "FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync", "FindAsync",
            ],
            injector.Calls);
        // Two transactions, not an unbounded loop; both aborted, neither committed.
        Assert.Equal(2, Transactions(recorder));
        Assert.Equal(2, Count(recorder, "abortTransaction"));
        Assert.Equal(0, Count(recorder, "commitTransaction"));
        // MessageDocumentsAsync sorts by an integer sequence, which the foreign document doesn't have.
        Assert.Equal(
            ["a", "foreign"],
            (await AllDocumentsAsync())
                .Where(d => d["_kind"] == "message")
                .Select(d => d["message_id"].AsString)
                .OrderBy(id => id, StringComparer.Ordinal));
        Assert.Equal(1L, (await CounterAsync())["sequence"].ToInt64());
    }

    [Fact]
    [FreshDatabase("It adds a unique index of its own, which would make every later save in the class conflict.")]
    public async Task ADuplicateOnAnotherIndexIsAConflictWithoutARepairOrRetry()
    {
        await PrepareAsync();
        await using (MongoDBChatHistoryProvider setup = CreateProvider())
        {
            await setup.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        }

        // An application's own unique index: one message per role, so the next user message is a real duplicate there.
        await Collection.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("role"),
                new CreateIndexOptions<BsonDocument>
                {
                    Name = "user_unique_index",
                    Unique = true,
                    PartialFilterExpression = new BsonDocument("_kind", "message"),
                }));
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        var injector = FaultInjector.Over(RecordingCollection(recording));
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "b") { MessageId = "b" }]));

        Assert.Contains("other than the sequence index", exception.Message, StringComparison.Ordinal);
        Assert.Contains(
            "index: user_unique_index",
            Assert.Single(Assert.IsType<MongoBulkWriteException<BsonDocument>>(exception.InnerException).WriteErrors).Message,
            StringComparison.Ordinal);
        // No repair (its read and counter upsert) and no retry: one transaction, aborted.
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync", "FindAsync"], injector.Calls);
        Assert.Equal(1, Transactions(recorder));
        Assert.Equal(1, Count(recorder, "abortTransaction"));
        Assert.Equal(0, Count(recorder, "commitTransaction"));
        Assert.Equal(["a"], (await MessageDocumentsAsync()).Select(d => d["message_id"].AsString));
    }

    private async Task SaveAndClearOnAStandaloneServerAsync()
    {
        Assert.SkipWhen(
            MongoTestEnvironment.IsExternalDeployment,
            "R-057: a standalone mongod can't be created when MONGODB_URI points at an existing deployment");
        using var client = new MongoClient(await StandaloneMongoFixture.GetUriAsync());
        string databaseName = MongoTestEnvironment.CreateDatabaseName("history_standalone");
        IMongoCollection<BsonDocument> collection =
            client.GetDatabase(databaseName).GetCollection<BsonDocument>(CollectionName);
        try
        {
            await using MongoDBChatHistoryProvider provider = CreateProvider(collection);
            await provider.EnsureIndexesAsync();

            MongoDBCapabilityException save = await Assert.ThrowsAsync<MongoDBCapabilityException>(
                () => provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]));
            MongoDBCapabilityException clear = await Assert.ThrowsAsync<MongoDBCapabilityException>(
                () => provider.ClearMessagesAsync(new("session")));

            // Each operation's first read has connected, so the driver refuses the transaction itself.
            Assert.IsType<NotSupportedException>(save.InnerException);
            Assert.IsType<NotSupportedException>(clear.InnerException);
            Assert.Empty(await collection.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync());
        }
        finally
        {
            await client.DropDatabaseAsync(databaseName);
        }
    }

    private async Task SaveAndClearGivenTheServersNoTransactionsReplyAsync()
    {
        await PrepareAsync();
        await using (MongoDBChatHistoryProvider setup = CreateProvider())
        {
            await setup.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "kept") { MessageId = "kept" }]);
        }

        MongoCommandException noTransactions = ServerErrors.CommandFailed(
            20, "Transaction numbers are only allowed on a replica set member or mongos");
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        // The first command inside each transaction: the save's counter update and the clear's counter delete.
        var injector = FaultInjector.Over(RecordingCollection(recording))
            .FailBefore("FindOneAndUpdateAsync", 1, noTransactions)
            .FailBefore("DeleteOneAsync", 1, noTransactions);
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        MongoDBCapabilityException save = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]));
        MongoDBCapabilityException clear = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.ClearMessagesAsync(new("session")));

        Assert.Same(noTransactions, save.InnerException);
        Assert.Same(noTransactions, clear.InnerException);
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "FindAsync", "DeleteOneAsync"], injector.Calls);
        // Only the two reads before the transactions reached the server; nothing was written, committed or aborted.
        Assert.Equal(["find", "find"], recorder.Commands);
        Assert.Equal(["kept"], (await MessageDocumentsAsync()).Select(d => d["message_id"].AsString));
    }

    private async Task<BsonDocument> CounterAsync() =>
        Assert.Single(await AllDocumentsAsync(), document => document["_kind"] == "sequence");

    private static ChatHistoryProvider.InvokedContext Invoked(AgentSession session) =>
        new(new StubAgent(), session, [new ChatMessage(ChatRole.User, "retry")], []);

    // Synthetic: a connection failure built by hand. Unlike one the driver raises mid-transaction, it lacks the
    // TransientTransactionError label, so the driver's transaction retry does not apply to it.
    private static MongoConnectionException Offline() =>
        new(new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))), "offline");

    private sealed class TestSession : AgentSession
    {
        public TestSession() => this.SetMongoDBIdentity(new("session"));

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
