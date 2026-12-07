using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// A clear deletes the session's messages in bounded batches outside a transaction, then removes the counter and
/// the remainder in one small transaction, so a very large session never outlives the server's transaction limits.
/// </summary>
public sealed class MongoDBChatHistoryBatchedClearUnitTests
{
    [Fact(Timeout = 60_000)]
    public async Task AClearOfSeveralBatchesDeletesInBatchesThenInOneSmallTransaction()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        int total = (MongoDBChatHistoryProvider.ClearBatchSize * 2) + 5;
        Seed(state, total);
        int attemptsBefore = state.TransactionAttempts;

        long cleared = await provider.ClearMessagesAsync("session");

        Assert.Equal(total, cleared);
        Assert.Empty(state.Documents);
        // One read-only transaction proves transactions are supported before anything is deleted; one removes the rest.
        Assert.Equal(attemptsBefore + 2, state.TransactionAttempts);
        Assert.Equal(2, state.DeleteManyCalls.Count(static call => !call.InTransaction));
        Assert.All(
            state.DeleteManyCalls.Where(static call => !call.InTransaction),
            static call => Assert.Equal(MongoDBChatHistoryProvider.ClearBatchSize, call.Deleted));
        Assert.All(
            state.DeleteManyCalls.Where(static call => call.InTransaction),
            static call => Assert.True(call.Deleted <= 5, "the transaction removes only the remainder"));
    }

    [Fact(Timeout = 60_000)]
    public async Task AClearOfOneBatchOrLessUsesOnlyTheTransaction()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);

        long cleared = await provider.ClearMessagesAsync("session");

        Assert.Equal(1, cleared);
        Assert.DoesNotContain(state.DeleteManyCalls, static call => !call.InTransaction);
    }

    [Fact(Timeout = 60_000)]
    public async Task AClearThatFailsBetweenBatchesIsRetriedToCompletion()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        int total = (MongoDBChatHistoryProvider.ClearBatchSize * 2) + 5;
        Seed(state, total);
        using var cancellation = new CancellationTokenSource();
        state.AfterNonTransactionalDelete = _ => cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.ClearMessagesAsync("session", cancellation.Token));

        // One batch went and the counter is intact, so the session still works and a retry finishes the job.
        Assert.Contains(state.Documents, static document => document["_kind"] == "sequence");
        state.AfterNonTransactionalDelete = null;
        long cleared = await provider.ClearMessagesAsync("session");
        Assert.Equal(total - MongoDBChatHistoryProvider.ClearBatchSize, cleared);
        Assert.Empty(state.Documents);
    }

    [Fact(Timeout = 60_000)]
    public async Task AClearThatStopsAfterABatchLeavesTheNewestMessagesNotAHistoryWithHoles()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        int total = (MongoDBChatHistoryProvider.ClearBatchSize * 2) + 5;
        Seed(state, total);
        // Message ids are random in practice, so the order the server walks an id index is not the sequence order.
        var random = new Random(7);
        BsonDocument[] shuffled = state.Documents.OrderBy(_ => random.Next()).ToArray();
        state.Documents.Clear();
        state.Documents.AddRange(shuffled);
        using var cancellation = new CancellationTokenSource();
        state.AfterNonTransactionalDelete = _ => cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.ClearMessagesAsync("session", cancellation.Token));

        long[] remaining = state.Documents
            .Where(static document => document["_kind"] == "message")
            .Select(static document => document["sequence"].ToInt64())
            .Order()
            .ToArray();
        Assert.Equal(total - MongoDBChatHistoryProvider.ClearBatchSize, remaining.Length);
        Assert.Equal(MongoDBChatHistoryProvider.ClearBatchSize + 1L, remaining[0]);
        Assert.Equal(total, remaining[^1]);
    }

    [Fact(Timeout = 60_000)]
    public async Task AMessageDocumentWithANonStringIdDoesNotStopTheClear()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        BsonDocument foreign = state.Documents.Single(static document => document["_kind"] == "message")
            .DeepClone().AsBsonDocument;
        foreign["_id"] = 12345;
        foreign["stable_message_id"] = "foreign";
        foreign["sequence"] = 2L;
        state.Documents.Add(foreign);

        long cleared = await provider.ClearMessagesAsync("session");

        Assert.Equal(2, cleared);
        Assert.Empty(state.Documents);
    }

    [Fact(Timeout = 60_000)]
    public async Task ADeploymentWithoutTransactionsFailsALargeClearBeforeAnythingIsDeleted()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);
        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        Seed(state, (MongoDBChatHistoryProvider.ClearBatchSize * 2) + 5);
        int documents = state.Documents.Count;
        state.TransactionsUnsupportedException = new NotSupportedException("Standalone servers do not support transactions.");

        await Assert.ThrowsAsync<MongoDBCapabilityException>(() => provider.ClearMessagesAsync("session"));

        Assert.Equal(documents, state.Documents.Count);
        Assert.Empty(state.DeleteManyCalls);
    }

    private static void Seed(HistoryCollectionState state, int total)
    {
        BsonDocument template = state.Documents.Single(static document => document["_kind"] == "message");
        for (int index = 1; index < total; index++)
        {
            BsonDocument clone = template.DeepClone().AsBsonDocument;
            clone["_id"] = $"seeded-{index}";
            clone["sequence"] = index + 1L;
            state.Documents.Add(clone);
        }
    }

    private static MongoDBChatHistoryProvider CreateProvider(HistoryCollectionState state) =>
        new(HistoryCollectionProxy.Create(state), new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "app",
            AgentId = "agent",
            SessionId = "session",
        });
}

