using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// A clear deletes the session's messages in bounded batches outside a transaction, then removes the counter and
/// the remainder in one small transaction, so a very large session never outlives the server's transaction limits.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryBatchedClearUnitTests : HistoryRealServerTestBase
{
    [Fact(Timeout = BatchedClear.TestTimeout)]
    public async Task AClearOfSeveralBatchesDeletesInBatchesThenInOneSmallTransaction()
    {
        await PrepareAsync();
        await SeedAsync(TwoBatchesAndFive);
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        // Identity replacements: each records the real result of one delete (two batches, then the transaction's
        // message delete).
        long[] deleted = new long[3];
        var injector = FaultInjector.Over(RecordingCollection(recording));
        for (int nth = 1; nth <= deleted.Length; nth++)
        {
            int slot = nth - 1;
            injector.ReplaceResult<DeleteResult>("DeleteManyAsync", nth, result =>
            {
                deleted[slot] = result.DeletedCount;
                return result;
            });
        }

        MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        long cleared = await provider.ClearMessagesAsync(new("session"));

        Assert.Equal(TwoBatchesAndFive, cleared);
        Assert.Empty(await AllDocumentsAsync());
        // Batch read, the support check, a batch, the next batch read and batch, the read that finds less than a batch,
        // then the transaction: counter, messages. Nothing for legacy reservations.
        Assert.Equal(
            [
                "FindAsync", "FindAsync", "DeleteManyAsync", "FindAsync", "DeleteManyAsync", "FindAsync",
                "DeleteOneAsync", "DeleteManyAsync",
            ],
            injector.Calls);
        Assert.False(SentReservationQuery(recorder));
        // One read-only transaction proves transactions are supported before anything is deleted; one removes the rest.
        Assert.Equal(2, Transactions(recorder));
        Assert.Equal(2, Count(recorder, "commitTransaction"));
        Assert.Equal(0, Count(recorder, "abortTransaction"));
        Assert.Equal(2, NonTransactionalDeletes(recorder));
        Assert.Equal(
            [MongoDBChatHistoryProvider.ClearBatchSize, MongoDBChatHistoryProvider.ClearBatchSize, 5L],
            deleted);
    }

    [Fact(Timeout = BatchedClear.TestTimeout)]
    public async Task AClearOfOneBatchOrLessUsesOnlyTheTransaction()
    {
        await PrepareAsync();
        await SeedAsync(1);
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        var injector = FaultInjector.Over(RecordingCollection(recording));
        MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        long cleared = await provider.ClearMessagesAsync(new("session"));

        Assert.Equal(1, cleared);
        Assert.Empty(await AllDocumentsAsync());
        // No support check and no batch: the read finds less than a batch, then the one transaction (counter, messages;
        // nothing for legacy reservations).
        Assert.Equal(["FindAsync", "DeleteOneAsync", "DeleteManyAsync"], injector.Calls);
        Assert.Equal(1, Transactions(recorder));
        Assert.Equal(0, NonTransactionalDeletes(recorder));
        Assert.Equal(2, Count(recorder, "delete"));
        Assert.False(SentReservationQuery(recorder));
    }

    [Fact(Timeout = BatchedClear.TestTimeout)]
    public async Task AClearThatFailsBetweenBatchesIsRetriedToCompletion()
    {
        await PrepareAsync();
        await SeedAsync(TwoBatchesAndFive);
        using var cancellation = new CancellationTokenSource();
        // The first batch delete has completed on the server; the cancel lands before the next batch is read.
        var injector = FaultInjector.Over(Collection).OnCallCompleted("DeleteManyAsync", 1, () =>
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        });
        MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.ClearMessagesAsync(new("session"), cancellation.Token));

        Assert.Equal(["FindAsync", "FindAsync", "DeleteManyAsync"], injector.Calls);
        // One batch went and the counter is intact, so the session still works and a retry finishes the job.
        Assert.Equal(TwoBatchesAndFive, (await CounterAsync())["sequence"].ToInt64());
        Assert.Equal(TwoBatchesAndFive - MongoDBChatHistoryProvider.ClearBatchSize, (await MessageDocumentsAsync()).Count);
        long cleared = await provider.ClearMessagesAsync(new("session"));
        Assert.Equal(TwoBatchesAndFive - MongoDBChatHistoryProvider.ClearBatchSize, cleared);
        Assert.Empty(await AllDocumentsAsync());
    }

    [Fact(Timeout = BatchedClear.TestTimeout)]
    public async Task AClearThatStopsAfterABatchLeavesTheNewestMessagesNotAHistoryWithHoles()
    {
        await PrepareAsync();
        // Message ids are random in practice, so neither the order the server walks an id index nor the insertion
        // order is the sequence order.
        await SeedAsync(TwoBatchesAndFive, new Random(7));
        using var cancellation = new CancellationTokenSource();
        var injector = FaultInjector.Over(Collection).OnCallCompleted("DeleteManyAsync", 1, () =>
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        });
        MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.ClearMessagesAsync(new("session"), cancellation.Token));

        Assert.Equal(["FindAsync", "FindAsync", "DeleteManyAsync"], injector.Calls);
        long[] remaining = (await MessageDocumentsAsync())
            .Select(static document => document["sequence"].ToInt64())
            .ToArray();
        Assert.Equal(TwoBatchesAndFive - MongoDBChatHistoryProvider.ClearBatchSize, remaining.Length);
        // MessageDocumentsAsync sorts by sequence; a contiguous suffix starts right after the first batch. That the
        // provider's batches take the lowest sequences first (so a dropped Sort is caught here) depends on which index
        // the planner walks for the batch query.
        Assert.Equal(MongoDBChatHistoryProvider.ClearBatchSize + 1L, remaining[0]);
        Assert.Equal(TwoBatchesAndFive, remaining[^1]);
    }

    [Fact(Timeout = BatchedClear.TestTimeout)]
    public async Task AMessageDocumentWithANonStringIdDoesNotStopTheClear()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        BsonDocument foreign = Assert.Single(await MessageDocumentsAsync()).DeepClone().AsBsonDocument;
        foreign["_id"] = 12345;
        foreign["stable_message_id"] = "foreign";
        foreign["sequence"] = 2L;
        await Collection.InsertOneAsync(foreign);
        // A full batch more after it, so the foreign document is in the first batch the clear reads by _id (a
        // two-message session would go straight to the transaction, which deletes by filter).
        List<BsonDocument> copies = LargeHistory.Copies(foreign, MongoDBChatHistoryProvider.ClearBatchSize + 2);
        copies.RemoveAt(0);
        await LargeHistory.InsertAsync(Collection, copies);

        long cleared = await provider.ClearMessagesAsync(new("session"));

        Assert.Equal(MongoDBChatHistoryProvider.ClearBatchSize + 2L, cleared);
        Assert.Empty(await AllDocumentsAsync());
    }

    [Fact(Timeout = BatchedClear.TestTimeout)]
    public async Task ADeploymentWithoutTransactionsFailsALargeClearBeforeAnythingIsDeleted()
    {
        Assert.SkipWhen(
            MongoTestEnvironment.IsExternalDeployment,
            "R-057: a standalone mongod can't be created when MONGODB_URI points at an existing deployment");
        // A standalone can't save (saves need transactions), so the history an earlier build left there is copied from
        // one the provider wrote on Atlas Local.
        await PrepareAsync();
        await SeedAsync(1);
        List<BsonDocument> written = await AllDocumentsAsync();
        BsonDocument message = Assert.Single(written, static document => document["_kind"] == "message");
        BsonDocument counter = Assert.Single(written, static document => document["_kind"] == "sequence");
        counter["sequence"] = (long)TwoBatchesAndFive;
        using var client = new MongoClient(await StandaloneMongoFixture.GetUriAsync());
        string databaseName = MongoTestEnvironment.CreateDatabaseName("history_standalone_clear");
        IMongoCollection<BsonDocument> standalone =
            client.GetDatabase(databaseName).GetCollection<BsonDocument>(CollectionName);
        try
        {
            {
                MongoDBChatHistoryProvider setup = CreateProvider(standalone);
                await setup.EnsureIndexesAsync();
            }

            await LargeHistory.InsertAsync(standalone, [counter, message, .. LargeHistory.Copies(message, TwoBatchesAndFive)]);
            var injector = FaultInjector.Over(standalone);
            MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

            MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
                () => provider.ClearMessagesAsync(new("session")));

            // The first batch read has connected, so the driver refuses the support check's transaction itself.
            Assert.IsType<NotSupportedException>(exception.InnerException);
            Assert.Equal(["FindAsync"], injector.Calls);
            Assert.Equal(TwoBatchesAndFive + 1, await standalone.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        }
        finally
        {
            await client.DropDatabaseAsync(databaseName);
        }
    }

    // Saves one message through the provider, then copies it to sequences 2..total and raises the counter to match.
    private async Task SeedAsync(int total, Random? random = null)
    {
        {
            MongoDBChatHistoryProvider setup = CreateProvider();
            await setup.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        }

        await LargeHistory.SeedAsync(Collection, total, random);
    }

    private async Task<BsonDocument> CounterAsync() =>
        Assert.Single(await AllDocumentsAsync(), static document => document["_kind"] == "sequence");

}

