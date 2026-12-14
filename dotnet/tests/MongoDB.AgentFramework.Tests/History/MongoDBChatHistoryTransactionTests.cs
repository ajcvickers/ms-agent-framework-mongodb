using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryTransactionTests : IAsyncLifetime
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

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public async Task SaveUsesAConstantNumberOfRoundTrips(int count)
    {
        string database = NewDatabase(nameof(SaveUsesAConstantNumberOfRoundTrips));
        var recorder = new CommandRecorder { DatabaseName = database };
        using MongoClient recording = RecordingClients.Create(
            MongoTestEnvironment.Uri, recorder);
        IMongoCollection<BsonDocument> collection =
            recording.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        await using var provider = new MongoDBChatHistoryProvider(collection, Options("trips"));
        await provider.EnsureIndexesAsync();
        ChatMessage[] batch = Enumerable.Range(0, count)
            .Select(i => new ChatMessage(ChatRole.User, $"m{i}") { MessageId = $"m{i}" }).ToArray();
        recorder.Clear();

        await provider.SaveMessagesAsync("trips", batch);

        Assert.Equal(["find", "findAndModify", "insert", "commitTransaction"], recorder.Commands);

        // The pre-check reads the primary; the transaction commits with majority write concern and pins its read
        // concern, whatever the client or collection defaults are.
        IReadOnlyList<BsonDocument> documents = recorder.Documents;
        Assert.False(documents[0].Contains("$readPreference") &&
            documents[0]["$readPreference"]["mode"] != "primary");
        Assert.Equal("majority", documents[3]["writeConcern"]["w"].AsString);
        Assert.Equal("local", documents[1]["readConcern"]["level"].AsString);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentFirstWritersToANewSessionAllSucceed(bool identicalBatches)
    {
        IMongoCollection<BsonDocument> collection = NewCollection(nameof(ConcurrentFirstWritersToANewSessionAllSucceed));
        await using var setup = new MongoDBChatHistoryProvider(collection, Options("setup"));
        await setup.EnsureIndexesAsync();

        for (int round = 0; round < 25; round++)
        {
            string session = $"race-{round}";
            await using var first = new MongoDBChatHistoryProvider(collection, Options(session));
            await using var second = new MongoDBChatHistoryProvider(collection, Options(session));
            ChatMessage[] a = [new(ChatRole.User, "a") { MessageId = "a1" }, new(ChatRole.Assistant, "b") { MessageId = "a2" }];
            ChatMessage[] b = identicalBatches
                ? a
                : [new(ChatRole.User, "c") { MessageId = "b1" }, new(ChatRole.Assistant, "d") { MessageId = "b2" }];

            await Task.WhenAll(
                first.SaveMessagesAsync(session, a),
                second.SaveMessagesAsync(session, b));

            List<BsonDocument> stored = await collection
                .Find(Builders<BsonDocument>.Filter.Eq("session_id", session) &
                      Builders<BsonDocument>.Filter.Eq("_kind", "message"))
                .Sort(Builders<BsonDocument>.Sort.Ascending("sequence")).ToListAsync();
            long[] expected = identicalBatches ? [1, 2] : [1, 2, 3, 4];
            Assert.Equal(expected, stored.Select(d => d["sequence"].ToInt64()));
        }
    }

    [Fact]
    public async Task FailureAfterTheInsertRollsBackMessagesAndCounter()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(FailureAfterTheInsertRollsBackMessagesAndCounter));
        await using var setup = new MongoDBChatHistoryProvider(real, Options("atomic"));
        await setup.EnsureIndexesAsync();
        var failure = new MongoClientException("injected network failure");
        // The insert runs on the server inside the transaction, then the caller sees a failure.
        var injector = FaultInjector.Over(real).FailAfter("InsertManyAsync", 1, failure);
        await using var faulty = new MongoDBChatHistoryProvider(injector.Collection, Options("atomic"));
        ChatMessage[] batch = LosslessMessageFixtures.Create();

        MongoDBPersistenceException exception =
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => faulty.SaveMessagesAsync("atomic", batch));

        Assert.Same(failure, exception.InnerException);
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"], injector.Calls);
        Assert.Equal(0, await CountAsync(real, "message"));
        Assert.Equal(0, await CountAsync(real, "sequence"));
        Assert.Equal(0, await CountAsync(real, "reservation"));
        await using var retry = new MongoDBChatHistoryProvider(real, Options("atomic"));
        await retry.SaveMessagesAsync("atomic", batch);
        Assert.Equal(
            Enumerable.Range(1, batch.Length).Select(i => (long)i),
            (await real.Find(Builders<BsonDocument>.Filter.Eq("_kind", "message"))
                .Sort(Builders<BsonDocument>.Sort.Ascending("sequence")).ToListAsync())
                .Select(d => d["sequence"].ToInt64()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LostCommitReplyRetryConverges(bool explicitIds)
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(LostCommitReplyRetryConverges));
        await using var setup = new MongoDBChatHistoryProvider(real, Options("lost"));
        await setup.EnsureIndexesAsync();
        // The injector (no rules) only logs the calls under the lost commit reply.
        var injector = FaultInjector.Over(real);
        await using var provider = new MongoDBChatHistoryProvider(LostCommitReply.Wrap(injector.Collection), Options("lost"));
        ChatMessage[] batch = explicitIds
            ? [new(ChatRole.User, "a") { MessageId = "a" }, new(ChatRole.Assistant, "b") { MessageId = "b" }]
            : [new(ChatRole.User, "a"), new(ChatRole.Assistant, "b")];

        MongoDBPersistenceException lost =
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.SaveMessagesAsync("lost", batch));
        Assert.IsType<MongoConnectionException>(lost.InnerException);
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"], injector.Calls);
        Assert.Equal(2, await CountAsync(real, "message"));   // the commit applied

        await provider.SaveMessagesAsync("lost", batch);       // same instance, retry

        // The retry's pre-check finds the whole batch stored and writes nothing.
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync", "FindAsync"], injector.Calls);
        // Each message exists exactly once, at contiguous sequences, in batch order.
        List<BsonDocument> stored = await real.Find(Builders<BsonDocument>.Filter.Eq("_kind", "message"))
            .Sort(Builders<BsonDocument>.Sort.Ascending("sequence")).ToListAsync();
        Assert.Equal([1L, 2L], stored.Select(d => d["sequence"].ToInt64()));
        Assert.Equal(2, stored.Select(d => d["stable_message_id"].AsString).Distinct().Count());
        Assert.Equal(["a", "b"], (await provider.GetMessagesAsync("lost")).Select(m => m.Text));
        if (explicitIds)
        {
            Assert.Equal(["a", "b"], stored.Select(d => d["message_id"].AsString));
        }

        BsonDocument counter = await real.Find(Builders<BsonDocument>.Filter.Eq("_kind", "sequence")).SingleAsync();
        Assert.Equal(2L, counter["sequence"].ToInt64());
    }

    [Fact]
    public async Task OversizedMessageInABatchLeavesNothingBehind()
    {
        IMongoCollection<BsonDocument> collection = NewCollection(nameof(OversizedMessageInABatchLeavesNothingBehind));
        await using var provider = new MongoDBChatHistoryProvider(collection, Options("huge"));
        await provider.EnsureIndexesAsync();
        ChatMessage[] batch =
        [
            new(ChatRole.User, "small"),
            new(ChatRole.User, new string('a', 17 * 1024 * 1024)),
        ];

        // R-049 owns the exception type; this only pins that nothing is left behind.
        await Assert.ThrowsAnyAsync<Exception>(() => provider.SaveMessagesAsync("huge", batch));

        Assert.Equal(0, await collection.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
    }

    [Theory]
    [InlineData("before-insert")]
    [InlineData("after-insert")]
    public async Task CancelledSaveDoesNotBlockTheNextSave(string when)
    {
        string database = NewDatabase(nameof(CancelledSaveDoesNotBlockTheNextSave) + when);
        using MongoClient interruptedClient = RecordingClients.Unshared();
        IMongoCollection<BsonDocument> real = interruptedClient.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        await using var setup = new MongoDBChatHistoryProvider(real, Options("cancel"));
        await setup.EnsureIndexesAsync();
        using var cancellation = new CancellationTokenSource();
        // Cancel while the transaction holds the counter write: before the insert is sent, or after it ran and
        // before the commit. The driver then ends the transaction without telling the server, which keeps the counter
        // write until it reaps the transaction (60-90 s measured). The next save comes from a client that does NOT
        // share the cancelled client's server-session pool (another app instance): two MongoClients built from
        // identical settings share one cluster and pool in the driver, so the next save would reuse the stranded
        // session with a higher transaction number, which aborts it on the server and hides the problem.
        Func<Task> cancel = () =>
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        };
        var injector = when == "after-insert"
            ? FaultInjector.Over(real).OnCallCompleted("InsertManyAsync", 1, cancel)
            : FaultInjector.Over(real).OnCall("InsertManyAsync", 1, cancel);
        await using var cancelled = new MongoDBChatHistoryProvider(injector.Collection, Options("cancel"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cancelled.SaveMessagesAsync("cancel", [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }], cancellation.Token));
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"], injector.Calls);

        using MongoClient otherClient = RecordingClients.Unshared();
        IMongoCollection<BsonDocument> other = otherClient
            .GetDatabase(real.Database.DatabaseNamespace.DatabaseName)
            .GetCollection<BsonDocument>("chat_history");
        // Connect first so the deadline measures the wait for a stranded transaction (60 to 90 s), not client start-up.
        await other.Database.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1));
        await using var next = new MongoDBChatHistoryProvider(
            other, Options("cancel") with { PersistenceTimeout = TimeSpan.FromSeconds(20) });
        await next.SaveMessagesAsync("cancel", [new ChatMessage(ChatRole.User, "y") { MessageId = "y" }]);

        Assert.Contains("y", (await next.GetMessagesAsync("cancel")).Select(m => m.MessageId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledClearDoesNotBlockTheNextSaveOrClear(bool timeout)
    {
        string database = NewDatabase(nameof(CancelledClearDoesNotBlockTheNextSaveOrClear) + timeout);
        using MongoClient interruptedClient = RecordingClients.Unshared();
        IMongoCollection<BsonDocument> real = interruptedClient.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        await using var setup = new MongoDBChatHistoryProvider(real, Options("cancel"));
        await setup.EnsureIndexesAsync();
        await setup.SaveMessagesAsync("cancel", [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }]);
        using var cancellation = new CancellationTokenSource();
        // Cancel (or time out) after the counter delete ran inside the clear's transaction.
        var injector = FaultInjector.Over(real).OnCallCompleted(
            "DeleteOneAsync",
            1,
            async () =>
            {
                if (timeout)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1.5));
                }
                else
                {
                    cancellation.Cancel();
                }
            });
        await using var cancelled = new MongoDBChatHistoryProvider(
            injector.Collection, Options("cancel") with { PersistenceTimeout = timeout ? TimeSpan.FromSeconds(1) : null });

        Exception thrown = await Assert.ThrowsAnyAsync<Exception>(
            () => cancelled.ClearMessagesAsync("cancel", cancellation.Token));
        Assert.True(thrown is OperationCanceledException or MongoDBTimeoutException, thrown.ToString());
        Assert.Equal(["FindAsync", "DeleteOneAsync", "DeleteManyAsync"], injector.Calls);

        using MongoClient otherClient = RecordingClients.Unshared();
        IMongoCollection<BsonDocument> other = otherClient
            .GetDatabase(real.Database.DatabaseNamespace.DatabaseName)
            .GetCollection<BsonDocument>("chat_history");
        // Connect first so the deadline measures the wait for a stranded transaction (60 to 90 s), not client start-up.
        await other.Database.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1));
        await using var next = new MongoDBChatHistoryProvider(
            other, Options("cancel") with { PersistenceTimeout = TimeSpan.FromSeconds(20) });
        await next.SaveMessagesAsync("cancel", [new ChatMessage(ChatRole.User, "y") { MessageId = "y" }]);
        Assert.Equal(2, await next.ClearMessagesAsync("cancel"));
    }

    [Theory]
    [InlineData("available")]
    [InlineData("linearizable")]
    public async Task AClientDefaultReadConcernThatTransactionsRejectDoesNotBreakSaveOrClear(string level)
    {
        string database = NewDatabase(nameof(AClientDefaultReadConcernThatTransactionsRejectDoesNotBreakSaveOrClear));
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(MongoTestEnvironment.Uri);
        settings.ReadConcern = new ReadConcern(level == "available" ? ReadConcernLevel.Available : ReadConcernLevel.Linearizable);
        using var client = new MongoClient(settings);
        IMongoCollection<BsonDocument> collection = client.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        await using var provider = new MongoDBChatHistoryProvider(collection, Options("rc"));
        await provider.EnsureIndexesAsync();

        await provider.SaveMessagesAsync("rc", [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);

        Assert.Equal(1, await provider.ClearMessagesAsync("rc"));
    }

    [Fact]
    public async Task PartlyStoredBatchIsAConflict()
    {
        IMongoCollection<BsonDocument> collection = NewCollection(nameof(PartlyStoredBatchIsAConflict));
        await using var provider = new MongoDBChatHistoryProvider(collection, Options("partial"));
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync("partial", [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(
                "partial",
                [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }, new ChatMessage(ChatRole.User, "b") { MessageId = "b" }]));

        Assert.Contains("partly stored", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, await CountAsync(collection, "message"));
    }

    [Fact]
    public async Task ClearIsAtomic()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(ClearIsAtomic));
        await using var setup = new MongoDBChatHistoryProvider(real, Options("clear"));
        await setup.EnsureIndexesAsync();
        await setup.SaveMessagesAsync("clear", [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        // Fail after the counter delete has run inside the transaction.
        var failure = new MongoClientException("injected failure");
        var injector = FaultInjector.Over(real).FailAfter("DeleteOneAsync", 1, failure);
        await using var provider = new MongoDBChatHistoryProvider(injector.Collection, Options("clear"));

        MongoDBPersistenceException exception =
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.ClearMessagesAsync("clear"));

        Assert.Same(failure, exception.InnerException);
        Assert.Equal(["FindAsync", "DeleteOneAsync"], injector.Calls);
        Assert.Equal(1, await CountAsync(real, "message"));
        Assert.Equal(1, await CountAsync(real, "sequence"));
    }

    [Fact]
    public async Task ASaveCommittedWhileAClearIsInFlightIsNotStrandedAboveTheResetCounter()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(ASaveCommittedWhileAClearIsInFlightIsNotStrandedAboveTheResetCounter));
        await using var seed = new MongoDBChatHistoryProvider(real, Options("race"));
        await seed.EnsureIndexesAsync();
        await seed.SaveMessagesAsync("race", [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);

        // Hold the clear after its first delete (the counter delete, the transaction's first command), on its first
        // attempt only, while a save runs.
        var clearHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var injector = FaultInjector.Over(real).OnCallCompleted(
            "DeleteOneAsync",
            1,
            async () =>
            {
                clearHeld.SetResult();
                await release.Task;
            });
        await using var clearing = new MongoDBChatHistoryProvider(injector.Collection, Options("race"));
        Task<long> clear = clearing.ClearMessagesAsync("race");
        await HangGuard.WaitAsync(
            Task.WhenAny(clearHeld.Task, clear),
            "the clear to reach its held counter delete (DeleteOneAsync 1)");
        Assert.True(clearHeld.Task.IsCompleted, "the clear finished or failed before reaching the held counter delete");

        await using var saving = new MongoDBChatHistoryProvider(real, Options("race"));
        Task save = saving.SaveMessagesAsync("race", [new ChatMessage(ChatRole.User, "b") { MessageId = "b" }]);
        await Task.WhenAny(save, Task.Delay(500));
        release.SetResult();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(clear, save);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), $"clear and save took {elapsed.Elapsed}");

        // Whichever commits first, no stored message may sit above the counter.
        long counter = (await real.Find(Builders<BsonDocument>.Filter.Eq("_kind", "sequence"))
            .FirstOrDefaultAsync())?["sequence"].ToInt64() ?? 0;
        List<long> sequences = (await real.Find(Builders<BsonDocument>.Filter.Eq("_kind", "message")).ToListAsync())
            .Select(d => d["sequence"].ToInt64()).ToList();
        Assert.All(sequences, sequence => Assert.True(sequence <= counter, $"{sequence} above counter {counter}"));
        Assert.Equal(sequences.Count, (int)counter);
    }

    [Fact]
    public async Task ClearOfALargeSessionFinishesWhileSavesKeepCommitting()
    {
        IMongoCollection<BsonDocument> real = NewCollection(nameof(ClearOfALargeSessionFinishesWhileSavesKeepCommitting));
        await using var provider = new MongoDBChatHistoryProvider(real, Options("busy") with { MaxMessages = 10 });
        await provider.EnsureIndexesAsync();
        for (int start = 0; start < 40_000; start += 5_000)
        {
            await provider.SaveMessagesAsync(
                "busy",
                Enumerable.Range(start, 5_000).Select(i => new ChatMessage(ChatRole.User, $"m{i}") { MessageId = $"m{i}" }));
        }

        // A save commits every few milliseconds. If the clear deletes the messages before the counter, each of those
        // commits conflicts with its counter delete and restarts it; it never finishes.
        using var stop = new CancellationTokenSource();
        Task saver = Task.Run(async () =>
        {
            await using var writer = new MongoDBChatHistoryProvider(real, Options("busy"));
            while (!stop.IsCancellationRequested)
            {
                await writer.SaveMessagesAsync("busy", [new ChatMessage(ChatRole.User, "live")]);
                await Task.Delay(5);
            }
        });
        await using var clearing = new MongoDBChatHistoryProvider(
            real, Options("busy") with { PersistenceTimeout = TimeSpan.FromSeconds(15) });
        try
        {
            Assert.True(await clearing.ClearMessagesAsync("busy") >= 40_000);
        }
        finally
        {
            stop.Cancel();
            await saver;
        }
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("lowered")]
    public async Task ACounterBehindTheStoredMessagesIsRepairedAndTheSaveSucceeds(string damage)
    {
        IMongoCollection<BsonDocument> collection = NewCollection(nameof(ACounterBehindTheStoredMessagesIsRepairedAndTheSaveSucceeds) + damage);
        await using var provider = new MongoDBChatHistoryProvider(collection, Options("repair"));
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync(
            "repair",
            [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }, new ChatMessage(ChatRole.User, "b") { MessageId = "b" }, new ChatMessage(ChatRole.User, "c") { MessageId = "c" }]);
        FilterDefinition<BsonDocument> counter = Builders<BsonDocument>.Filter.Eq("_kind", "sequence");
        if (damage == "deleted")
        {
            await collection.DeleteOneAsync(counter);
        }
        else
        {
            await collection.UpdateOneAsync(counter, Builders<BsonDocument>.Update.Set("sequence", 1L));
        }

        await provider.SaveMessagesAsync(
            "repair",
            [new ChatMessage(ChatRole.User, "d") { MessageId = "d" }, new ChatMessage(ChatRole.User, "e") { MessageId = "e" }]);

        Assert.Equal(
            ["a", "b", "c", "d", "e"],
            (await provider.GetMessagesAsync("repair")).Select(m => m.MessageId));
        List<BsonDocument> stored = await collection.Find(Builders<BsonDocument>.Filter.Eq("_kind", "message"))
            .Sort(Builders<BsonDocument>.Sort.Ascending("sequence")).ToListAsync();
        Assert.Equal([1L, 2, 3, 4, 5], stored.Select(d => d["sequence"].ToInt64()));
        Assert.Equal(5L, (await collection.Find(counter).SingleAsync())["sequence"].ToInt64());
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
            Retention = TimeSpan.FromDays(1),
        };

    private static Task<long> CountAsync(IMongoCollection<BsonDocument> collection, string kind) =>
        collection.CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("_kind", kind));
}
