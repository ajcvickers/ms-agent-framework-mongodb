using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>Edge cases of the transactional History save and clear, on real Atlas Local.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryTransactionEdgeCaseTests : IAsyncLifetime
{
    private const string CollectionName = "chat_history";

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

    // PersistenceTimeout through the new transaction flow, and the timed-out attempt's reserved position is reused.
    [Fact]
    public async Task SaveBlockedOnAHeldCounterTimesOutAndTheRetryReusesItsReservedPosition()
    {
        IMongoCollection<BsonDocument> real = _db.Collection(CollectionName);
        await using var seed = new MongoDBChatHistoryProvider(real, Options());
        await seed.EnsureIndexesAsync();
        await seed.SaveMessagesAsync(new("held"), [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);

        using IClientSessionHandle holder = await _db.Client.StartSessionAsync();
        holder.StartTransaction();
        await real.UpdateOneAsync(
            holder,
            Builders<BsonDocument>.Filter.Eq("_kind", "sequence"),
            Builders<BsonDocument>.Update.Set("held", true));

        await using var provider = new MongoDBChatHistoryProvider(
            real, Options() with { PersistenceTimeout = TimeSpan.FromSeconds(2) });
        string[] pendingIds;
        var session = new EdgeCaseSession("held");
        try
        {
            var watch = Stopwatch.StartNew();
            await Assert.ThrowsAsync<MongoDBTimeoutException>(
                () => provider.InvokedAsync(Invoked(session, "no id"), default).AsTask());
            watch.Stop();
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"took {watch.Elapsed}");
            // Retryable: the failed attempt stays pending with its reserved position (base 0).
            System.Text.Json.JsonElement pending =
                session.StateBag.Serialize().GetProperty(provider.StateKeys.Single());
            System.Text.Json.JsonElement failedAttempts = Assert.Single(
                pending.GetProperty("batches").EnumerateObject()).Value.GetProperty("failed");
            Assert.Equal(0L, Assert.Single(failedAttempts.EnumerateArray()).GetProperty("base").GetInt64());
            pendingIds = [MongoDBChatHistoryProvider.PositionMessageId(pending.GetProperty("lineage").GetString()!, 0)];
        }
        finally
        {
            await holder.AbortTransactionAsync();
        }

        await provider.InvokedAsync(Invoked(session, "no id"), default);

        BsonDocument stored = await real.Find(
                Builders<BsonDocument>.Filter.Eq("_kind", "message") &
                Builders<BsonDocument>.Filter.Ne("message_id", "seed"))
            .SingleAsync();
        Assert.Contains(stored["stable_message_id"].AsString, pendingIds);
        Assert.Equal(2L, stored["sequence"].ToInt64());
        Assert.Equal(2, session.StateBag.Count);
        Assert.Empty(session.StateBag.Serialize().GetProperty(provider.StateKeys.Single()).GetProperty("batches")
            .EnumerateObject());
    }

    // ClearMessagesAsync timeout through its transaction leaves the session intact.
    [Fact]
    public async Task ClearBlockedOnAHeldCounterTimesOutAndDeletesNothing()
    {
        IMongoCollection<BsonDocument> real = _db.Collection(CollectionName);
        await using var seed = new MongoDBChatHistoryProvider(real, Options());
        await seed.EnsureIndexesAsync();
        await seed.SaveMessagesAsync(new("held"), [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);

        using IClientSessionHandle holder = await _db.Client.StartSessionAsync();
        holder.StartTransaction();
        await real.UpdateOneAsync(
            holder,
            Builders<BsonDocument>.Filter.Eq("_kind", "sequence"),
            Builders<BsonDocument>.Update.Set("held", true));
        await using var provider = new MongoDBChatHistoryProvider(
            real, Options() with { PersistenceTimeout = TimeSpan.FromSeconds(2) });

        try
        {
            await Assert.ThrowsAsync<MongoDBTimeoutException>(() => provider.ClearMessagesAsync(new("held")));
        }
        finally
        {
            await holder.AbortTransactionAsync();
        }

        Assert.Equal(1, await CountAsync(real, "message"));
        Assert.Equal(1, await CountAsync(real, "sequence"));
    }

    // caller cancellation inside the clear transaction surfaces as cancellation, not a persistence failure.
    [Fact]
    public async Task ClearCancelledInsideItsTransactionIsCancellationAndRollsBack()
    {
        IMongoCollection<BsonDocument> real = _db.Collection(CollectionName);
        await using var seed = new MongoDBChatHistoryProvider(real, Options());
        await seed.EnsureIndexesAsync();
        await seed.SaveMessagesAsync(new("cancel"), [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        using var cancellation = new CancellationTokenSource();
        // Cancel as the transaction's first command (the counter delete) is about to be sent.
        var injector = FaultInjector.Over(real).OnCall(
            "DeleteOneAsync",
            1,
            () =>
            {
                cancellation.Cancel();
                return Task.CompletedTask;
            });
        await using var provider = new MongoDBChatHistoryProvider(injector.Collection, Options());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.ClearMessagesAsync(new("cancel"), cancellation.Token));

        Assert.Equal(["FindAsync", "DeleteOneAsync"], injector.Calls);
        Assert.Equal(1, await CountAsync(real, "message"));
        Assert.Equal(1, await CountAsync(real, "sequence"));
    }

    // the pre-check reads from the primary even when the injected collection prefers secondaries.
    [Fact]
    public async Task PreCheckReadsFromThePrimaryWhenTheCollectionPrefersSecondaries()
    {
        string database = _db.Name;
        var finds = new List<BsonDocument>();
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(MongoTestEnvironment.Uri);
        settings.ClusterConfigurator = builder => builder.Subscribe<CommandStartedEvent>(started =>
        {
            if (started.CommandName == "find" && started.DatabaseNamespace.DatabaseName == database)
            {
                lock (finds)
                {
                    finds.Add(started.Command.DeepClone().AsBsonDocument);
                }
            }
        });
        using var recording = new MongoClient(settings);
        IMongoCollection<BsonDocument> secondary = recording.GetDatabase(database)
            .GetCollection<BsonDocument>("chat_history")
            .WithReadPreference(ReadPreference.Secondary);
        await using var provider = new MongoDBChatHistoryProvider(secondary, Options());
        ChatMessage[] batch = [new(ChatRole.User, "a") { MessageId = "a" }];

        await provider.SaveMessagesAsync(new("primary"), batch);
        await provider.SaveMessagesAsync(new("primary"), batch);   // idempotent: pre-check only

        Assert.Equal(2, finds.Count);
        Assert.All(finds, find => Assert.NotEqual(
            "secondary",
            find.GetValue("$readPreference", new BsonDocument()).AsBsonDocument.GetValue("mode", "").AsString));
    }

    // Retention and MaxAge use the commit-time created_at; expires_at is exactly created_at + Retention.
    [Fact]
    public async Task CreatedAtAndExpiresAtAreWrittenAndMaxAgeReadsTheMessageBack()
    {
        IMongoCollection<BsonDocument> real = _db.Collection(CollectionName);
        TimeSpan retention = TimeSpan.FromDays(3);
        await using var provider = new MongoDBChatHistoryProvider(
            real, Options() with { Retention = retention, MaxAge = TimeSpan.FromHours(1) });
        DateTime before = DateTime.UtcNow.AddSeconds(-1);

        await provider.SaveMessagesAsync(
            new("ttl"),
            [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }, new ChatMessage(ChatRole.User, "b") { MessageId = "b" }]);

        DateTime after = DateTime.UtcNow.AddSeconds(1);
        List<BsonDocument> stored = await real.Find(Builders<BsonDocument>.Filter.Eq("_kind", "message")).ToListAsync();
        Assert.Equal(2, stored.Count);
        Assert.All(stored, document =>
        {
            DateTime created = document["created_at"].ToUniversalTime();
            Assert.InRange(created, before, after);
            Assert.Equal(created + retention, document["expires_at"].ToUniversalTime());
        });
        Assert.Equal(["a", "b"], (await provider.GetMessagesAsync(new("ttl"))).Select(m => m.MessageId));
    }

    // a mixed explicit/id-less batch whose explicit message is already stored is a conflict, writes nothing,
    // and leaves only the cursor in the retry state (no pending batch).
    [Fact]
    public async Task MixedBatchWithAnAlreadyStoredExplicitMessageIsAConflictAndLeavesOnlyTheCursor()
    {
        IMongoCollection<BsonDocument> real = _db.Collection(CollectionName);
        await using var provider = new MongoDBChatHistoryProvider(real, Options());
        await provider.EnsureIndexesAsync();
        var user = new ChatMessage(ChatRole.User, "question") { MessageId = "u1" };
        await provider.SaveMessagesAsync(new("mixed"), [user]);
        var session = new EdgeCaseSession("mixed");

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.InvokedAsync(
                new ChatHistoryProvider.InvokedContext(
                    new EdgeCaseAgent(), session, [user], [new ChatMessage(ChatRole.Assistant, "answer")]),
                default).AsTask());

        Assert.Contains("partly stored", exception.Message, StringComparison.OrdinalIgnoreCase);
        // No batch stays pending; the burned reservation stays as the cursor.
        Assert.Equal(2, session.StateBag.Count);
        Assert.Empty(session.StateBag.Serialize().GetProperty(provider.StateKeys.Single()).GetProperty("batches")
            .EnumerateObject());
        Assert.Equal(1, await CountAsync(real, "message"));
        BsonDocument counter = await real.Find(Builders<BsonDocument>.Filter.Eq("_kind", "sequence")).SingleAsync();
        Assert.Equal(1L, counter["sequence"].ToInt64());
    }

    // two providers on one session racing explicit-id batches that overlap on one id: exactly one batch wins,
    // the other is a conflict, nothing partial is left, and sequences stay contiguous.
    [Fact]
    public async Task OverlappingExplicitBatchesFromTwoProvidersOneWinsWhole()
    {
        IMongoCollection<BsonDocument> real = _db.Collection(CollectionName);
        await using var setup = new MongoDBChatHistoryProvider(real, Options());
        await setup.EnsureIndexesAsync();

        for (int round = 0; round < 25; round++)
        {
            string sessionId = $"overlap-{round}";
            await using var first = new MongoDBChatHistoryProvider(real, Options());
            await using var second = new MongoDBChatHistoryProvider(real, Options());
            ChatMessage[] a = [new(ChatRole.User, "x") { MessageId = "x" }, new(ChatRole.User, "y") { MessageId = "y" }];
            ChatMessage[] b = [new(ChatRole.User, "y") { MessageId = "y" }, new(ChatRole.User, "z") { MessageId = "z" }];

            Task[] saves = [first.SaveMessagesAsync(new(sessionId), a), second.SaveMessagesAsync(new(sessionId), b)];
            try
            {
                await Task.WhenAll(saves);
            }
            catch
            {
            }

            Assert.Equal(1, saves.Count(save => save.Status == TaskStatus.RanToCompletion));
            Task failed = saves.Single(save => save.Status != TaskStatus.RanToCompletion);
            Assert.IsType<MongoDBPersistenceException>(failed.Exception!.InnerException);
            string[] winner = saves[0].Status == TaskStatus.RanToCompletion ? ["x", "y"] : ["y", "z"];
            List<BsonDocument> stored = await real
                .Find(Builders<BsonDocument>.Filter.Eq("session_id", sessionId) &
                      Builders<BsonDocument>.Filter.Eq("_kind", "message"))
                .Sort(Builders<BsonDocument>.Sort.Ascending("sequence")).ToListAsync();
            Assert.Equal(winner, stored.Select(d => d["message_id"].AsString));
            Assert.Equal([1L, 2L], stored.Select(d => d["sequence"].ToInt64()));
        }
    }

    // large batches commit in one transaction with contiguous, in-order sequences.
    [Theory]
    [InlineData(500, 10)]
    [InlineData(5000, 10)]
    [InlineData(60, 1024 * 1024)]   // ~60 MB: the driver splits the insert into several commands in one transaction
    public async Task LargeBatchesCommitAtomicallyInOrder(int count, int size)
    {
        IMongoCollection<BsonDocument> real = _db.Collection(CollectionName);
        await using var provider = new MongoDBChatHistoryProvider(real, Options() with { MaxMessages = 10_000 });
        await provider.EnsureIndexesAsync();
        ChatMessage[] batch = Enumerable.Range(0, count)
            .Select(i => new ChatMessage(ChatRole.User, $"{i}:" + new string('x', size)) { MessageId = $"m{i}" })
            .ToArray();

        await provider.SaveMessagesAsync(new("large"), batch);

        List<BsonDocument> stored = await real.Find(Builders<BsonDocument>.Filter.Eq("_kind", "message"))
            .Project(Builders<BsonDocument>.Projection.Include("message_id").Include("sequence"))
            .Sort(Builders<BsonDocument>.Sort.Ascending("sequence")).ToListAsync();
        Assert.Equal(Enumerable.Range(1, count).Select(i => (long)i), stored.Select(d => d["sequence"].ToInt64()));
        Assert.Equal(batch.Select(m => m.MessageId), stored.Select(d => d["message_id"].AsString));

        await provider.SaveMessagesAsync(new("large"), batch);   // idempotent re-save of the whole batch via the pre-check
        Assert.Equal(count, await CountAsync(real, "message"));
    }

    // clear resets the counter on the real server, so the next save starts at sequence 1 (counter scope fields
    // written by $setOnInsert must match clear's scope filter).
    [Fact]
    public async Task ClearResetsTheCounterSoTheNextSaveStartsAtOne()
    {
        IMongoCollection<BsonDocument> real = _db.Collection(CollectionName);
        await using var provider = new MongoDBChatHistoryProvider(real, Options());
        var identity = new MongoDBSessionIdentity("reset", tenantId: "t1");
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync(identity, [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }, new ChatMessage(ChatRole.User, "b") { MessageId = "b" }]);
        BsonDocument counter = await real.Find(Builders<BsonDocument>.Filter.Eq("_kind", "sequence")).SingleAsync();
        Assert.Equal("t1", counter["tenant_id"].AsString);
        Assert.Equal("reset", counter["session_id"].AsString);
        Assert.True(counter["user_id"].IsBsonNull);
        Assert.True(counter["scope_discriminator"].IsString);

        Assert.Equal(2, await provider.ClearMessagesAsync(identity));
        Assert.Equal(0, await real.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        await provider.SaveMessagesAsync(identity, [new ChatMessage(ChatRole.User, "c") { MessageId = "c" }]);

        BsonDocument message = await real.Find(Builders<BsonDocument>.Filter.Eq("_kind", "message")).SingleAsync();
        Assert.Equal(1L, message["sequence"].ToInt64());
        await provider.ValidateIndexesAsync();
    }

    private static ChatHistoryProvider.InvokedContext Invoked(AgentSession session, string text) =>
        new(new EdgeCaseAgent(), session, [new ChatMessage(ChatRole.User, text)], []);

    private static MongoDBChatHistoryProviderOptions Options() =>
        new()
        {
            ApplicationId = "integration-history",
            AgentId = "history-agent",
            MaxMessages = 100,
            Retention = TimeSpan.FromDays(1),
        };

    private static Task<long> CountAsync(IMongoCollection<BsonDocument> collection, string kind) =>
        collection.CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("_kind", kind));

    internal sealed class EdgeCaseSession : AgentSession
    {
        public EdgeCaseSession(string sessionId) => this.SetMongoDBIdentity(new(sessionId));
    }

    internal sealed class EdgeCaseAgent : AIAgent
    {
        protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
            AgentSession session, JsonSerializerOptions? jsonSerializerOptions, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
            JsonElement serializedSession, JsonSerializerOptions? jsonSerializerOptions, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages, AgentSession? session, AgentRunOptions? options,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
            IEnumerable<ChatMessage> messages, AgentSession? session, AgentRunOptions? options,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
