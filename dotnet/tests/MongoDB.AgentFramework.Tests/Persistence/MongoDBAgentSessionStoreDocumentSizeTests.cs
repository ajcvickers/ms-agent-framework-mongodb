using Microsoft.Agents.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Globalization;
using System.Text;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>
/// A session snapshot is stored as one document, which MongoDB limits to 16 MiB (R-049). Both writes, the create
/// (an insert) and the set (an update or upsert, limited by the document it results in), check the document before any
/// server call and raise a <see cref="MongoDBPersistenceException"/> that leaves the stored snapshot unchanged.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
public sealed class MongoDBAgentSessionStoreDocumentSizeTests : IAsyncLifetime
{
    private const string CollectionName = "sessions";
    private const int Limit = 16 * 1024 * 1024;

    // Both session IDs have the same length, so their documents' envelopes have the same size.
    private const string ProbeSession = "probe-1";
    private const string LimitSession = "limit-1";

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

    [Theory]
    [InlineData("create")]
    [InlineData("upsert")]
    [InlineData("update")]
    public async Task ASnapshotOfExactly16MiBIsStoredAndOneByteMoreIsRejected(string write)
    {
        // The create stores no expiry (a null expires_at); the sets store one (a date).
        TimeSpan? expiration = write == "create" ? null : TimeSpan.FromDays(1);
        var agent = new FakeSessionAgent();
        MongoDBAgentSessionStore plain = CreateStore(expiration);

        // The size of a small snapshot's document as the server stores it. Only the JSON payload differs between it and
        // the documents below, by exactly the difference in text length.
        await plain.CreateAsync(new(ProbeSession), Snapshot("a"), agent);
        long smallSize = await StoredSizeAsync(ProbeSession);
        int atLimitText = checked(1 + (int)(Limit - smallSize));
        Assert.Equal(Limit, smallSize + JsonLength(atLimitText) - JsonLength(1));
        if (write == "update")
        {
            await plain.CreateAsync(new(LimitSession), Snapshot("a"), agent);
        }

        byte[]? before = await StoredBytesAsync(LimitSession);
        var injector = FaultInjector.Over(_db.Collection(CollectionName));
        MongoDBAgentSessionStore store = CreateStore(expiration, injector.Collection);

        MongoDBPersistenceException rejected = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => WriteAsync(store, write, Snapshot(new string('a', atLimitText + 1))));

        // The message names the exact size and the limit, never the content, and the snapshot was rejected by the check
        // before the write (exact to the byte), not by the driver or the server.
        Assert.Contains((Limit + 1).ToString("N0", CultureInfo.InvariantCulture), rejected.Message, StringComparison.Ordinal);
        Assert.Contains(Limit.ToString("N0", CultureInfo.InvariantCulture), rejected.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("aaaa", rejected.Message, StringComparison.Ordinal);
        Assert.Null(rejected.InnerException);
        Assert.Empty(injector.Calls);
        Assert.Equal(before, await StoredBytesAsync(LimitSession));

        MongoDBAgentSessionRecord stored = await WriteAsync(store, write, Snapshot(new string('a', atLimitText)));

        Assert.Equal([write == "create" ? "InsertOneAsync" : "FindOneAndUpdateAsync"], injector.Calls);
        Assert.StartsWith(write == "update" ? "2." : "1.", stored.Version, StringComparison.Ordinal);
        Assert.Equal(Limit, await StoredSizeAsync(LimitSession));
    }

    // Without the check, a set's command is sent whatever its size (the driver doesn't refuse it), and the server's
    // answer depends on the command's size: up to 32 MiB + 64 KiB it refuses the document the set would result in
    // (BSONObjectTooLarge, "Document to upsert is larger than 16777216"; the one-byte-over cases above), up to 48,000,000
    // bytes it refuses the command (BSONObjectTooLarge, "Size N exceeds maximum 33619968"), and above that it closes the
    // connection (a MongoConnectionException, after the driver has sent the command twice: a retryable write). The rows
    // cover the first band far over the limit (update) and the second (upsert); the third needs a command over 48 MB and
    // goes through the same check, so it is left out to save memory.
    [Theory]
    [InlineData("upsert", 17 * 1024 * 1024)]
    [InlineData("update", 1024 * 1024)]
    public async Task ASetFarOverTheLimitIsRejectedBeforeAnyServerCall(string write, int overBy)
    {
        var agent = new FakeSessionAgent();
        if (write == "update")
        {
            await CreateStore().CreateAsync(new(LimitSession), Snapshot("a"), agent);
        }

        byte[]? before = await StoredBytesAsync(LimitSession);
        var injector = FaultInjector.Over(_db.Collection(CollectionName));
        MongoDBAgentSessionStore store = CreateStore(collection: injector.Collection);

        MongoDBPersistenceException rejected = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => WriteAsync(store, write, Snapshot(new string('a', Limit + overBy))));

