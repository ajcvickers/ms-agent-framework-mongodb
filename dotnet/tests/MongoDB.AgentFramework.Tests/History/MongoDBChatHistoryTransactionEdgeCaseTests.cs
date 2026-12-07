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
public sealed class MongoDBChatHistoryTransactionEdgeCaseTests : IAsyncLifetime
{
    private MongoClient _client = null!;
    private readonly List<string> _databases = [];

    public async ValueTask InitializeAsync()
    {
        await AtlasLocalFixture.EnsureStartedAsync();
        _client = new MongoClient(MongoTestEnvironment.Uri);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (string database in _databases)
        {
            await _client.DropDatabaseAsync(database);
        }

        _client?.Dispose();
    }

    // PersistenceTimeout through the new transaction flow, and the timed-out attempt's fallback id is reused.
    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task SaveBlockedOnAHeldCounterTimesOutAndTheRetryReusesItsFallbackId()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(SaveBlockedOnAHeldCounterTimesOutAndTheRetryReusesItsFallbackId));
        await using var seed = new MongoDBChatHistoryProvider(real, Options("held"));
        await seed.EnsureIndexesAsync();
        await seed.SaveMessagesAsync("held", [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);

        using IClientSessionHandle holder = await _client.StartSessionAsync();
        holder.StartTransaction();
        await real.UpdateOneAsync(
            holder,
            Builders<BsonDocument>.Filter.Eq("_kind", "sequence"),
            Builders<BsonDocument>.Update.Set("held", true));

        await using var provider = new MongoDBChatHistoryProvider(
            real, Options("held") with { PersistenceTimeout = TimeSpan.FromSeconds(2) });
        var session = new EdgeCaseSession();
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<MongoDBTimeoutException>(
            () => provider.InvokedAsync(Invoked(session, "no id"), default).AsTask());
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"took {watch.Elapsed}");
        Assert.Equal(1, session.StateBag.Count);   // retryable: the fallback id is kept
        string[] pendingIds = Guids(session.StateBag.Serialize().GetRawText());

        await holder.AbortTransactionAsync();
        await provider.InvokedAsync(Invoked(session, "no id"), default);

        BsonDocument stored = await real.Find(
                Builders<BsonDocument>.Filter.Eq("_kind", "message") &
                Builders<BsonDocument>.Filter.Ne("message_id", "seed"))
            .SingleAsync();
        Assert.Contains(stored["stable_message_id"].AsString, pendingIds);
        Assert.Equal(2L, stored["sequence"].ToInt64());
        Assert.Equal(0, session.StateBag.Count);
    }

    // ClearMessagesAsync timeout through its transaction leaves the session intact.
    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task ClearBlockedOnAHeldCounterTimesOutAndDeletesNothing()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(ClearBlockedOnAHeldCounterTimesOutAndDeletesNothing));
        await using var seed = new MongoDBChatHistoryProvider(real, Options("held"));
        await seed.EnsureIndexesAsync();
        await seed.SaveMessagesAsync("held", [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);

        using IClientSessionHandle holder = await _client.StartSessionAsync();
        holder.StartTransaction();
        await real.UpdateOneAsync(
            holder,
            Builders<BsonDocument>.Filter.Eq("_kind", "sequence"),
            Builders<BsonDocument>.Update.Set("held", true));
        await using var provider = new MongoDBChatHistoryProvider(
            real, Options("held") with { PersistenceTimeout = TimeSpan.FromSeconds(2) });

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => provider.ClearMessagesAsync("held"));
        await holder.AbortTransactionAsync();

        Assert.Equal(1, await CountAsync(real, "message"));
        Assert.Equal(1, await CountAsync(real, "sequence"));
    }

    // caller cancellation inside the clear transaction surfaces as cancellation, not a persistence failure.
    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task ClearCancelledInsideItsTransactionIsCancellationAndRollsBack()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(ClearCancelledInsideItsTransactionIsCancellationAndRollsBack));
        await using var seed = new MongoDBChatHistoryProvider(real, Options("cancel"));
        await seed.EnsureIndexesAsync();
        await seed.SaveMessagesAsync("cancel", [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        using var cancellation = new CancellationTokenSource();
        IMongoCollection<BsonDocument> intercepting = InterceptingCollectionProxy.Create(
            real,
            before: (name, _) =>
            {
                if (name == "DeleteOneAsync")
                {
                    cancellation.Cancel();
                }

                return Task.CompletedTask;
            });
        await using var provider = new MongoDBChatHistoryProvider(intercepting, Options("cancel"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.ClearMessagesAsync("cancel", cancellation.Token));

        Assert.Equal(1, await CountAsync(real, "message"));
        Assert.Equal(1, await CountAsync(real, "sequence"));
    }

    // the pre-check reads from the primary even when the injected collection prefers secondaries.
    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task PreCheckReadsFromThePrimaryWhenTheCollectionPrefersSecondaries()
    {
        string database = NewDatabase(nameof(PreCheckReadsFromThePrimaryWhenTheCollectionPrefersSecondaries));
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
        await using var provider = new MongoDBChatHistoryProvider(secondary, Options("primary"));
        ChatMessage[] batch = [new(ChatRole.User, "a") { MessageId = "a" }];

        await provider.SaveMessagesAsync("primary", batch);
        await provider.SaveMessagesAsync("primary", batch);   // idempotent: pre-check only

        Assert.Equal(2, finds.Count);
        Assert.All(finds, find => Assert.NotEqual(
            "secondary",
            find.GetValue("$readPreference", new BsonDocument()).AsBsonDocument.GetValue("mode", "").AsString));
    }

    // Retention and MaxAge use the commit-time created_at; expires_at is exactly created_at + Retention.
    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task CreatedAtAndExpiresAtAreWrittenAndMaxAgeReadsTheMessageBack()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(CreatedAtAndExpiresAtAreWrittenAndMaxAgeReadsTheMessageBack));
        TimeSpan retention = TimeSpan.FromDays(3);
        await using var provider = new MongoDBChatHistoryProvider(
            real, Options("ttl") with { Retention = retention, MaxAge = TimeSpan.FromHours(1) });
        DateTime before = DateTime.UtcNow.AddSeconds(-1);

        await provider.SaveMessagesAsync(
            "ttl",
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
        Assert.Equal(["a", "b"], (await provider.GetMessagesAsync("ttl")).Select(m => m.MessageId));
    }

    // a mixed explicit/fallback batch whose explicit message is already stored is a conflict, writes nothing,
    // and retires the framework retry state (spec: "conflict and retire ids").
    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task MixedBatchWithAnAlreadyStoredExplicitMessageIsAConflictAndRetiresRetryState()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(MixedBatchWithAnAlreadyStoredExplicitMessageIsAConflictAndRetiresRetryState));
        await using var provider = new MongoDBChatHistoryProvider(real, Options("mixed"));
        await provider.EnsureIndexesAsync();
        var user = new ChatMessage(ChatRole.User, "question") { MessageId = "u1" };
        await provider.SaveMessagesAsync("mixed", [user]);
        var session = new EdgeCaseSession();

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.InvokedAsync(
                new ChatHistoryProvider.InvokedContext(
                    new EdgeCaseAgent(), session, [user], [new ChatMessage(ChatRole.Assistant, "answer")]),
                default).AsTask());

        Assert.Contains("partly stored", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, session.StateBag.Count);
        Assert.Equal(1, await CountAsync(real, "message"));
        BsonDocument counter = await real.Find(Builders<BsonDocument>.Filter.Eq("_kind", "sequence")).SingleAsync();
        Assert.Equal(1L, counter["sequence"].ToInt64());
    }

    // two providers on one session racing explicit-id batches that overlap on one id: exactly one batch wins,
    // the other is a conflict, nothing partial is left, and sequences stay contiguous.
    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task OverlappingExplicitBatchesFromTwoProvidersOneWinsWhole()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(OverlappingExplicitBatchesFromTwoProvidersOneWinsWhole));
        await using var setup = new MongoDBChatHistoryProvider(real, Options("setup"));
        await setup.EnsureIndexesAsync();

        for (int round = 0; round < 25; round++)
        {
            string sessionId = $"overlap-{round}";
            await using var first = new MongoDBChatHistoryProvider(real, Options(sessionId));
            await using var second = new MongoDBChatHistoryProvider(real, Options(sessionId));
            ChatMessage[] a = [new(ChatRole.User, "x") { MessageId = "x" }, new(ChatRole.User, "y") { MessageId = "y" }];
            ChatMessage[] b = [new(ChatRole.User, "y") { MessageId = "y" }, new(ChatRole.User, "z") { MessageId = "z" }];

            Task[] saves = [first.SaveMessagesAsync(sessionId, a), second.SaveMessagesAsync(sessionId, b)];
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
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    [InlineData(500, 10)]
    [InlineData(5000, 10)]
    [InlineData(60, 1024 * 1024)]   // ~60 MB: the driver splits the insert into several commands in one transaction
    public async Task LargeBatchesCommitAtomicallyInOrder(int count, int size)
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(LargeBatchesCommitAtomicallyInOrder));
        await using var provider = new MongoDBChatHistoryProvider(real, Options("large") with { MaxMessages = 10_000 });
        await provider.EnsureIndexesAsync();
        ChatMessage[] batch = Enumerable.Range(0, count)
            .Select(i => new ChatMessage(ChatRole.User, $"{i}:" + new string('x', size)) { MessageId = $"m{i}" })
            .ToArray();

        await provider.SaveMessagesAsync("large", batch);

        List<BsonDocument> stored = await real.Find(Builders<BsonDocument>.Filter.Eq("_kind", "message"))
            .Project(Builders<BsonDocument>.Projection.Include("message_id").Include("sequence"))
            .Sort(Builders<BsonDocument>.Sort.Ascending("sequence")).ToListAsync();
        Assert.Equal(Enumerable.Range(1, count).Select(i => (long)i), stored.Select(d => d["sequence"].ToInt64()));
        Assert.Equal(batch.Select(m => m.MessageId), stored.Select(d => d["message_id"].AsString));

        await provider.SaveMessagesAsync("large", batch);   // idempotent re-save of the whole batch via the pre-check
        Assert.Equal(count, await CountAsync(real, "message"));
    }

    // clear resets the counter on the real server, so the next save starts at sequence 1 (counter scope fields
    // written by $setOnInsert must match clear's scope filter).
    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task ClearResetsTheCounterSoTheNextSaveStartsAtOne()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(ClearResetsTheCounterSoTheNextSaveStartsAtOne));
        await using var provider = new MongoDBChatHistoryProvider(real, Options("reset") with { TenantId = "t1" });
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync("reset", [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }, new ChatMessage(ChatRole.User, "b") { MessageId = "b" }]);
        BsonDocument counter = await real.Find(Builders<BsonDocument>.Filter.Eq("_kind", "sequence")).SingleAsync();
        Assert.Equal("t1", counter["tenant_id"].AsString);
        Assert.Equal("reset", counter["session_id"].AsString);
        Assert.True(counter["user_id"].IsBsonNull);
        Assert.True(counter["scope_discriminator"].IsString);

        Assert.Equal(2, await provider.ClearMessagesAsync("reset"));
        Assert.Equal(0, await real.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        await provider.SaveMessagesAsync("reset", [new ChatMessage(ChatRole.User, "c") { MessageId = "c" }]);

        BsonDocument message = await real.Find(Builders<BsonDocument>.Filter.Eq("_kind", "message")).SingleAsync();
        Assert.Equal(1L, message["sequence"].ToInt64());
        await provider.ValidateIndexesAsync();
    }

    private static string[] Guids(string text) =>
        System.Text.RegularExpressions.Regex.Matches(
                text, "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")
            .Cast<System.Text.RegularExpressions.Match>().Select(match => match.Value).ToArray();

    private static ChatHistoryProvider.InvokedContext Invoked(AgentSession session, string text) =>
        new(new EdgeCaseAgent(), session, [new ChatMessage(ChatRole.User, text)], []);

    private string NewDatabase(string name)
    {
        string database = MongoTestEnvironment.CreateDatabaseName(name);
        _databases.Add(database);
        return database;
    }

    private IMongoCollection<BsonDocument> NewCollection(string name) =>
        _client.GetDatabase(NewDatabase(name)).GetCollection<BsonDocument>("chat_history");

    private static MongoDBChatHistoryProviderOptions Options(string sessionId) =>
        new()
        {
            ApplicationId = "integration-history",
            AgentId = "history-agent",
            SessionId = sessionId,
            MaxMessages = 100,
            Retention = TimeSpan.FromDays(1),
        };

    private static Task<long> CountAsync(IMongoCollection<BsonDocument> collection, string kind) =>
        collection.CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("_kind", kind));

    internal sealed class EdgeCaseSession : AgentSession
    {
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
