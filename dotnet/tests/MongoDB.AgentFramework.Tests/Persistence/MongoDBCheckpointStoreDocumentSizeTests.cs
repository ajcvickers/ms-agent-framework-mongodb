using Microsoft.Agents.AI.Workflows;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Globalization;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>
/// A checkpoint is stored as one document, which MongoDB limits to 16 MiB (R-049): the document is checked before the
/// converge read and the transaction, and an oversized checkpoint raises a <see cref="MongoDBPersistenceException"/>
/// that leaves nothing behind, not even the session's sequence counter.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
public sealed class MongoDBCheckpointStoreDocumentSizeTests : IAsyncLifetime
{
    private const string CollectionName = "checkpoints";
    private const int Limit = 16 * 1024 * 1024;

    // Both session IDs have the same length, so their checkpoints' envelopes have the same size.
    private const string ProbeSession = "probe";
    private const string LimitSession = "limit";

    private RealDatabase _db = null!;

    public async ValueTask InitializeAsync() =>
        _db = await RealDatabase.ForSharedTestAsync(GetType(), CollectionName);

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    public async Task ACheckpointOfExactly16MiBIsStoredAndOneByteMoreIsRejectedBeforeAnyServerCall()
    {
        // With an expiry and a parent, so every optional field holds a value.
        await CreateStore().CreateCheckpointAsync(ProbeSession, Payload(1), Parent(ProbeSession));

        // The size of a small checkpoint's document as the server stores it. The payload is a JSON string, so its
        // length is the text's plus the two quotes, and only the payload differs between it and the documents below.
        long smallSize = await StoredSizeAsync(ProbeSession);
        int atLimitText = checked(1 + (int)(Limit - smallSize));
        Assert.Equal(Limit, smallSize + JsonLength(atLimitText) - JsonLength(1));

        var recorder = new CommandRecorder { DatabaseName = _db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        var rejecting = FaultInjector.Over(recording.GetDatabase(_db.Name).GetCollection<BsonDocument>(CollectionName));

        MongoDBPersistenceException rejected = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => CreateStore(rejecting.Collection)
                .CreateCheckpointAsync(LimitSession, Payload(atLimitText + 1), Parent(LimitSession)).AsTask());

        // The message names the exact size and the limit, never the content, and the checkpoint was rejected by the check
        // before the transaction (exact to the byte), not by the driver.
        Assert.Contains((Limit + 1).ToString("N0", CultureInfo.InvariantCulture), rejected.Message, StringComparison.Ordinal);
        Assert.Contains(Limit.ToString("N0", CultureInfo.InvariantCulture), rejected.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("aaaa", rejected.Message, StringComparison.Ordinal);
        Assert.Null(rejected.InnerException);
        Assert.Empty(rejecting.Calls);
        Assert.Empty(recorder.Commands);   // no counter update, no transaction
        Assert.Empty(await SessionDocumentsAsync(LimitSession));   // no checkpoint and no sequence counter

        var injector = FaultInjector.Over(_db.Collection(CollectionName));
        await CreateStore(injector.Collection)
            .CreateCheckpointAsync(LimitSession, Payload(atLimitText), Parent(LimitSession));

        Assert.Equal(["FindOneAndUpdateAsync", "InsertOneAsync"], injector.Calls);
        BsonDocument counter = Assert.Single(
            await SessionDocumentsAsync(LimitSession), document => document["doc_type"] == "sequence_counter");
        Assert.Equal(1L, counter["sequence_value"].ToInt64());   // the rejected save moved no counter
        Assert.Equal(Limit, await StoredSizeAsync(LimitSession));
    }

    [Fact]
    public async Task ACheckpointTheDriverRejectsAsOversizedIsMappedAfterTheTransactionAborts()
    {
        // The hook alters the call's argument (allowed by the FaultInjector rule in AGENTS.md) to simulate a size
        // measurement slip, which the exact pre-check can't be made to produce: the document grows past the limit after
        // the check, just before the driver serializes the insert, and the real driver then rejects it with a
        // FormatException inside the transaction. Nothing fakes a success.
        var injector = FaultInjector.Over(_db.Collection(CollectionName)).OnCall(
            "InsertOneAsync",
            1,
            args =>
            {
                args.OfType<BsonDocument>().First()["padding"] = new BsonBinaryData(new byte[Limit], BsonBinarySubType.Binary);
                return Task.CompletedTask;
            });

        MongoDBPersistenceException rejected = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => CreateStore(injector.Collection).CreateCheckpointAsync(LimitSession, Payload(5)).AsTask());

        Assert.IsType<FormatException>(rejected.InnerException);
        Assert.Contains(Limit.ToString("N0", CultureInfo.InvariantCulture), rejected.Message, StringComparison.Ordinal);
        Assert.Equal(["FindOneAndUpdateAsync", "InsertOneAsync"], injector.Calls);
        Assert.Empty(await _db.DocumentsAsync(CollectionName));   // the aborted transaction took the counter with it
    }

    [Fact]
    public async Task AnotherFormatExceptionAtTheInsertIsNotReportedAsOversized()
    {
        var failure = new FormatException("injected: not a size failure");
        var injector = FaultInjector.Over(_db.Collection(CollectionName)).FailBefore("InsertOneAsync", 1, failure);

        FormatException thrown = await Assert.ThrowsAsync<FormatException>(
            () => CreateStore(injector.Collection).CreateCheckpointAsync(LimitSession, Payload(5)).AsTask());

        Assert.Same(failure, thrown);
        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    private static CheckpointInfo Parent(string sessionId) => new(sessionId, "checkpoint-0");

    private static JsonElement Payload(int textLength) => JsonSerializer.SerializeToElement(new string('a', textLength));

    private static int JsonLength(int textLength) => Payload(textLength).GetRawText().Length;

    private MongoDBCheckpointStore CreateStore(IMongoCollection<BsonDocument>? collection = null) =>
        new(
            collection ?? _db.Collection(CollectionName),
            new MongoDBCheckpointStoreOptions
            {
                WorkflowId = "workflow",
                Retention = TimeSpan.FromDays(1),
            });

    private async Task<long> StoredSizeAsync(string sessionId) =>
        (await _db.Collection(CollectionName).Aggregate()
            .Match(
                Builders<BsonDocument>.Filter.Eq("doc_type", "checkpoint") &
                Builders<BsonDocument>.Filter.Eq("session_id", sessionId))
            .Project(new BsonDocument { { "_id", 0 }, { "size", new BsonDocument("$bsonSize", "$$ROOT") } })
            .SingleAsync())["size"].ToInt64();

    private async Task<List<BsonDocument>> SessionDocumentsAsync(string sessionId) =>
        await _db.Collection(CollectionName).Find(Builders<BsonDocument>.Filter.Eq("session_id", sessionId))
            .Project(Builders<BsonDocument>.Projection.Exclude("checkpoint"))
            .ToListAsync();
}