        Assert.Contains(Limit.ToString("N0", CultureInfo.InvariantCulture), rejected.Message, StringComparison.Ordinal);
        Assert.Null(rejected.InnerException);
        Assert.Empty(injector.Calls);
        Assert.Equal(before, await StoredBytesAsync(LimitSession));
    }

    [Fact]
    public async Task ASetWhoseResultingDocumentTheServerRefusesIsAPersistenceExceptionAndChangesNothing()
    {
        var agent = new FakeSessionAgent();
        MongoDBAgentSessionStore store = CreateStore();
        MongoDBAgentSessionRecord created = await store.CreateAsync(new(LimitSession), Snapshot("a"), agent);

        // A field this store doesn't write (added by hand, or by another version): the stored document is 1 MiB larger
        // than the store's own shape, so a snapshot that fits that shape passes the check and results in a document the
        // server refuses. The store measured a document that fits, so it doesn't report a size it can't know.
        UpdateResult added = await _db.Collection(CollectionName).UpdateOneAsync(
            FilterDefinition<BsonDocument>.Empty,
            Builders<BsonDocument>.Update.Set("extra", new BsonBinaryData(new byte[1024 * 1024], BsonBinarySubType.Binary)));
        Assert.Equal(1, added.ModifiedCount);
        byte[]? before = await StoredBytesAsync(LimitSession);

        MongoDBPersistenceException rejected = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => store.SetAsync(new(LimitSession), Snapshot(new string('a', Limit - (512 * 1024))), agent, expectedVersion: created.Version));

        MongoCommandException refused = Assert.IsAssignableFrom<MongoCommandException>(rejected.InnerException);
        Assert.Equal("BSONObjectTooLarge", refused.CodeName);
        Assert.Contains("Resulting document after update is larger than 16777216", refused.Message, StringComparison.Ordinal);
        Assert.Equal("MongoDB Session Store persistence failed.", rejected.Message);
        Assert.Equal(before, await StoredBytesAsync(LimitSession));
    }

    [Fact]
    public async Task ACreateTheDriverRejectsAsOversizedIsMappedWithTheDriversFailure()
    {
        // The hook alters the call's argument (allowed by the FaultInjector rule in AGENTS.md) to simulate a size
        // measurement slip, which the exact pre-check can't be made to produce: the document grows past the limit after
        // the check, just before the driver serializes the insert, and the real driver then rejects it with a
        // FormatException. Nothing fakes a success.
        var injector = FaultInjector.Over(_db.Collection(CollectionName)).OnCall(
            "InsertOneAsync",
            1,
            args =>
            {
                args.OfType<BsonDocument>().First()["padding"] = new BsonBinaryData(new byte[Limit], BsonBinarySubType.Binary);
                return Task.CompletedTask;
            });
        MongoDBAgentSessionStore store = CreateStore(collection: injector.Collection);

        MongoDBPersistenceException rejected = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => store.CreateAsync(new(LimitSession), Snapshot("small"), new FakeSessionAgent()));

        Assert.IsType<FormatException>(rejected.InnerException);
        Assert.Contains(Limit.ToString("N0", CultureInfo.InvariantCulture), rejected.Message, StringComparison.Ordinal);
        Assert.Equal(["InsertOneAsync"], injector.Calls);
        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    [Theory]
    [InlineData("create", "InsertOneAsync")]
    [InlineData("upsert", "FindOneAndUpdateAsync")]
    public async Task AnotherFormatExceptionAtAWriteIsNotReportedAsOversized(string write, string method)
    {
        var failure = new FormatException("injected: not a size failure");
        var injector = FaultInjector.Over(_db.Collection(CollectionName)).FailBefore(method, 1, failure);
        MongoDBAgentSessionStore store = CreateStore(collection: injector.Collection);

        FormatException thrown = await Assert.ThrowsAsync<FormatException>(
            () => WriteAsync(store, write, Snapshot("small")));

        Assert.Same(failure, thrown);
        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    private async Task<MongoDBAgentSessionRecord> WriteAsync(MongoDBAgentSessionStore store, string write, AgentSession snapshot) =>
        await (write switch
        {
            "create" => store.CreateAsync(new(LimitSession), snapshot, new FakeSessionAgent()),
            "upsert" => store.SetAsync(new(LimitSession), snapshot, new FakeSessionAgent()),
            "update" => store.SetAsync(
                new(LimitSession), snapshot, new FakeSessionAgent(), expectedVersion: await CurrentVersionAsync()),
            _ => throw new ArgumentOutOfRangeException(nameof(write), write, "Unknown write."),
        });

    // Read from the collection itself, past the store under test and its injector.
    private async Task<string> CurrentVersionAsync()
    {
        BsonDocument stored = await _db.Collection(CollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("session_id", LimitSession))
            .SingleAsync();
        return $"{stored["version"].ToInt64()}.{stored["save_id"].AsString}";
    }

    private static TestSession Snapshot(string text)
    {
        var bag = new AgentSessionStateBag();
        bag.SetValue("text", text);
        return new TestSession(bag);
    }

    // The length of the JSON the store keeps for a snapshot of text of this length (a plain ASCII letter needs no escape).
    private static int JsonLength(int textLength) =>
        Encoding.UTF8.GetByteCount(Snapshot(new string('a', textLength)).StateBag.Serialize().GetRawText());

    private MongoDBAgentSessionStore CreateStore(
        TimeSpan? defaultExpiration = null,
        IMongoCollection<BsonDocument>? collection = null) =>
        new(
            collection ?? _db.Collection(CollectionName),
            new MongoDBAgentSessionStoreOptions
            {
                ApplicationId = "app",
                AgentId = "agent",
                Retention = defaultExpiration,
            });

    private async Task<long> StoredSizeAsync(string sessionId) =>
        (await _db.Collection(CollectionName).Aggregate()
            .Match(Builders<BsonDocument>.Filter.Eq("session_id", sessionId))
            .Project(new BsonDocument { { "_id", 0 }, { "size", new BsonDocument("$bsonSize", "$$ROOT") } })
            .SingleAsync())["size"].ToInt64();

    /// <summary>The stored session's BSON bytes (<see langword="null"/> when there is none), to prove a rejected write left it untouched.</summary>
    private async Task<byte[]?> StoredBytesAsync(string sessionId) =>
        (await _db.Collection(CollectionName).Find(Builders<BsonDocument>.Filter.Eq("session_id", sessionId))
            .SingleOrDefaultAsync())?.ToBson();
}
