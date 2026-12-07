using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>Counter repair, chunked pre-check and clear paths of the save and clear transactions (R-032), on real Atlas Local.</summary>
public sealed class MongoDBChatHistoryRepairAndChunkingTests : IAsyncLifetime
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

    // the clear's killSessions. The existing "clear-cancelled" case cancels before DeleteOneAsync, which is now the
    // first command of the clear's transaction, so no server transaction exists and nothing can strand. Interrupt
    // after the counter delete ran on the server instead, on a private cluster so no other test can reuse (and so
    // abort) the stranded server session.
    [Theory]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClearInterruptedAfterItsCounterDeleteDoesNotBlockAnotherApplicationInstance(bool deadline)
    {
        string database = NewDatabase(nameof(AClearInterruptedAfterItsCounterDeleteDoesNotBlockAnotherApplicationInstance));
        using MongoClient interruptedApplication = PrivateClient("interrupted");
        IMongoCollection<BsonDocument> real =
            interruptedApplication.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        await using var seed = new MongoDBChatHistoryProvider(real, Options("s"));
        await seed.EnsureIndexesAsync();
        await seed.SaveMessagesAsync("s", [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        using var cancellation = new CancellationTokenSource();
        IMongoCollection<BsonDocument> intercepting = InterceptingCollectionProxy.Create(
            real,
            after: async (name, args) =>
            {
                if (name == "DeleteOneAsync")
                {
                    if (deadline)
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, (CancellationToken)args[^1]!);
                    }
                    else
                    {
                        cancellation.Cancel();
                    }
                }
            });
        await using var interrupted = new MongoDBChatHistoryProvider(
            intercepting, Options("s") with { PersistenceTimeout = TimeSpan.FromSeconds(2) });

        Exception thrown = await Assert.ThrowsAnyAsync<Exception>(
            () => interrupted.ClearMessagesAsync("s", cancellation.Token));
        Assert.True(deadline ? thrown is MongoDBTimeoutException : thrown is OperationCanceledException, thrown.ToString());

        using MongoClient otherApplication = PrivateClient("other");
        await using var next = new MongoDBChatHistoryProvider(
            otherApplication.GetDatabase(database).GetCollection<BsonDocument>("chat_history"),
            Options("s") with { PersistenceTimeout = TimeSpan.FromSeconds(5) });
        await next.SaveMessagesAsync("s", [new ChatMessage(ChatRole.User, "y") { MessageId = "y" }]);
        Assert.Equal(2, await next.ClearMessagesAsync("s"));
    }

    // MarkDirty. A cancelled save's killSessions is sent unawaited; if its server session went back to the pool,
    // the next operation on the same client would reuse it and could be interrupted by the late killSessions (seen
    // as "operation was interrupted" on a CountDocuments once). Racy to observe, so this asserts the
    // cause instead: the cancelled transaction's lsid is never used again.
    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task ACancelledTransactionsServerSessionIsNeverReused()
    {
        string database = NewDatabase(nameof(ACancelledTransactionsServerSessionIsNeverReused));
        var commands = new List<(string Name, BsonValue Lsid)>();
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(MongoTestEnvironment.Uri);
        settings.ApplicationName = $"dirty-{Guid.NewGuid():N}";
        settings.ClusterConfigurator = builder => builder.Subscribe<CommandStartedEvent>(started =>
        {
            if (started.DatabaseNamespace.DatabaseName == database && started.Command.Contains("lsid"))
            {
                lock (commands)
                {
                    commands.Add((started.CommandName, started.Command["lsid"]["id"].DeepClone()));
                }
            }
        });
        using var application = new MongoClient(settings);
        IMongoCollection<BsonDocument> real = application.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        await using var provider = new MongoDBChatHistoryProvider(real, Options("s") with { MaxMessages = 1000 });
        await provider.EnsureIndexesAsync();
        CancellationTokenSource? cancellation = null;
        IMongoCollection<BsonDocument> intercepting = InterceptingCollectionProxy.Create(
            real,
            after: (name, _) =>
            {
                if (name == "FindOneAndUpdateAsync")
                {
                    cancellation?.Cancel();
                }

                return Task.CompletedTask;
            });
        await using var cancelling = new MongoDBChatHistoryProvider(intercepting, Options("s"));
        var cancelledLsids = new List<BsonValue>();

        for (int i = 0; i < 10; i++)
        {
            cancellation = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelling.SaveMessagesAsync(
                "s", [new ChatMessage(ChatRole.User, "x") { MessageId = $"x{i}" }], cancellation.Token));
            cancellation.Dispose();
            cancellation = null;
            lock (commands)
            {
                cancelledLsids.Add(commands.Last(c => c.Name == "findAndModify").Lsid);
                commands.Clear();
            }

            await provider.SaveMessagesAsync("s", [new ChatMessage(ChatRole.User, "y") { MessageId = $"y{i}" }]);
            lock (commands)
            {
                Assert.NotEmpty(commands);
                Assert.DoesNotContain(commands, c => cancelledLsids.Contains(c.Lsid));
            }
        }

        Assert.Equal(10, cancelledLsids.Distinct().Count());
        Assert.Equal(10, (await provider.GetMessagesAsync("s")).Count);
    }

    // the chunked pre-check. Re-saves of batches spanning chunks are idempotent, and "partly stored" is detected
    // whichever chunk holds the stored or the new identities.
    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task PreCheckChunksAreIdempotentAndDetectPartlyStoredBatchesInAnyChunk()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(PreCheckChunksAreIdempotentAndDetectPartlyStoredBatchesInAnyChunk));
        await using var provider = new MongoDBChatHistoryProvider(real, Options("chunks") with { MaxMessages = 10_000 });
        await provider.EnsureIndexesAsync();
        ChatMessage[] fiveThousandAndOne = Batch(Enumerable.Range(0, 5_001).Select(i => $"m{i}"));
        ChatMessage[] tenThousand = Batch(Enumerable.Range(0, 10_000).Select(i => $"k{i}"));

        await provider.SaveMessagesAsync("chunks", fiveThousandAndOne);
        await provider.SaveMessagesAsync("chunks", fiveThousandAndOne);   // two chunks, both fully stored
        await provider.SaveMessagesAsync("chunks", tenThousand);
        await provider.SaveMessagesAsync("chunks", tenThousand);           // exactly two full chunks
        Assert.Equal(15_001, await CountAsync(real, "message"));
        Assert.Equal(15_001L, (await real.Find(Kind("sequence")).SingleAsync())["sequence"].ToInt64());

        // The only stored identity is in the second chunk; then only in the first chunk.
        ChatMessage[] storedInSecondChunk = Batch(Enumerable.Range(0, 5_000).Select(i => $"n{i}").Append("m0"));
        ChatMessage[] storedInFirstChunk = Batch(new[] { "m1" }.Concat(Enumerable.Range(0, 5_000).Select(i => $"p{i}")));
        foreach (ChatMessage[] batch in new[] { storedInSecondChunk, storedInFirstChunk })
        {
            MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
                () => provider.SaveMessagesAsync("chunks", batch));
            Assert.Contains("partly stored", exception.Message, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(15_001, await CountAsync(real, "message"));
    }

    // several writers that all hit the deleted counter repair it and all commit, contiguously.
    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task ConcurrentWritersAllRepairADeletedCounterAndCommit()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(ConcurrentWritersAllRepairADeletedCounterAndCommit));
        await using var setup = new MongoDBChatHistoryProvider(real, Options("setup"));
        await setup.EnsureIndexesAsync();

        for (int round = 0; round < 15; round++)
        {
            string sessionId = $"repair-{round}";
            await using var seed = new MongoDBChatHistoryProvider(real, Options(sessionId));
            await seed.SaveMessagesAsync(sessionId, Batch(["a", "b", "c"]));
            await real.DeleteOneAsync(Kind("sequence") & Builders<BsonDocument>.Filter.Eq("session_id", sessionId));
            var writers = Enumerable.Range(0, 3)
                .Select(_ => new MongoDBChatHistoryProvider(real, Options(sessionId)))
                .ToArray();
            try
            {
                await Task.WhenAll(writers.Select((writer, w) =>
                    writer.SaveMessagesAsync(sessionId, Batch([$"w{w}-1", $"w{w}-2"]))));
            }
            finally
            {
                foreach (MongoDBChatHistoryProvider writer in writers)
                {
                    await writer.DisposeAsync();
                }
            }

            FilterDefinition<BsonDocument> session = Builders<BsonDocument>.Filter.Eq("session_id", sessionId);
            List<long> sequences = (await real.Find(Kind("message") & session)
                    .Sort(Builders<BsonDocument>.Sort.Ascending("sequence")).ToListAsync())
                .Select(d => d["sequence"].ToInt64()).ToList();
            Assert.Equal(Enumerable.Range(1, 9).Select(i => (long)i), sequences);
            Assert.Equal(9L, (await real.Find(Kind("sequence") & session).SingleAsync())["sequence"].ToInt64());
        }
    }

    // a duplicate key that is not on the sequence (here a caller's own unique index) is a conflict, writes
    // nothing, and the repair never lowers a counter that is above the stored messages ($max, not $set).
    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task ANonSequenceDuplicateIsAConflictAndTheRepairDoesNotLowerTheCounter()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(ANonSequenceDuplicateIsAConflictAndTheRepairDoesNotLowerTheCounter));
        await using var provider = new MongoDBChatHistoryProvider(real, Options("s"));
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync("s", Batch(["a"]));
        await real.UpdateOneAsync(Kind("sequence"), Builders<BsonDocument>.Update.Set("sequence", 10L));
        await real.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("role"),
            new CreateIndexOptions<BsonDocument>
            {
                Unique = true,
                PartialFilterExpression = Kind("message"),
            }));

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync("s", Batch(["b"])));

        Assert.Contains("not caused by a concurrent save", exception.Message, StringComparison.Ordinal);
        Assert.Contains("other than the sequence index", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, await CountAsync(real, "message"));
        Assert.Equal(10L, (await real.Find(Kind("sequence")).SingleAsync())["sequence"].ToInt64());
    }

    // A stored sequence that is not a plausible counter value (a tampered or corrupt document) must never be written
    // into the counter: every later $inc would fail ("Failed to apply $inc ... 9223372036854775807") until the session
    // is cleared, even after the bad document is removed.
    [Theory]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    [InlineData("long-max")]
    [InlineData("double-huge")]
    [InlineData("string")]
    public async Task ATamperedStoredSequenceIsNotWrittenIntoTheCounter(string tamper)
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(ATamperedStoredSequenceIsNotWrittenIntoTheCounter) + tamper);
        await using var provider = new MongoDBChatHistoryProvider(real, Options("s"));
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync("s", Batch(["a", "b", "c"]));
        BsonValue bad = tamper switch
        {
            "long-max" => long.MaxValue,
            "double-huge" => 1e30,
            _ => "9",
        };
        await real.UpdateOneAsync(
            new BsonDocument { { "_kind", "message" }, { "stable_message_id", "c" } },
            Builders<BsonDocument>.Update.Set("sequence", bad));
        await real.UpdateOneAsync(Kind("sequence"), Builders<BsonDocument>.Update.Set("sequence", 1L));

        if (tamper == "long-max")
        {
            // The only candidate is out of bounds, so nothing is written to the counter and the conflict is reported.
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.SaveMessagesAsync("s", Batch(["d"])));
            Assert.Equal(3, await CountAsync(real, "message"));
        }
        else
        {
            // A sequence that is not an int or long is ignored: the repair uses the highest numeric one and the save succeeds.
            await provider.SaveMessagesAsync("s", Batch(["d"]));
            Assert.Equal(4, await CountAsync(real, "message"));
        }

        long counter = (await real.Find(Kind("sequence")).SingleAsync())["sequence"].ToInt64();
        Assert.True(counter < 1000, $"the counter was raised to {counter}");
        // The session still works after it is cleared.
        await provider.ClearMessagesAsync("s");
        await provider.SaveMessagesAsync("s", Batch(["e"]));
        Assert.Equal(["e"], (await provider.GetMessagesAsync("s")).Select(m => m.MessageId));
    }

    // The repair's counter upsert runs outside a transaction, and its filter carries the scope fields as well as _id, so
    // the server does not retry a duplicate-key upsert for the writer that loses the race to create the counter
    // document (E11000 on _id_). The repair must retry it, as the document now exists and the $max update applies.
    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task ARepairUpsertThatLosesTheCounterCreationRaceIsRetried()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(ARepairUpsertThatLosesTheCounterCreationRaceIsRetried));
        await using var setup = new MongoDBChatHistoryProvider(real, Options("s"));
        await setup.EnsureIndexesAsync();
        await setup.SaveMessagesAsync("s", Batch(["a", "b", "c"]));
        await real.DeleteOneAsync(Kind("sequence"));
        int upserts = 0;
        IMongoCollection<BsonDocument> intercepting = InterceptingCollectionProxy.Create(
            real,
            before: (name, args) =>
            {
                // The repair's counter update is the only FindOneAndUpdateAsync outside a session.
                if (name == "FindOneAndUpdateAsync" && args[0] is not IClientSessionHandle &&
                    Interlocked.Increment(ref upserts) == 1)
                {
                    throw HistoryCollectionProxy.HistoryDuplicateKey();
                }

                return Task.CompletedTask;
            });
        await using var provider = new MongoDBChatHistoryProvider(intercepting, Options("s"));

        await provider.SaveMessagesAsync("s", Batch(["d"]));

        Assert.Equal(["a", "b", "c", "d"], (await provider.GetMessagesAsync("s")).Select(m => m.MessageId));
        Assert.True(upserts >= 2, "the repair did not retry its upsert");
    }

    // $max, not $set, under concurrency: a writer that commits between the repair's read of the highest stored
    // sequence and its counter update must not be overtaken by a lowered counter (which would conflict the retry).
    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task ARepairRacingAnotherWritersCommitDoesNotLowerTheCounter()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(ARepairRacingAnotherWritersCommitDoesNotLowerTheCounter));
        await using var other = new MongoDBChatHistoryProvider(real, Options("s"));
        await other.EnsureIndexesAsync();
        await other.SaveMessagesAsync("s", Batch(["a", "b", "c"]));
        await real.DeleteOneAsync(Kind("sequence"));
        int raced = 0;
        IMongoCollection<BsonDocument> intercepting = InterceptingCollectionProxy.Create(
            real,
            before: async (name, args) =>
            {
                // The repair's counter update is the only FindOneAndUpdateAsync outside a session.
                if (name == "FindOneAndUpdateAsync" && args[0] is not IClientSessionHandle &&
                    Interlocked.Increment(ref raced) == 1)
                {
                    await other.SaveMessagesAsync("s", Batch(["q"]));
                }
            });
        await using var repairing = new MongoDBChatHistoryProvider(intercepting, Options("s"));

        await repairing.SaveMessagesAsync("s", Batch(["d"]));

        Assert.Equal(1, raced);
        Assert.Equal(["a", "b", "c", "q", "d"], (await other.GetMessagesAsync("s")).Select(m => m.MessageId));
        Assert.Equal(5L, (await real.Find(Kind("sequence")).SingleAsync())["sequence"].ToInt64());
    }

    // the repaired counter carries the session scope, so a clear deletes it and the next save starts at 1.
    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task ARepairedCounterIsScopedSoClearResetsIt()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(ARepairedCounterIsScopedSoClearResetsIt));
        await using var provider = new MongoDBChatHistoryProvider(real, Options("s") with { TenantId = "t" });
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync("s", Batch(["a", "b"]));
        await real.DeleteOneAsync(Kind("sequence"));
        await provider.SaveMessagesAsync("s", Batch(["c"]));   // repairs

        BsonDocument counter = await real.Find(Kind("sequence")).SingleAsync();
        Assert.Equal(3L, counter["sequence"].ToInt64());
        Assert.Equal("s", counter["session_id"].AsString);
        Assert.Equal("t", counter["tenant_id"].AsString);
        Assert.True(counter["scope_discriminator"].IsString);
        Assert.Equal(3, await provider.ClearMessagesAsync("s"));
        Assert.Equal(0, await real.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));

        await provider.SaveMessagesAsync("s", Batch(["d"]));
        Assert.Equal(1L, (await real.Find(Kind("message")).SingleAsync())["sequence"].ToInt64());
    }

    // the repair's read of the highest stored sequence goes to the primary even when the collection prefers
    // secondaries (a lagging secondary would under-report it). Atlas Local is a direct connection, so this checks the
    // read preference on the wire, as G4 does for the pre-check.
    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task TheRepairReadsThePrimaryWhenTheCollectionPrefersSecondaries()
    {
        string database = NewDatabase(nameof(TheRepairReadsThePrimaryWhenTheCollectionPrefersSecondaries));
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
        IMongoCollection<BsonDocument> primary = recording.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        await using var seed = new MongoDBChatHistoryProvider(primary, Options("s"));
        await seed.EnsureIndexesAsync();
        await seed.SaveMessagesAsync("s", Batch(["a"]));
        await primary.DeleteOneAsync(Kind("sequence"));
        await using var provider = new MongoDBChatHistoryProvider(
            primary.WithReadPreference(ReadPreference.Secondary), Options("s"));
        lock (finds)
        {
            finds.Clear();
        }

        await provider.SaveMessagesAsync("s", Batch(["b"]));

        // pre-check, post-duplicate re-read, repair's highest-sequence read, retry's pre-check
        Assert.Equal(4, finds.Count);
        Assert.Contains(finds, find => find.Contains("sort"));
        Assert.All(finds, find => Assert.NotEqual(
            "secondary",
            find.GetValue("$readPreference", new BsonDocument()).AsBsonDocument.GetValue("mode", "").AsString));
    }

    // id-less messages saved through the framework keep their fallback ids through the repaired path, and the
    // retry state is retired once the repaired save commits.
    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task FrameworkSaveOfIdlessMessagesThroughARepairCommitsAndRetiresRetryState()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(FrameworkSaveOfIdlessMessagesThroughARepairCommitsAndRetiresRetryState));
        await using var provider = new MongoDBChatHistoryProvider(real, Options("s"));
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync("s", Batch(["a", "b"]));
        await real.DeleteOneAsync(Kind("sequence"));
        var session = new MongoDBChatHistoryTransactionEdgeCaseTests.EdgeCaseSession();

        await provider.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                new MongoDBChatHistoryTransactionEdgeCaseTests.EdgeCaseAgent(),
                session,
                [new ChatMessage(ChatRole.User, "q")],
                [new ChatMessage(ChatRole.Assistant, "r")]),
            default);

        Assert.Equal(0, session.StateBag.Count);
        List<BsonDocument> stored = await real.Find(Kind("message"))
            .Sort(Builders<BsonDocument>.Sort.Ascending("sequence")).ToListAsync();
        Assert.Equal([1L, 2, 3, 4], stored.Select(d => d["sequence"].ToInt64()));
        Assert.All(stored.Skip(2), d => Assert.True(Guid.TryParse(d["stable_message_id"].AsString, out _)));
        Assert.Equal(["a", "b", null, null], (await provider.GetMessagesAsync("s")).Select(m => m.MessageId));
    }

    private static ChatMessage[] Batch(IEnumerable<string> ids) =>
        ids.Select(id => new ChatMessage(ChatRole.User, id) { MessageId = id }).ToArray();

    private static FilterDefinition<BsonDocument> Kind(string kind) => Builders<BsonDocument>.Filter.Eq("_kind", kind);

    // ApplicationName is part of the driver's cluster key: a private cluster and server-session pool.
    private static MongoClient PrivateClient(string name)
    {
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(MongoTestEnvironment.Uri);
        settings.ApplicationName = $"{name}-{Guid.NewGuid():N}";
        return new MongoClient(settings);
    }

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
        };

    private static Task<long> CountAsync(IMongoCollection<BsonDocument> collection, string kind) =>
        collection.CountDocumentsAsync(Kind(kind));
}
