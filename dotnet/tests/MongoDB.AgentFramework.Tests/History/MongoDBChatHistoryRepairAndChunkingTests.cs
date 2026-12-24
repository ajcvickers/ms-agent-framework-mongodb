using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>Counter repair, chunked pre-check and clear paths of the save and clear transactions (R-032), on real Atlas Local.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryRepairAndChunkingTests : IAsyncLifetime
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

    // the clear's killSessions. The existing "clear-cancelled" case cancels before DeleteOneAsync, which is now the
    // first command of the clear's transaction, so no server transaction exists and nothing can strand. Interrupt
    // after the counter delete ran on the server instead, on a private cluster so no other test can reuse (and so
    // abort) the stranded server session.
    [Theory]
    [FreshDatabase("The interrupted clear strands a server transaction that would block the next test's reset.")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClearInterruptedAfterItsCounterDeleteDoesNotBlockAnotherApplicationInstance(bool deadline)
    {
        string database = _db.Name;
        using MongoClient interruptedApplication = PrivateClient("interrupted");
        IMongoCollection<BsonDocument> real =
            interruptedApplication.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        await using var seed = new MongoDBChatHistoryProvider(real, Options());
        await seed.EnsureIndexesAsync();
        await seed.SaveMessagesAsync(new("s"), [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        using var cancellation = new CancellationTokenSource();
        // Both interrupt once the counter delete has run on the server: the deadline case holds the next command (the
        // message delete) until the 2 s PersistenceTimeout cancels it; the other cancels the caller's token.
        var injector = deadline
            ? FaultInjector.Over(real).Hang("DeleteManyAsync", 1)
            : FaultInjector.Over(real).OnCallCompleted(
                "DeleteOneAsync",
                1,
                () =>
                {
                    cancellation.Cancel();
                    return Task.CompletedTask;
                });
        await using var interrupted = new MongoDBChatHistoryProvider(
            injector.Collection, Options() with { PersistenceTimeout = TimeSpan.FromSeconds(2) });

        Exception thrown = await Assert.ThrowsAnyAsync<Exception>(
            () => interrupted.ClearMessagesAsync(new("s"), cancellation.Token));
        Assert.True(deadline ? thrown is MongoDBTimeoutException : thrown is OperationCanceledException, thrown.ToString());
        Assert.Equal(["FindAsync", "DeleteOneAsync", "DeleteManyAsync"], injector.Calls);

        using MongoClient otherApplication = PrivateClient("other");
        await using var next = new MongoDBChatHistoryProvider(
            otherApplication.GetDatabase(database).GetCollection<BsonDocument>("chat_history"),
            Options() with { PersistenceTimeout = TimeSpan.FromSeconds(5) });
        await next.SaveMessagesAsync(new("s"), [new ChatMessage(ChatRole.User, "y") { MessageId = "y" }]);
        Assert.Equal(2, await next.ClearMessagesAsync(new("s")));
    }

    // MarkDirty. A cancelled save's killSessions is sent unawaited; if its server session went back to the pool,
    // the next operation on the same client would reuse it and could be interrupted by the late killSessions (seen
    // as "operation was interrupted" on a CountDocuments once). Racy to observe, so this asserts the
    // cause instead: the cancelled transaction's lsid is never used again.
    [Fact]
    [FreshDatabase("Ten cancelled saves strand server transactions that would block the next test's reset.")]
    public async Task ACancelledTransactionsServerSessionIsNeverReused()
    {
        string database = _db.Name;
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
        await using var provider = new MongoDBChatHistoryProvider(real, Options() with { MaxMessages = 1000 });
        await provider.EnsureIndexesAsync();
        CancellationTokenSource? cancellation = null;
        // Each cancelled save cancels once its counter findAndModify has run inside the transaction.
        var injector = FaultInjector.Over(real);
        for (int nth = 1; nth <= 10; nth++)
        {
            injector.OnCallCompleted(
                "FindOneAndUpdateAsync",
                nth,
                () =>
                {
                    cancellation?.Cancel();
                    return Task.CompletedTask;
                });
        }

        await using var cancelling = new MongoDBChatHistoryProvider(injector.Collection, Options());
        var cancelledLsids = new List<BsonValue>();

        for (int i = 0; i < 10; i++)
        {
            cancellation = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelling.SaveMessagesAsync(
                new("s"), [new ChatMessage(ChatRole.User, "x") { MessageId = $"x{i}" }], cancellation.Token));
            Assert.Equal(i + 1, injector.CallCount("FindOneAndUpdateAsync"));
            cancellation.Dispose();
            cancellation = null;
            lock (commands)
            {
                cancelledLsids.Add(commands.Last(c => c.Name == "findAndModify").Lsid);
                commands.Clear();
            }

            await provider.SaveMessagesAsync(new("s"), [new ChatMessage(ChatRole.User, "y") { MessageId = $"y{i}" }]);
            lock (commands)
            {
                Assert.NotEmpty(commands);
                Assert.DoesNotContain(commands, c => cancelledLsids.Contains(c.Lsid));
            }
        }

        // Every cancelled save reached its insert with the token already cancelled, and went no further.
        Assert.Equal(
            Enumerable.Repeat<string[]>(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"], 10).SelectMany(static calls => calls),
            injector.Calls);
        Assert.Equal(10, cancelledLsids.Distinct().Count());
        Assert.Equal(10, (await provider.GetMessagesAsync(new("s"))).Count);
    }

    // the chunked pre-check. Re-saves of batches spanning chunks are idempotent, and "partly stored" is detected
    // whichever chunk holds the stored or the new identities.
    [Fact]
    public async Task PreCheckChunksAreIdempotentAndDetectPartlyStoredBatchesInAnyChunk()
    {
        IMongoCollection<BsonDocument> real = _db.Collection(CollectionName);
        await using var provider = new MongoDBChatHistoryProvider(real, Options() with { MaxMessages = 10_000 });
        await provider.EnsureIndexesAsync();
        ChatMessage[] fiveThousandAndOne = Batch(Enumerable.Range(0, 5_001).Select(i => $"m{i}"));
        ChatMessage[] tenThousand = Batch(Enumerable.Range(0, 10_000).Select(i => $"k{i}"));

        await provider.SaveMessagesAsync(new("chunks"), fiveThousandAndOne);
        await provider.SaveMessagesAsync(new("chunks"), fiveThousandAndOne);   // two chunks, both fully stored
        await provider.SaveMessagesAsync(new("chunks"), tenThousand);
        await provider.SaveMessagesAsync(new("chunks"), tenThousand);           // exactly two full chunks
        Assert.Equal(15_001, await CountAsync(real, "message"));
        Assert.Equal(15_001L, (await real.Find(Kind("sequence")).SingleAsync())["sequence"].ToInt64());

        // The only stored identity is in the second chunk; then only in the first chunk.
        ChatMessage[] storedInSecondChunk = Batch(Enumerable.Range(0, 5_000).Select(i => $"n{i}").Append("m0"));
        ChatMessage[] storedInFirstChunk = Batch(new[] { "m1" }.Concat(Enumerable.Range(0, 5_000).Select(i => $"p{i}")));
        foreach (ChatMessage[] batch in new[] { storedInSecondChunk, storedInFirstChunk })
        {
            MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
                () => provider.SaveMessagesAsync(new("chunks"), batch));
            Assert.Contains("partly stored", exception.Message, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(15_001, await CountAsync(real, "message"));
    }

    // several writers that all hit the deleted counter repair it and all commit, contiguously.
    [Fact]
    public async Task ConcurrentWritersAllRepairADeletedCounterAndCommit()
    {
        IMongoCollection<BsonDocument> real = _db.Collection(CollectionName);
        await using var setup = new MongoDBChatHistoryProvider(real, Options());
        await setup.EnsureIndexesAsync();

        for (int round = 0; round < 15; round++)
        {
            string sessionId = $"repair-{round}";
            await using var seed = new MongoDBChatHistoryProvider(real, Options());
            await seed.SaveMessagesAsync(new(sessionId), Batch(["a", "b", "c"]));
            await real.DeleteOneAsync(Kind("sequence") & Builders<BsonDocument>.Filter.Eq("session_id", sessionId));
            var writers = Enumerable.Range(0, 3)
                .Select(_ => new MongoDBChatHistoryProvider(real, Options()))
                .ToArray();
            try
            {
                await Task.WhenAll(writers.Select((writer, w) =>
                    writer.SaveMessagesAsync(new(sessionId), Batch([$"w{w}-1", $"w{w}-2"]))));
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
    [FreshDatabase("It adds a unique index of its own, which would make every later save in the class conflict.")]
    public async Task ANonSequenceDuplicateIsAConflictAndTheRepairDoesNotLowerTheCounter()
    {
        IMongoCollection<BsonDocument> real = _db.Collection(CollectionName);
        await using var provider = new MongoDBChatHistoryProvider(real, Options());
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync(new("s"), Batch(["a"]));
        await real.UpdateOneAsync(Kind("sequence"), Builders<BsonDocument>.Update.Set("sequence", 10L));
        await real.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("role"),
            new CreateIndexOptions<BsonDocument>
            {
                Unique = true,
                PartialFilterExpression = Kind("message"),
            }));

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(new("s"), Batch(["b"])));

        Assert.Contains("not caused by a concurrent save", exception.Message, StringComparison.Ordinal);
        Assert.Contains("other than the sequence index", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, await CountAsync(real, "message"));
        Assert.Equal(10L, (await real.Find(Kind("sequence")).SingleAsync())["sequence"].ToInt64());
    }

    // A stored sequence that is not a plausible counter value (a tampered or corrupt document) must never be written
    // into the counter: every later $inc would fail ("Failed to apply $inc ... 9223372036854775807") until the session
    // is cleared, even after the bad document is removed.
    [Theory]
    [InlineData("long-max")]
    [InlineData("double-huge")]
    [InlineData("string")]
    public async Task ATamperedStoredSequenceIsNotWrittenIntoTheCounter(string tamper)
    {
        IMongoCollection<BsonDocument> real = _db.Collection(CollectionName);
        await using var provider = new MongoDBChatHistoryProvider(real, Options());
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync(new("s"), Batch(["a", "b", "c"]));
        BsonValue bad = tamper switch
        {
            "long-max" => long.MaxValue,
            "double-huge" => 1e30,
            _ => "9",
        };
        await real.UpdateOneAsync(
            new BsonDocument { { "_kind", "message" }, { "message_id", "c" } },
            Builders<BsonDocument>.Update.Set("sequence", bad));
        await real.UpdateOneAsync(Kind("sequence"), Builders<BsonDocument>.Update.Set("sequence", 1L));

        if (tamper == "long-max")
        {
            // The only candidate is out of bounds, so nothing is written to the counter and the conflict is reported.
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.SaveMessagesAsync(new("s"), Batch(["d"])));
            Assert.Equal(3, await CountAsync(real, "message"));
        }
        else
        {
            // A sequence that is not an int or long is ignored: the repair uses the highest numeric one and the save succeeds.
            await provider.SaveMessagesAsync(new("s"), Batch(["d"]));
            Assert.Equal(4, await CountAsync(real, "message"));
        }

        long counter = (await real.Find(Kind("sequence")).SingleAsync())["sequence"].ToInt64();
        Assert.True(counter < 1000, $"the counter was raised to {counter}");
        // The session still works after it is cleared.
        await provider.ClearMessagesAsync(new("s"));
        await provider.SaveMessagesAsync(new("s"), Batch(["e"]));
        Assert.Equal(["e"], (await provider.GetMessagesAsync(new("s"))).Select(m => m.MessageId));
    }

    // The repair's counter upsert runs outside a transaction, and its filter carries the scope fields as well as _id, so
    // the server does not retry a duplicate-key upsert for the writer that loses the race to create the counter
    // document (E11000 on _id_). The repair must retry it, as the document now exists and the $max update applies.
    [Fact]
    public async Task ARepairUpsertThatLosesTheCounterCreationRaceIsRetried()
    {
        IMongoCollection<BsonDocument> real = _db.Collection(CollectionName);
        await using var setup = new MongoDBChatHistoryProvider(real, Options());
        await setup.EnsureIndexesAsync();
        await setup.SaveMessagesAsync(new("s"), Batch(["a", "b", "c"]));
        MongoCommandException lostRace = await CounterCreationDuplicateAsync(real);
        await real.DeleteOneAsync(Kind("sequence"));
        // The save's counter findAndModify (in the transaction) is call 1; the repair's non-transactional counter
        // upsert is call 2 (read from a no-rule run's Calls). It fails as the race's loser does.
        var injector = FaultInjector.Over(real).OnCall(
            "FindOneAndUpdateAsync",
            2,
            args =>
            {
                Assert.IsNotAssignableFrom<IClientSessionHandle>(args[0]);
                return Task.FromException(lostRace);
            });
        await using var provider = new MongoDBChatHistoryProvider(injector.Collection, Options());

        await provider.SaveMessagesAsync(new("s"), Batch(["d"]));

        // The save, its duplicate re-read, the repair (its read, the lost upsert and its retry), then the retried save.
        Assert.Equal(
            [
                "FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync", "FindAsync",
                "FindAsync", "FindOneAndUpdateAsync", "FindOneAndUpdateAsync",
                "FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync",
            ],
            injector.Calls);
        Assert.Equal(["a", "b", "c", "d"], (await provider.GetMessagesAsync(new("s"))).Select(m => m.MessageId));
        Assert.Equal(4L, (await real.Find(Kind("sequence")).SingleAsync())["sequence"].ToInt64());
    }

    // A clear that removes the session's messages while a save is repairing its counter leaves the repair nothing to
    // raise the counter to: it skips its upsert, and the retried save commits at sequence 1 (the counter it deleted is
    // gone too).
    [Fact]
    public async Task ARepairThatFindsNothingAfterARacingClearStillCommitsTheRetriedSave()
    {
        IMongoCollection<BsonDocument> real = _db.Collection(CollectionName);
        await using var setup = new MongoDBChatHistoryProvider(real, Options());
        await setup.EnsureIndexesAsync();
        await setup.SaveMessagesAsync(new("s"), Batch(["a", "b", "c"]));
        await real.DeleteOneAsync(Kind("sequence"));
        // FindAsync call 1 is the save's pre-check, 2 its re-read after the sequence-index duplicate and 3 the repair's
        // read of the highest stored sequence (read from a no-rule run's Calls). The other writer's delete goes through
        // the real collection just before that read, so it is not counted here.
        var injector = FaultInjector.Over(real).OnCall(
            "FindAsync",
            3,
            async () => Assert.Equal(3, (await real.DeleteManyAsync(Kind("message"))).DeletedCount));
        await using var provider = new MongoDBChatHistoryProvider(injector.Collection, Options());

        await provider.SaveMessagesAsync(new("s"), Batch(["d"]));

        // The save, its duplicate re-read, the repair's read (no counter upsert follows), then the retried save.
        Assert.Equal(
            [
                "FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync", "FindAsync",
                "FindAsync",
                "FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync",
            ],
            injector.Calls);
        BsonDocument stored = await real.Find(Kind("message")).SingleAsync();
        Assert.Equal("d", stored["message_id"].AsString);
        Assert.Equal(1L, stored["sequence"].ToInt64());
        Assert.Equal(1L, (await real.Find(Kind("sequence")).SingleAsync())["sequence"].ToInt64());
    }

    // A real duplicate-key reply to the repair's kind of upsert: a filter on the counter's _id whose other fields do
    // not match the stored counter makes the server insert a second document with that _id (E11000 on _id_), the
    // error the writer that loses the counter-creation race gets.
    private static async Task<MongoCommandException> CounterCreationDuplicateAsync(IMongoCollection<BsonDocument> real)
    {
        BsonDocument counter = await real.Find(Kind("sequence")).SingleAsync();
        MongoCommandException duplicate = await Assert.ThrowsAsync<MongoCommandException>(
            () => real.FindOneAndUpdateAsync(
                Builders<BsonDocument>.Filter.Eq("_id", counter["_id"]) &
                    Builders<BsonDocument>.Filter.Eq("session_id", "another-session"),
                Builders<BsonDocument>.Update.Max("sequence", 3L),
                new FindOneAndUpdateOptions<BsonDocument, BsonDocument> { IsUpsert = true }));
        Assert.Equal(11000, duplicate.Code);
        Assert.Contains("index: _id_", duplicate.Message, StringComparison.Ordinal);
        return duplicate;
    }

    // $max, not $set, under concurrency: a writer that commits between the repair's read of the highest stored
    // sequence and its counter update must not be overtaken by a lowered counter (which would conflict the retry).
    [Fact]
    public async Task ARepairRacingAnotherWritersCommitDoesNotLowerTheCounter()
    {
        IMongoCollection<BsonDocument> real = _db.Collection(CollectionName);
        await using var other = new MongoDBChatHistoryProvider(real, Options());
        await other.EnsureIndexesAsync();
        await other.SaveMessagesAsync(new("s"), Batch(["a", "b", "c"]));
        await real.DeleteOneAsync(Kind("sequence"));
        int raced = 0;
        // Call 2 is the repair's non-transactional counter upsert (call 1 is the save's counter findAndModify, read from a
        // no-rule run's Calls): the other writer commits after the repair read the highest stored sequence, before it
        // updates the counter. The other writer uses the real collection, so its calls are not counted here.
        var injector = FaultInjector.Over(real).OnCall(
            "FindOneAndUpdateAsync",
            2,
            async args =>
            {
                Assert.IsNotAssignableFrom<IClientSessionHandle>(args[0]);
                Interlocked.Increment(ref raced);
                await other.SaveMessagesAsync(new("s"), Batch(["q"]));
            });
        await using var repairing = new MongoDBChatHistoryProvider(injector.Collection, Options());

        await repairing.SaveMessagesAsync(new("s"), Batch(["d"]));

        Assert.Equal(1, raced);
        Assert.Equal(
            [
                "FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync", "FindAsync",
                "FindAsync", "FindOneAndUpdateAsync",
                "FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync",
            ],
            injector.Calls);
        Assert.Equal(["a", "b", "c", "q", "d"], (await other.GetMessagesAsync(new("s"))).Select(m => m.MessageId));
        Assert.Equal(5L, (await real.Find(Kind("sequence")).SingleAsync())["sequence"].ToInt64());
    }

    // the repaired counter carries the session scope, so a clear deletes it and the next save starts at 1.
    [Fact]
    public async Task ARepairedCounterIsScopedSoClearResetsIt()
    {
        IMongoCollection<BsonDocument> real = _db.Collection(CollectionName);
        await using var provider = new MongoDBChatHistoryProvider(real, Options());
        var identity = new MongoDBSessionIdentity("s", "u", "t");
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync(identity, Batch(["a", "b"]));
        await real.DeleteOneAsync(Kind("sequence"));
        await provider.SaveMessagesAsync(identity, Batch(["c"]));   // repairs

        BsonDocument counter = await real.Find(Kind("sequence")).SingleAsync();
        Assert.Equal(3L, counter["sequence"].ToInt64());
        Assert.Equal("s", counter["session_id"].AsString);
        Assert.Equal("t", counter["tenant_id"].AsString);
        Assert.Equal("u", counter["user_id"].AsString);
        Assert.True(counter["scope_discriminator"].IsString);
        Assert.Equal(3, await provider.ClearMessagesAsync(identity));
        Assert.Equal(0, await real.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));

        await provider.SaveMessagesAsync(identity, Batch(["d"]));
        Assert.Equal(1L, (await real.Find(Kind("message")).SingleAsync())["sequence"].ToInt64());
    }

    // the repair's read of the highest stored sequence goes to the primary even when the collection prefers
    // secondaries (a lagging secondary would under-report it). Atlas Local is a direct connection, so this checks the
    // read preference on the wire, as G4 does for the pre-check.
    [Fact]
    public async Task TheRepairReadsThePrimaryWhenTheCollectionPrefersSecondaries()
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
        IMongoCollection<BsonDocument> primary = recording.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        await using var seed = new MongoDBChatHistoryProvider(primary, Options());
        await seed.EnsureIndexesAsync();
        await seed.SaveMessagesAsync(new("s"), Batch(["a"]));
        await primary.DeleteOneAsync(Kind("sequence"));
        await using var provider = new MongoDBChatHistoryProvider(
            primary.WithReadPreference(ReadPreference.Secondary), Options());
        lock (finds)
        {
            finds.Clear();
        }

        await provider.SaveMessagesAsync(new("s"), Batch(["b"]));

        // pre-check, post-duplicate re-read, repair's highest-sequence read, retry's pre-check
        Assert.Equal(4, finds.Count);
        Assert.Contains(finds, find => find.Contains("sort"));
        Assert.All(finds, find => Assert.NotEqual(
            "secondary",
            find.GetValue("$readPreference", new BsonDocument()).AsBsonDocument.GetValue("mode", "").AsString));
    }

    // id-less messages saved through the framework keep their position identities through the repaired path, and the
    // state keeps only the cursor once the repaired save commits.
    [Fact]
    public async Task FrameworkSaveOfIdlessMessagesThroughARepairCommitsAndKeepsOnlyTheCursor()
    {
        IMongoCollection<BsonDocument> real = _db.Collection(CollectionName);
        await using var provider = new MongoDBChatHistoryProvider(real, Options());
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync(new("s"), Batch(["a", "b"]));
        await real.DeleteOneAsync(Kind("sequence"));
        var session = new MongoDBChatHistoryTransactionEdgeCaseTests.EdgeCaseSession("s");

        await provider.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                new MongoDBChatHistoryTransactionEdgeCaseTests.EdgeCaseAgent(),
                session,
                [new ChatMessage(ChatRole.User, "q")],
                [new ChatMessage(ChatRole.Assistant, "r")]),
            default);

        // After the committed save only the cursor (lineage and next position) stays; no batch is pending.
        System.Text.Json.JsonElement state = session.StateBag.Serialize().GetProperty(provider.StateKeys.Single());
        Assert.Equal(2, session.StateBag.Count);
        Assert.Empty(state.GetProperty("batches").EnumerateObject());
        Assert.Equal(2L, state.GetProperty("next").GetInt64());
        string lineage = state.GetProperty("lineage").GetString()!;
        List<BsonDocument> stored = await real.Find(Kind("message"))
            .Sort(Builders<BsonDocument>.Sort.Ascending("sequence")).ToListAsync();
        Assert.Equal([1L, 2, 3, 4], stored.Select(d => d["sequence"].ToInt64()));
        Assert.Equal(
            [MongoDBChatHistoryProvider.PositionMessageId(lineage, 0), MongoDBChatHistoryProvider.PositionMessageId(lineage, 1)],
            stored.Skip(2).Select(d => d["stable_message_id"].AsString));
        Assert.Equal(["a", "b", null, null], (await provider.GetMessagesAsync(new("s"))).Select(m => m.MessageId));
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

    private static MongoDBChatHistoryProviderOptions Options() =>
        new()
        {
            ApplicationId = "integration-history",
            AgentId = "history-agent",
            MaxMessages = 100,
        };

    private static Task<long> CountAsync(IMongoCollection<BsonDocument> collection, string kind) =>
        collection.CountDocumentsAsync(Kind(kind));
}