[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryBatchedClearIntegrationTests : HistoryRealServerTestBase
{
    [Fact(Timeout = BatchedClear.TestTimeout)]
    public async Task AClearOfSeveralBatchesLeavesNothingAndTheSessionStartsAgainAtOne()
    {
        await PrepareAsync();
        await SeedAsync(TwoBatchesAndFive);
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        MongoDBChatHistoryProvider provider = CreateProvider(RecordingCollection(recording));

        long cleared = await provider.ClearMessagesAsync(new("session"));

        Assert.Equal(TwoBatchesAndFive, cleared);
        Assert.Empty(await AllDocumentsAsync());
        // A support check (read-only transaction), two batch deletes, then the final transaction's counter and message
        // deletes; nothing for legacy reservations.
        Assert.Equal(4, Count(recorder, "delete"));
        Assert.Equal(2, Count(recorder, "commitTransaction"));
        Assert.False(SentReservationQuery(recorder));

        await provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "again") { MessageId = "again" }]);
        BsonDocument stored = Assert.Single(await MessageDocumentsAsync());
        Assert.Equal(1L, stored["sequence"].AsInt64);
    }

    private async Task SeedAsync(int total)
    {
        {
            MongoDBChatHistoryProvider setup = CreateProvider();
            await setup.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        }

        await LargeHistory.SeedAsync(Collection, total);
    }
}

internal static class BatchedClear
{
    /// <summary>
    /// The tests store and delete tens of thousands of messages. That takes seconds, and once took over a minute on a CI
    /// runner that had several servers to run (R-071).
    /// </summary>
    public const int TestTimeout = 180_000;
}