public sealed class MongoDBChatHistoryBatchedClearIntegrationTests : IAsyncLifetime
{
    private string? _database;
    private MongoClient? _admin;

    public async ValueTask InitializeAsync()
    {
        await AtlasLocalFixture.EnsureStartedAsync();
        _admin = new MongoClient(MongoTestEnvironment.Uri);
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null)
        {
            await _admin!.DropDatabaseAsync(_database);
        }

        _admin?.Dispose();
    }

    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task AClearOfSeveralBatchesLeavesNothingAndTheSessionStartsAgainAtOne()
    {
        _database = MongoTestEnvironment.CreateDatabaseName("batchclear");
        var recorder = new CommandRecorder { DatabaseName = _database };
        using MongoClient client = TransactionTestInfrastructure.CreateRecordingClient(
            MongoTestEnvironment.Uri, recorder);
        IMongoCollection<BsonDocument> collection =
            client.GetDatabase(_database).GetCollection<BsonDocument>("chat_history");
        await using var provider = new MongoDBChatHistoryProvider(collection, Options());
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync("s", [new ChatMessage(ChatRole.User, "seed") { MessageId = "seed" }]);
        BsonDocument template = await collection.Find(new BsonDocument("_kind", "message")).SingleAsync();
        int total = (MongoDBChatHistoryProvider.ClearBatchSize * 2) + 5;
        var clones = new List<BsonDocument>(total);
        for (int index = 1; index < total; index++)
        {
            BsonDocument clone = template.DeepClone().AsBsonDocument;
            clone["_id"] = $"seeded-{index}";
            clone["stable_message_id"] = $"seeded-{index}";
            clone["sequence"] = index + 1L;
            clones.Add(clone);
        }

        await collection.InsertManyAsync(clones);
        await collection.UpdateOneAsync(
            new BsonDocument("_kind", "sequence"),
            Builders<BsonDocument>.Update.Set("sequence", (long)total));
        recorder.Clear();

        long cleared = await provider.ClearMessagesAsync("s");

        Assert.Equal(total, cleared);
        Assert.Equal(0, await collection.CountDocumentsAsync(new BsonDocument()));
        // A support check (read-only transaction), two batch deletes, then the final transaction's counter, message and
        // reservation deletes.
        Assert.Equal(5, recorder.Commands.Count(static command => command == "delete"));
        Assert.Equal(2, recorder.Commands.Count(static command => command == "commitTransaction"));

        await provider.SaveMessagesAsync("s", [new ChatMessage(ChatRole.User, "again") { MessageId = "again" }]);
        BsonDocument stored = await collection.Find(new BsonDocument("_kind", "message")).SingleAsync();
        Assert.Equal(1L, stored["sequence"].ToInt64());
    }

    private static MongoDBChatHistoryProviderOptions Options() =>
        new() { ApplicationId = "batchclear", AgentId = "agent", SessionId = "s" };
}
