using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.Persistence;

[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
public sealed class MongoDBCheckpointStoreBehaviorTests : IAsyncLifetime
{
    private const string CollectionName = "checkpoints";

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
    public async Task SaveThenLoadRoundTripsThePayloadExactlyIncludingUnusualNumericLiterals()
    {
        var store = CreateStore();
        JsonElement payload = JsonDocument.Parse(
            """
            {"kind":"pending_approval","bigInt":9007199254740993,"trailingZero":1.50000,"nested":{"a":[1,2,null]}}
            """).RootElement;

        CheckpointInfo created = await SaveAsync(store, "session-1", payload);

        BsonDocument stored = Assert.Single(await CheckpointDocumentsAsync());
        Assert.Equal(1L, stored["sequence"].ToInt64());
        Assert.Equal(MongoDBCheckpointStore.SchemaVersion, stored["schema_version"].AsInt32);

        // Stored as a document people can read.
        Assert.Equal("pending_approval", stored["checkpoint"]["kind"].AsString);
        Assert.Equal(9007199254740993L, stored["checkpoint"]["bigInt"].AsInt64);

        // The framework's JSON must round-trip exactly, including a bigint beyond double precision and a decimal's
        // trailing zeros: it is opaque, framework-internal state such as pending-approval/resumption data.
        JsonElement loaded = await store.RetrieveCheckpointAsync("session-1", created);
        Assert.Equal("9007199254740993", loaded.GetProperty("bigInt").GetRawText());
        Assert.Equal("1.50000", loaded.GetProperty("trailingZero").GetRawText());
        Assert.Equal("pending_approval", loaded.GetProperty("kind").GetString());
    }

    [Theory]
    [InlineData("""{"n":1e300}""")]
    [InlineData("""{"a":1,"a":2}""")]
    [InlineData("[1,2]")]
    [InlineData("null")]
    public async Task APayloadADocumentCannotGiveBackIsStoredAsJsonTextAndReadsBackExactly(string json)
    {
        var store = CreateStore();
        JsonElement payload = JsonDocument.Parse(json).RootElement;

        CheckpointInfo created = await SaveAsync(store, "session-text", payload);

        Assert.Equal(json, Assert.Single(await CheckpointDocumentsAsync())["checkpoint"].AsString);
        Assert.Equal(json, (await store.RetrieveCheckpointAsync("session-text", created)).GetRawText());
    }

    [Fact]
    public async Task ACheckpointTooLargeAsADocumentIsStoredAsJsonText()
    {
        // About 4 MB of JSON and over 16 MiB as a BSON array.
        JsonElement payload = JsonSerializer.SerializeToElement(new { v = Enumerable.Repeat(1, 2_000_000).ToArray() });

        await SaveAsync(CreateStore(), "session-numbers", payload);

        BsonDocument stored = Assert.Single(await CheckpointDocumentsAsync());
        Assert.True(payload.GetRawText() == stored["checkpoint"].AsString);
    }

    [Fact]
    public async Task TenantAndWorkflowScopesAreIsolatedForTheSameSessionAndCheckpointId()
    {
        var tenantAStore = CreateStore(tenantId: "tenant-a");
        var tenantBStore = CreateStore(tenantId: "tenant-b");

        CheckpointInfo saved = await SaveAsync(tenantAStore, "shared-session");

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            tenantBStore.RetrieveCheckpointAsync("shared-session", saved).AsTask());
        await tenantAStore.RetrieveCheckpointAsync("shared-session", saved);
    }

    [Fact]
    public async Task LoadNeverReturnsADocumentWhoseStoredTenantDiffersFromTheStoresTenant()
    {
        var store = CreateStore(tenantId: "tenant-a");
        CheckpointInfo saved = await SaveAsync(store, "session-scope-fields");

        // The document id is a hash of the scope, but the stored scope fields are checked too: a document whose
        // tenant_id no longer matches (edited by hand, or migrated wrongly) is never served to this tenant.
        await SetCheckpointFieldAsync("tenant_id", "tenant-b");

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            store.RetrieveCheckpointAsync("session-scope-fields", saved).AsTask());
    }

    [Fact]
    public async Task SequenceIsMonotonicAcrossSavesRegardlessOfTimestampOrder()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var store = CreateStore(clock: clock.Read);

        CheckpointInfo first = await SaveAsync(store, "session-5");

        // The clock moves backward for the second save; sequence allocation must still be strictly increasing
        // because it is driven by an atomic counter, never by the (now out-of-order) timestamp.
        clock.Now -= TimeSpan.FromDays(1);
        CheckpointInfo second = await SaveAsync(store, "session-5");

        Assert.True((await StoredAsync(second))["sequence"].ToInt64() > (await StoredAsync(first))["sequence"].ToInt64());
        Assert.True((await StoredAsync(second))["created_at"] < (await StoredAsync(first))["created_at"]);
    }

    [Fact]
    public async Task RetrieveIndexAsyncOrdersBySequenceNotByTimestamp()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var store = CreateStore(clock: clock.Read);

        CheckpointInfo first = await SaveAsync(store, "session-6");
        clock.Now -= TimeSpan.FromDays(1);
        CheckpointInfo second = await SaveAsync(store, "session-6");

        Assert.Equal([first, second], await store.RetrieveIndexAsync("session-6"));
    }

    [Fact]
    public async Task IndexQueriesProjectThePayloadOut()
    {
        var writer = CreateStore();
        // Payloads big enough that downloading them would be the dominant cost of a listing.
        JsonElement big = JsonSerializer.SerializeToElement(new string('x', 200_000));
        CheckpointInfo root = await SaveAsync(writer, "session-proj", big);
        CheckpointInfo childA = await SaveAsync(writer, "session-proj", big, root);
        CheckpointInfo childB = await SaveAsync(writer, "session-proj", big, root);

        var recorder = new CommandRecorder { DatabaseName = _db.Name };
        using MongoClient client = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        var store = CreateStore(collection: client.GetDatabase(_db.Name).GetCollection<BsonDocument>(CollectionName));

        Assert.Equal([root, childA, childB], await store.RetrieveIndexAsync("session-proj"));
        Assert.Equal([childA, childB], await store.RetrieveIndexAsync("session-proj", withParent: root));

        // Every find the index reads sent carries an inclusion projection without the payload field.
        List<BsonDocument> finds = FindCommands(recorder).ToList();
        Assert.NotEmpty(finds);
        Assert.All(finds, find =>
        {
            Assert.True(find.Contains("projection"), "a listing find has no projection: " + find);
            BsonDocument projection = find["projection"].AsBsonDocument;
            Assert.False(projection.Contains("checkpoint"), find.ToString());
            Assert.True(projection.Contains("sequence"), find.ToString());
        });
        // The max-sequence find (the only one with limit 1) projects exactly the sequence and nothing else.
        List<BsonDocument> maxSequenceFinds = finds.Where(find => find["limit"] == 1).ToList();
        Assert.NotEmpty(maxSequenceFinds);
        Assert.All(maxSequenceFinds, find =>
            Assert.Equal(new BsonDocument { { "sequence", 1 }, { "_id", 0 } }, find["projection"].AsBsonDocument));
    }

    [Fact]
    public async Task TheSameSessionInTwoTenantsNeverReturnsTheOtherTenantsCheckpoints()
    {
        var storeA = CreateStore(tenantId: "tenant-a");
        var storeB = CreateStore(tenantId: "tenant-b");
        var savedA = new List<CheckpointInfo>();
        var savedB = new List<CheckpointInfo>();
        for (int i = 0; i < 5; i++)
        {
            // Interleaved, so each tenant's checkpoints sit between the other's in insertion order.
            savedA.Add(await SaveAsync(storeA, "shared-session"));
            savedB.Add(await SaveAsync(storeB, "shared-session"));
        }

        Assert.Equal(savedA, await storeA.RetrieveIndexAsync("shared-session"));
        Assert.Equal(savedB, await storeB.RetrieveIndexAsync("shared-session"));
    }

    [Fact]
    public async Task RetrieveCheckpointAsyncOfAnIncompatibleSchemaVersionThrowsMappingException()
    {
        var store = CreateStore();
        CheckpointInfo saved = await SaveAsync(store, "session-12");

        // Rewrite the stored document directly in the real collection, as a future schema version would leave it.
        await SetCheckpointFieldAsync("schema_version", 999);

        await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            store.RetrieveCheckpointAsync("session-12", saved).AsTask());
    }

    [Fact]
    public async Task BranchedLineageTracksMultipleChildrenOfTheSameParent()
    {
        var store = CreateStore();
        CheckpointInfo root = await SaveAsync(store, "session-13");
        CheckpointInfo branchA = await SaveAsync(store, "session-13", parent: root);
        CheckpointInfo branchB = await SaveAsync(store, "session-13", parent: root);

        Assert.Equal([branchA, branchB], await store.RetrieveIndexAsync("session-13", withParent: root));
    }

    [Fact]
    [FreshDatabase("It creates the store's indexes, which the shared database's structure check would report.")]
    public async Task EnsureIndexesAsyncCreatesTheRequiredRegularAndTtlIndexesAndValidateIndexesAsyncSucceeds()
    {
        var store = CreateStore(defaultExpiration: TimeSpan.FromDays(1));

        await store.EnsureIndexesAsync();

        List<string> created = [.. (await (await _db.Collection(CollectionName).Indexes.ListAsync()).ToListAsync())
            .Select(index => index["name"].AsString)];
        Assert.Contains("checkpoint_identity_lookup", created);
        Assert.Contains("checkpoint_sequence_lookup", created);
        Assert.Contains("checkpoint_expiration_ttl", created);
        Assert.Contains("checkpoint_user_lookup", created);
        await store.ValidateIndexesAsync();
    }

    [Fact]
    public async Task ASavedCheckpointExpiresAfterTheRetention()
    {
        // A whole-second timestamp avoids a spurious mismatch against the BSON DateTime round-trip, which
        // truncates to millisecond precision (DateTimeOffset.UtcNow carries sub-millisecond ticks).
        var now = DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var store = CreateStore(defaultExpiration: TimeSpan.FromHours(2), clock: () => now);

        await SaveAsync(store, "session-14");

        BsonDocument stored = Assert.Single(await CheckpointDocumentsAsync());
        Assert.Equal((now + TimeSpan.FromHours(2)).UtcDateTime, stored["expires_at"].ToUniversalTime());
    }

    [Fact]
    public async Task WithoutARetentionACheckpointDoesNotExpire()
    {
        await SaveAsync(CreateStore(), "session-15");

        Assert.True(Assert.Single(await CheckpointDocumentsAsync())["expires_at"].IsBsonNull);
    }

    [Fact]
    public async Task RealJsonCheckpointStoreRoundTripThroughCheckpointManagerResumesAtLatestCommittedCheckpoint()
    {
        // Exercises MongoDBCheckpointStore purely through the public Microsoft.Agents.AI.Workflows framework
        // surface (CheckpointManager.CreateJson + the three JsonCheckpointStore abstract hooks), proving the
        // store satisfies the real framework contract end-to-end, not just this package's own facade.
        var store = CreateStore();
        // CheckpointManager.CreateJson accepts MongoDBCheckpointStore as an ICheckpointStore<JsonElement> --
        // real proof the store satisfies the framework's own manager factory. CheckpointManager.GetLatestCheckpointAsync
        // itself is intentionally NOT called here: it was added to the framework after this package's verified
        // floor (present at 1.16.0, absent at 1.13.0 -- see
        // docs/development/persistence/dotnet-checkpoint-contract-research.md), unlike the three JsonCheckpointStore
        // abstract hooks this store overrides, which are identical across the whole verified range. "Latest" is
        // instead computed the same way that convenience method itself is documented to: the last entry of
        // RetrieveIndexAsync's commit-ordered result -- available and correct at every verified version.
        CheckpointManager manager = CheckpointManager.CreateJson(store);
        Assert.NotNull(manager);
        const string SessionId = "framework-session";

        var committed = new List<CheckpointInfo>();
        CheckpointInfo? parent = null;
        for (int i = 0; i < 4; i++)
        {
            JsonElement value = JsonSerializer.SerializeToElement(new { step = i, pending_approval = i == 2 });
            CheckpointInfo info = await store.CreateCheckpointAsync(SessionId, value, parent);
            committed.Add(info);
            parent = info;
        }

        IEnumerable<CheckpointInfo> index = (await store.RetrieveIndexAsync(SessionId)).ToArray();
        Assert.Equal(committed, index);

        CheckpointInfo latest = index.Last();
        Assert.Equal(committed[^1], latest);

        // Resume: reload the exact payload of the latest checkpoint through the framework hook.
        JsonElement resumed = await store.RetrieveCheckpointAsync(SessionId, latest);
        Assert.Equal(3, resumed.GetProperty("step").GetInt32());
        Assert.False(resumed.GetProperty("pending_approval").GetBoolean());

        // Resume from the pending-approval checkpoint specifically (branch point), proving arbitrary historical
        // checkpoints -- not only the latest -- remain independently retrievable and immutable.
        CheckpointInfo pendingApprovalCheckpoint = committed[2];
        JsonElement pendingApprovalValue = await store.RetrieveCheckpointAsync(SessionId, pendingApprovalCheckpoint);
        Assert.True(pendingApprovalValue.GetProperty("pending_approval").GetBoolean());
    }

    [Fact]
    public async Task RetrieveCheckpointAsyncThrowsKeyNotFoundExceptionWhenAbsent()
    {
        var store = CreateStore();

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            store.RetrieveCheckpointAsync("session-16", new CheckpointInfo("session-16", "missing")).AsTask());
    }

    // ---------------------------------------------------------------------------------------------------
    // Blocker 2: transactional, monotonic sequence allocation under concurrency.
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ConcurrentSavesAllocateSequenceAndAreIndexedInCommitOrder()
    {
        await CreateCollectionForAGatedRaceAsync();
        var writerBRetrying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<CheckpointInfo>? writerB = null;
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName));
        var store = CreateStore(collection: injector.Collection);
        injector
            // Writer A has allocated its sequence inside its transaction and is about to insert. Start writer B,
            // which contends for the same counter document, and hold A here until B's first attempt has been
            // rejected by the real server and B is retrying, so the ordering below reflects real contention.
            .OnCall("InsertOneAsync", 1, async () =>
            {
                writerB = Task.Run(() => SaveAsync(store, "session-interleave"));
                await HangGuard.WaitAsync(writerBRetrying.Task, "writer B's retry (call 3 to FindOneAndUpdateAsync)");
            })
            // Counter increments: #1 is writer A's, #2 is writer B's first attempt (it conflicts with A's
            // uncommitted increment), #3 is writer B's retry.
            .OnCall("FindOneAndUpdateAsync", 3, () =>
            {
                writerBRetrying.SetResult();
                return Task.CompletedTask;
            });

        CheckpointInfo first = await SaveAsync(store, "session-interleave");
        CheckpointInfo second = await writerB!;

        Assert.Equal(1L, (await StoredAsync(first))["sequence"].ToInt64());
        Assert.Equal(2L, (await StoredAsync(second))["sequence"].ToInt64());
        Assert.True(injector.CallCount("FindOneAndUpdateAsync") >= 3);
        Assert.Equal([first, second], await store.RetrieveIndexAsync("session-interleave"));
    }

    [Fact]
    public async Task ManyConcurrentSavesGetUniqueGapFreeSequencesIndexedInSequenceOrder()
    {
        var store = CreateStore();
        const int Writers = 8;

        CheckpointInfo[] saved = await Task.WhenAll(Enumerable.Range(0, Writers).Select(_ =>
            Task.Run(() => SaveAsync(store, "session-many-writers"))));

        Dictionary<string, long> sequences = (await CheckpointDocumentsAsync())
            .ToDictionary(document => document["checkpoint_id"].AsString, document => document["sequence"].ToInt64());
        AssertUniqueAndGapFree(sequences.Values);
        Assert.Equal(
            saved.OrderBy(info => sequences[info.CheckpointId]),
            await store.RetrieveIndexAsync("session-many-writers"));
    }

    [Fact]
    public async Task ASaveWhoseInsertFailsAfterReachingTheServerIsRolledBackAndBurnsNoSequence()
    {
        var lostReply = new MongoClientException("lost reply");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailAfter("InsertOneAsync", 1, lostReply);
        var store = CreateStore(collection: injector.Collection);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(() =>
            SaveAsync(store, "session-rollback"));

        Assert.Same(lostReply, exception.InnerException);
        // The insert reached the server inside the transaction; the failure aborted it, so neither the checkpoint
        // nor the counter increment committed.
        Assert.Empty(await _db.DocumentsAsync(CollectionName));

        await SaveAsync(store, "session-rollback");
        Assert.Equal(1L, Assert.Single(await CheckpointDocumentsAsync())["sequence"].ToInt64());
    }

    [Fact]
    public async Task SaveOnAStandaloneServerThrowsACapabilityException()
    {
        Assert.SkipWhen(
            MongoTestEnvironment.IsExternalDeployment,
            "R-057: a standalone mongod can't be created when MONGODB_URI points at an existing deployment");
        using var client = new MongoClient(await StandaloneMongoFixture.GetUriAsync());
        string databaseName = MongoTestEnvironment.CreateDatabaseName("checkpoint_standalone");
        IMongoCollection<BsonDocument> collection =
            client.GetDatabase(databaseName).GetCollection<BsonDocument>(CollectionName);
        try
        {
            // The driver has talked to the server, as when another client of this process has.
            await client.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1));

            var store = CreateStore(collection: collection);

            MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(() =>
                SaveAsync(store, "session-standalone", JsonSerializer.SerializeToElement("value")));

            // The driver knows the server is standalone, so it refuses the transaction itself. The server's own reply
            // is injected below.
            Assert.IsType<NotSupportedException>(exception.InnerException);
            Assert.Empty(await collection.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync());
        }
        finally
        {
            await client.DropDatabaseAsync(databaseName);
        }
    }

    // Only the two shapes an unsupported deployment produces are capability errors (the History counterparts are in
    // TransactionUnsupportedGuardTests). The server's "no transactions" reply (code 20) and its look-alikes are
    // injected inside the save's real transaction.

    [Fact]
    public async Task CheckpointTheServersNoTransactionsReplyInsideATransactionIsACapabilityError()
    {
        MongoCommandException injected = ServerErrors.CommandFailed(
            20, "Transaction numbers are only allowed on a replica set member or mongos");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("InsertOneAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => SaveAsync(store, "s", JsonSerializer.SerializeToElement("v")));

        Assert.Same(injected, exception.InnerException);
        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    [Fact]
    public async Task CheckpointOtherCodeTwentyRepliesAreNotCapabilityErrors()
    {
        MongoCommandException injected = ServerErrors.CommandFailed(20, "IllegalOperation: something else");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("InsertOneAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => SaveAsync(store, "s", JsonSerializer.SerializeToElement("v")));

        Assert.Same(injected, exception.InnerException);
        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    [Fact]
    public async Task CheckpointAnUnrelatedNotSupportedExceptionIsNotACapabilityError()
    {
        var injected = new NotSupportedException("something else");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("InsertOneAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        NotSupportedException exception = await Assert.ThrowsAsync<NotSupportedException>(
            () => SaveAsync(store, "s", JsonSerializer.SerializeToElement("v")));

        Assert.Same(injected, exception);
        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    // ---------------------------------------------------------------------------------------------------
    // Blocker 3: canonical length-prefixed binary framing (no delimiter collisions).
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task IdentitiesThatWouldCollideUnderDelimiterJoinedHashingRemainDistinct()
    {
        var store = CreateStore();

        // Under a naive '|'-joined-then-hashed counter ID, the tenant/session boundary could move without changing it.
        CheckpointInfo first = await SaveAsync(CreateStore(tenantId: "sess|A"), "B");
        CheckpointInfo second = await SaveAsync(CreateStore(tenantId: "sess"), "A|B");

        List<BsonDocument> documents = await _db.DocumentsAsync(CollectionName);
        Assert.Equal(4, documents.Select(document => document["_id"].AsString).Distinct().Count());
        Assert.All(documents.Where(document => document["_kind"] == "checkpoint"),
            document => Assert.Equal(1L, document["sequence"].ToInt64()));
        Assert.NotEqual(first.CheckpointId, second.CheckpointId);
    }

    // ---------------------------------------------------------------------------------------------------
    // Blocker 4: TTL/regular index partial filters isolate checkpoint documents in a shared collection.
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    [FreshDatabase("It creates the store's indexes, which the shared database's structure check would report.")]
    public async Task EnsureIndexesAsyncScopesRegularIndexesToCheckpointsAndTtlIndexToCheckpointsWithDateExpiry()
    {
        var store = CreateStore();

        await store.EnsureIndexesAsync();

        List<BsonDocument> indexes = await (await _db.Collection(CollectionName).Indexes.ListAsync()).ToListAsync();
        BsonDocument identity = indexes.Single(index => index["name"] == "checkpoint_identity_lookup");
        BsonDocument sequence = indexes.Single(index => index["name"] == "checkpoint_sequence_lookup");
        BsonDocument ttl = indexes.Single(index => index["name"] == "checkpoint_expiration_ttl");
        BsonDocument user = indexes.Single(index => index["name"] == "checkpoint_user_lookup");

        // Checkpoints and counters of users' views: a store without users pays nothing for it.
        Assert.Equal(new BsonDocument("user_id", new BsonDocument("$type", "string")), user["partialFilterExpression"]);
        Assert.Equal(new BsonDocument("_kind", "checkpoint"), identity["partialFilterExpression"]);
        Assert.Equal(new BsonDocument("_kind", "checkpoint"), sequence["partialFilterExpression"]);
        Assert.Equal(
            new BsonDocument { { "_kind", "checkpoint" }, { "expires_at", new BsonDocument("$type", "date") } },
            ttl["partialFilterExpression"]);
        Assert.Equal(0, ttl["expireAfterSeconds"].ToInt32());
    }

    [Fact]
    [FreshDatabase("It creates the store's indexes and replaces one.")]
    public async Task ValidateIndexesAsyncRejectsATtlIndexMissingCheckpointDocTypeIsolation()
    {
        var store = CreateStore();
        await store.EnsureIndexesAsync();

        // Simulate a legacy/hand-created TTL index that only checks expires_at's type, without isolating
        // checkpoint documents from any other _kind sharing this collection (e.g. sequence counter) --
        // must be rejected rather than silently accepted, since it could TTL-reap unrelated documents.
        await _db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("expires_at"),
            new CreateIndexOptions<BsonDocument>
            {
                Name = "checkpoint_expiration_ttl",
                ExpireAfter = TimeSpan.Zero,
                PartialFilterExpression = new BsonDocument("expires_at", new BsonDocument("$type", "date")),
            }));

        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => store.ValidateIndexesAsync());
    }

    [Fact]
    [FreshDatabase("It creates the store's indexes and replaces one.")]
    public async Task ValidateIndexesAsyncRejectsARegularIndexMissingCheckpointDocTypeIsolation()
    {
        var store = CreateStore();
        await store.EnsureIndexesAsync();

        await _db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys
                .Ascending("tenant_id").Ascending("workflow_id").Ascending("session_id").Ascending("sequence"),
            new CreateIndexOptions<BsonDocument> { Name = "checkpoint_sequence_lookup" }));

        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => store.ValidateIndexesAsync());
    }

    // ---------------------------------------------------------------------------------------------------
        // ---------------------------------------------------------------------------------------------------

    // ---------------------------------------------------------------------------------------------------
    // Blocker 6: stable exception wrapping for every public write/delete/read path.
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task CreateCheckpointAsyncWrapsAGenericDriverFailureAsPersistenceException()
    {
        var injected = new MongoClientException("injected");
        // The insert runs inside the save's transaction, after the sequence allocation.
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("InsertOneAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(() =>
            SaveAsync(store, "session-x", JsonSerializer.SerializeToElement("value")));

        Assert.Same(injected, exception.InnerException);
        // The transaction was aborted, so the counter increment did not commit either.
        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    [Fact]
    public async Task CreateCheckpointAsyncWrapsARealServerCommandErrorAsAPersistenceNotACapabilityException()
    {
        var store = CreateStore();
        await SaveAsync(store, "session-corrupt-counter");

        // A non-numeric sequence counter makes the next allocation's $inc fail on the server with a command error
        // (TypeMismatch) that has nothing to do with transaction support.
        UpdateResult corrupted = await _db.Collection(CollectionName).UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_kind", "sequence"),
            Builders<BsonDocument>.Update.Set("sequence", "not-a-number"));
        Assert.Equal(1, corrupted.ModifiedCount);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(() =>
            SaveAsync(store, "session-corrupt-counter"));

        MongoCommandException command = Assert.IsType<MongoCommandException>(exception.InnerException);
        Assert.Equal(14, command.Code);
        Assert.Single(await CheckpointDocumentsAsync());
    }

    [Fact]
    public async Task RetrieveCheckpointAsyncWrapsAGenericDriverFailureAsRetrievalException()
    {
        var injected = new MongoClientException("injected");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBRetrievalException exception = await Assert.ThrowsAsync<MongoDBRetrievalException>(
            () => store.RetrieveCheckpointAsync("session-x", new CheckpointInfo("session-x", "cp-1")).AsTask());

        Assert.Same(injected, exception.InnerException);
    }

    // A driver TimeoutException (server selection, connection pool) is not a MongoException. Each catch that maps one
    // is pinned below, with the exact wrapper type.

    [Fact]
    public async Task ADriverTimeoutInTheSavesTransactionIsReportedAsUnavailableAndWritesNothing()
    {
        var timeout = new TimeoutException("server selection");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("InsertOneAsync", 1, timeout);

        MongoDBUnavailableException exception = await Assert.ThrowsAsync<MongoDBUnavailableException>(() =>
            SaveAsync(CreateStore(collection: injector.Collection), "session-x", JsonSerializer.SerializeToElement("value")));

        Assert.Same(timeout, exception.InnerException);
        Assert.Equal(["FindOneAndUpdateAsync", "InsertOneAsync"], injector.Calls);
        // The transaction was aborted, so the counter increment did not commit either.
        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    [Fact]
    public async Task ADriverTimeoutOnDeleteIsReportedAsUnavailableAndLeavesTheCheckpoint()
    {
        await SaveAsync(CreateStore(), "session-x");
        var timeout = new TimeoutException("server selection");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("DeleteManyAsync", 1, timeout);

        MongoDBUnavailableException exception = await Assert.ThrowsAsync<MongoDBUnavailableException>(() =>
            CreateStore(collection: injector.Collection).DeleteCheckpointsAsync("session-x"));

        Assert.Same(timeout, exception.InnerException);
        Assert.Equal(["DeleteManyAsync"], injector.Calls);
        Assert.Single(await CheckpointDocumentsAsync());
    }

    [Theory]
    [InlineData("load", 1)]
    [InlineData("index", 1)] // RetrieveIndexAsync's upper-bound lookup
    [InlineData("index", 2)] // its first page
    public async Task ADriverTimeoutOnAReadIsReportedAsUnavailable(string read, int failingFind)
    {
        CheckpointInfo saved = await SaveAsync(CreateStore(), "session-x");
        var timeout = new TimeoutException("server selection");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindAsync", failingFind, timeout);
        var store = CreateStore(collection: injector.Collection);

        MongoDBUnavailableException exception = await Assert.ThrowsAsync<MongoDBUnavailableException>(() => read switch
        {
            "load" => (Task)store.RetrieveCheckpointAsync("session-x", saved).AsTask(),
            _ => store.RetrieveIndexAsync("session-x").AsTask(),
        });

        Assert.Same(timeout, exception.InnerException);
        Assert.Equal(Enumerable.Repeat("FindAsync", failingFind), injector.Calls);
    }

    [Fact]
    public async Task ADriverTimeoutWhileProvisioningOrValidatingIndexesIsUnavailable()
    {
        // The index calls go through the collection's index manager, which FaultInjector doesn't wrap; a real client
        // with no server behind it gets the driver's own server-selection TimeoutException instead.
        var store = CreateStore(collection: LazyCollection.Create());

        MongoDBUnavailableException ensure =
            await Assert.ThrowsAsync<MongoDBUnavailableException>(() => store.EnsureIndexesAsync());
        Assert.IsType<TimeoutException>(ensure.InnerException);

        MongoDBUnavailableException validate =
            await Assert.ThrowsAsync<MongoDBUnavailableException>(() => store.ValidateIndexesAsync());
        Assert.IsType<TimeoutException>(validate.InnerException);
    }

    [Fact]
    public async Task DeleteCheckpointsAsyncWrapsAGenericDriverFailureAsPersistenceException()
    {
        await SaveAsync(CreateStore(), "session-x");
        var injected = new MongoClientException("injected");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("DeleteManyAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => store.DeleteCheckpointsAsync("session-x"));

        Assert.Same(injected, exception.InnerException);
        Assert.Single(await CheckpointDocumentsAsync());
    }

    // ---------------------------------------------------------------------------------------------------
    // Blocker 7: PersistenceTimeout/RetrievalTimeout are enforced even when no caller token is available.
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task CreateCheckpointAsyncAppliesPersistenceTimeoutEvenWithNoCallerCancellationToken()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(30);
        // The save's first call is the sequence allocation, which is held before anything reaches the server.
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName)).Hang("FindOneAndUpdateAsync", 1);
        var store = CreateStore(persistenceTimeout: timeout, collection: injector.Collection);
        var clock = new FakeTimeProvider();
        store.TimeProvider = clock;
        DateTimeOffset start = clock.GetUtcNow();

        // JsonCheckpointStore.CreateCheckpointAsync -- the actual framework hook -- accepts no
        // CancellationToken parameter at all; this proves PersistenceTimeout is still enforced purely from
        // configuration.
        Task<CheckpointInfo> create =
            store.CreateCheckpointAsync("session-timeout", JsonSerializer.SerializeToElement("value")).AsTask();
        await injector.WaitUntilReachedAsync("FindOneAndUpdateAsync", 1, create);

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => clock.RunAsync(() => create));
        Assert.True(clock.GetUtcNow() - start >= timeout);
        Assert.Equal(["FindOneAndUpdateAsync"], injector.Calls);
        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    [Fact]
    public async Task RetrieveCheckpointAsyncAppliesRetrievalTimeoutEvenWithNoCallerCancellationToken()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(30);
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName)).Hang("FindAsync", 1);
        var store = CreateStore(retrievalTimeout: timeout, collection: injector.Collection);
        var clock = new FakeTimeProvider();
        store.TimeProvider = clock;
        DateTimeOffset start = clock.GetUtcNow();

        Task<JsonElement> load =
            store.RetrieveCheckpointAsync("session-x", new CheckpointInfo("session-x", "cp-1")).AsTask();
        await injector.WaitUntilReachedAsync("FindAsync", 1, load);

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => clock.RunAsync(() => load));
        Assert.True(clock.GetUtcNow() - start >= timeout);
    }

    [Fact(Timeout = 30_000)]
    public async Task DeadlineDoesNotFireWhenTheOperationCompletesBeforeTheClockAdvances()
    {
        // Part of the deadline-seam pins in DeadlineClockTests (R-056): an idle fake clock never times an operation
        // out.
        var clock = new FakeTimeProvider();
        var store = CreateStore(retrievalTimeout: TimeSpan.FromSeconds(30));
        store.TimeProvider = clock;

        // Nothing advances the clock; the operation has no reason to wait, so it must simply finish.
        var index = await store.RetrieveIndexAsync("no-such-session");

        Assert.Empty(index);
    }

    [Fact]
    public async Task InterruptingASaveWhileItHoldsItsSessionEndsTheCallAndAFreshStoreThenSaves()
    {
        // A client with its own server-session pool (a distinct application name), so no other test can take the
        // server session the interrupted save leaves behind.
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(MongoTestEnvironment.Uri);
        settings.ApplicationName = $"checkpoint-cancel-{Guid.NewGuid():N}";
        using var client = new MongoClient(settings);
        IMongoCollection<BsonDocument> collection =
            client.GetDatabase(_db.Name).GetCollection<BsonDocument>(CollectionName);
        FaultInjector injector = FaultInjector.Over(collection).Hang("InsertOneAsync", 1);
        var store = CreateStore(persistenceTimeout: TimeSpan.FromSeconds(30), collection: injector.Collection);
        var clock = new FakeTimeProvider();
        store.TimeProvider = clock;

        // The save has started its session and transaction and allocated a sequence; the insert hangs until the
        // deadline passes.
        Task<CheckpointInfo> save = SaveAsync(store, "session-cancelled");
        await injector.WaitUntilReachedAsync("InsertOneAsync", 1, save);

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => clock.RunAsync(() => save));
        Assert.Empty(await _db.DocumentsAsync(CollectionName));

        // The fresh store shares the client, so its transaction reuses the pooled server session, which ends the
        // transaction the interrupted save left open. MongoDBCheckpointStoreCancelStrandingTests covers a client with
        // another pool. The guard is a hang guard, not a sleep.
        await HangGuard.WaitAsync(
            SaveAsync(CreateStore(collection: collection), "session-cancelled"),
            "the fresh store's save (the interrupted save's transaction may still be open on the server)");

        Assert.Equal(1L, Assert.Single(await CheckpointDocumentsAsync())["sequence"].ToInt64());
    }

    // ---------------------------------------------------------------------------------------------------
    // RetrieveIndexAsync applies exactly one overall RetrievalTimeout deadline across its whole multi-page
    // operation (never resetting per page), and bounds the whole enumeration to a stable upper-sequence
    // snapshot captured once at the start so continuous concurrent writers cannot make it unbounded.
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task RetrieveIndexAsyncAppliesOneOverallRetrievalTimeoutAcrossTheWholeMultiPageOperation()
    {
        var writer = CreateStore();
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        await SaveAsync(writer, "session-index-timeout", payload);
        await SaveAsync(writer, "session-index-timeout", payload);

        // RetrieveIndexAsync's first call is the upper-bound snapshot lookup and its second the first page. The
        // lookup takes 6 s of the 10 s budget; the page then hangs and the clock moves 5 s more. Neither call alone
        // reaches 10 s, so only one deadline shared by the whole operation (11 s in) ends it; a deadline reset per
        // call would leave the page hanging.
        var clock = new FakeTimeProvider();
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .OnCall("FindAsync", 1, () =>
            {
                clock.Advance(TimeSpan.FromSeconds(6));
                return Task.CompletedTask;
            })
            .Hang("FindAsync", 2);
        var store = CreateStore(retrievalTimeout: TimeSpan.FromSeconds(10), collection: injector.Collection);
        store.TimeProvider = clock;

        // JsonCheckpointStore.RetrieveIndexAsync -- the actual framework hook -- accepts no CancellationToken
        // at all, proving the single overall deadline is enforced purely from configuration.
        Task<IEnumerable<CheckpointInfo>> retrieve = store.RetrieveIndexAsync("session-index-timeout").AsTask();
        await injector.WaitUntilReachedAsync("FindAsync", 2, retrieve);
        clock.Advance(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() =>
            HangGuard.WaitAsync(retrieve, "RetrieveIndexAsync to time out (held at call 2 to FindAsync)"));
        Assert.Equal(2, injector.CallCount("FindAsync"));
    }

    [Fact]
    public async Task RetrieveIndexAsyncExcludesCheckpointsCommittedAfterItsUpperBoundSnapshot()
    {
        const string SessionId = "session-snapshot-bound";
        var writer = CreateStore();
        CheckpointInfo[] before = [await SaveAsync(writer, SessionId), await SaveAsync(writer, SessionId)];

        // As soon as RetrieveIndexAsync's page fetch begins (its second FindAsync call, right after the
        // upper-bound snapshot lookup is the first), commit additional checkpoints through a second store --
        // simulating a writer that keeps committing new checkpoints while this enumeration is already in
        // progress. Because the snapshot upper bound was already captured, these late checkpoints must never
        // appear in the result, even though they are committed before the page query reaches the server.
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName)).OnCall("FindAsync", 2, async () =>
        {
            await SaveAsync(writer, SessionId);
            await SaveAsync(writer, SessionId);
        });
        var reader = CreateStore(collection: injector.Collection);

        CheckpointInfo[] index = (await reader.RetrieveIndexAsync(SessionId)).ToArray();

        Assert.Equal(before, index);

        // The excluded checkpoints genuinely committed (they are not lost, merely outside this snapshot), and a
        // fresh call -- capturing a new snapshot -- observes them.
        CheckpointInfo[] laterIndex = (await reader.RetrieveIndexAsync(SessionId)).ToArray();
        Assert.Equal(4, laterIndex.Length);
    }

    [Fact]
    public async Task RetrieveIndexAsyncExcludesConcurrentInsertsMadeBetweenTwoRealInternalPages()
    {
        const string SessionId = "session-snapshot-bound-multipage";
        var writer = CreateStore();

        // RetrieveIndexAsync pages internally in batches of 1,000; seeding one more than that forces a genuine
        // second internal page fetch (not merely a second call for a single small page).
        const int InitialCount = 1_001;
        var seeded = new List<CheckpointInfo>();
        for (int i = 0; i < InitialCount; i++)
        {
            seeded.Add(await SaveAsync(writer, SessionId));
        }

        // Call 1 is the upper-bound snapshot lookup, call 2 is the first (1,000-item) page, call 3 is the
        // second (1-item) page. Committing new checkpoints exactly when call 3 begins proves they are excluded
        // from *this* enumeration's second page even though they exist in the collection by the time that
        // page's query actually executes.
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName)).OnCall("FindAsync", 3, async () =>
        {
            await SaveAsync(writer, SessionId);
            await SaveAsync(writer, SessionId);
        });
        var reader = CreateStore(collection: injector.Collection);

        CheckpointInfo[] index = (await reader.RetrieveIndexAsync(SessionId)).ToArray();

        Assert.Equal(3, injector.CallCount("FindAsync"));
        Assert.Equal(seeded, index);
        Assert.Equal(InitialCount + 2, (await CheckpointDocumentsAsync()).Count);
    }

    // ---------------------------------------------------------------------------------------------------
    // Public exception messages exclude scoped identifiers (tenant/workflow/session/checkpoint/parent):
    // messages are operation/category text only, never caller- or store-supplied identity values.
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task RetrieveCheckpointAsyncKeyNotFoundExceptionMessageExcludesScopedIdentifiers()
    {
        const string SentinelTenantId = "sentinel-tenant-77c02e1f";
        const string SentinelSessionId = "sentinel-session-98216f3a";
        const string SentinelCheckpointId = "sentinel-checkpoint-4b7e1c9d";
        var store = CreateStore(tenantId: SentinelTenantId);

        KeyNotFoundException exception = await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            store.RetrieveCheckpointAsync(
                SentinelSessionId, new CheckpointInfo(SentinelSessionId, SentinelCheckpointId)).AsTask());

        Assert.DoesNotContain(SentinelSessionId, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SentinelCheckpointId, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SentinelTenantId, exception.Message, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------------------------------------
    // Branches the doubles never reached (R-050): continuation-token edges, index validation, duplicate keys,
    // schema gates and error mapping, all against the real server.
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    [FreshDatabase("It needs the indexes to be absent, then creates and drops them.")]
    public async Task ValidateIndexesAsyncReportsEachMissingRequiredIndexByName()
    {
        var store = CreateStore();

        // No collection at all: the real server reports no indexes.
        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => store.ValidateIndexesAsync());

        foreach (string name in new[]
                 {
                     "checkpoint_identity_lookup", "checkpoint_sequence_lookup", "checkpoint_expiration_ttl",
                     "checkpoint_user_lookup",
                 })
        {
            await store.EnsureIndexesAsync();
            await _db.Collection(CollectionName).Indexes.DropOneAsync(name);

            MongoDBIndexMissingException missing =
                await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => store.ValidateIndexesAsync());
            Assert.Contains(name, missing.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    [FreshDatabase("It creates the store's indexes and replaces one.")]
    public async Task ValidateIndexesAsyncRejectsAnIdentityIndexThatIsNotUnique()
    {
        var store = CreateStore();
        await store.EnsureIndexesAsync();
        IndexKeysDefinition<BsonDocument> keys = Builders<BsonDocument>.IndexKeys
            .Ascending("tenant_id").Ascending("workflow_id").Ascending("session_id").Ascending("checkpoint_id");

        await _db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(
            keys,
            new CreateIndexOptions<BsonDocument>
            {
                Name = "checkpoint_identity_lookup",
                PartialFilterExpression = new BsonDocument("_kind", "checkpoint"),
            }));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => store.ValidateIndexesAsync());

        // The required definition passes again, so the rejection came from the uniqueness alone.
        await _db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(
            keys,
            new CreateIndexOptions<BsonDocument>
            {
                Name = "checkpoint_identity_lookup",
                Unique = true,
                PartialFilterExpression = new BsonDocument("_kind", "checkpoint"),
            }));
        await store.ValidateIndexesAsync();
    }

    [Fact]
    [FreshDatabase("It creates the store's indexes and replaces one.")]
    public async Task ValidateIndexesAsyncRejectsASequenceIndexWithTheWrongKeyOrderOrDirection()
    {
        var store = CreateStore();
        await store.EnsureIndexesAsync();
        var options = new CreateIndexOptions<BsonDocument>
        {
            Name = "checkpoint_sequence_lookup",
            PartialFilterExpression = new BsonDocument("_kind", "checkpoint"),
        };

        await _db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys
                .Ascending("tenant_id").Ascending("workflow_id").Ascending("sequence").Ascending("session_id"),
            options));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => store.ValidateIndexesAsync());

        await _db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys
                .Ascending("tenant_id").Ascending("workflow_id").Ascending("session_id").Descending("sequence"),
            options));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => store.ValidateIndexesAsync());
    }

    [Fact]
    [FreshDatabase("It creates the store's indexes and replaces one.")]
    public async Task ValidateIndexesAsyncRejectsATtlIndexThatExpiresLateOrNotAtAll()
    {
        var store = CreateStore();
        await store.EnsureIndexesAsync();
        var partial = new BsonDocument
        {
            { "_kind", "checkpoint" },
            { "expires_at", new BsonDocument("$type", "date") },
        };
        IndexKeysDefinition<BsonDocument> keys = Builders<BsonDocument>.IndexKeys.Ascending("expires_at");

        await _db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(
            keys,
            new CreateIndexOptions<BsonDocument>
            {
                Name = "checkpoint_expiration_ttl",
                ExpireAfter = TimeSpan.FromHours(1),
                PartialFilterExpression = partial,
            }));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => store.ValidateIndexesAsync());

        // A plain index under the TTL index's name never expires anything.
        await _db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(
            keys,
            new CreateIndexOptions<BsonDocument> { Name = "checkpoint_expiration_ttl", PartialFilterExpression = partial }));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => store.ValidateIndexesAsync());
    }

    [Fact]
    [FreshDatabase("It adds an index of its own under the store's index name.")]
    public async Task EnsureIndexesAsyncReportsAConflictingExistingIndexAsAPersistenceException()
    {
        // An index already under the store's name with other keys (an older layout, or made by hand): the real server
        // refuses to create the store's index.
        await _db.Collection(CollectionName).Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("sequence"),
            new CreateIndexOptions { Name = "checkpoint_sequence_lookup" }));
        var store = CreateStore();

        MongoDBPersistenceException exception =
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => store.EnsureIndexesAsync());

        Assert.IsAssignableFrom<MongoCommandException>(exception.InnerException);
    }

    [Fact]
    [FreshDatabase("It replaces the collection's name with a view.")]
    public async Task ValidateIndexesAsyncOnAViewReportsTheServersRefusalAsARetrievalException()
    {
        // A view under the store's collection name: the real server refuses to list its indexes.
        await _db.Database.CreateViewAsync<BsonDocument, BsonDocument>(
            CollectionName,
            "elsewhere",
            new EmptyPipelineDefinition<BsonDocument>());
        var store = CreateStore();

        MongoDBRetrievalException exception =
            await Assert.ThrowsAsync<MongoDBRetrievalException>(() => store.ValidateIndexesAsync());

        Assert.IsAssignableFrom<MongoCommandException>(exception.InnerException);
    }

    [Fact]
    public async Task IndexReadsReportAnIncompatibleSchemaAsAMappingException()
    {
        var store = CreateStore();
        await SaveAsync(store, "session-read-schema");
        await SetCheckpointFieldAsync("schema_version", 999);

        // The exact type: the mapping exception is never re-wrapped as a retrieval failure.
        await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            store.RetrieveIndexAsync("session-read-schema").AsTask());
    }

    [Fact]
    public async Task AStoredPayloadThatIsNotJsonIsReportedAsAMappingException()
    {
        var store = CreateStore();
        CheckpointInfo saved = await SaveAsync(store, "session-corrupt-payload");

        await SetCheckpointFieldAsync("checkpoint", 42);
        await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            store.RetrieveCheckpointAsync("session-corrupt-payload", saved).AsTask());

        await SetCheckpointFieldAsync("checkpoint", "{not json");
        MongoDBMappingException exception = await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            store.RetrieveCheckpointAsync("session-corrupt-payload", saved).AsTask());
        Assert.IsAssignableFrom<JsonException>(exception.InnerException);
    }

    [Fact]
    public async Task RetrieveIndexAsyncWrapsAGenericDriverFailureAsRetrievalException()
    {
        await SaveAsync(CreateStore(), "session-x", JsonSerializer.SerializeToElement("value"));
        var injected = new MongoClientException("injected");
        // Call 1 is the upper-bound lookup; call 2 is the first page.
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindAsync", 2, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBRetrievalException exception = await Assert.ThrowsAsync<MongoDBRetrievalException>(
            () => store.RetrieveIndexAsync("session-x").AsTask());

        Assert.Same(injected, exception.InnerException);
    }

    [Fact]
    public async Task DeleteCheckpointsAsyncWithAnUnacknowledgedWriteConcernFailsRatherThanGuessTheResult()
    {
        await SaveAsync(CreateStore(), "session-w0");
        var store = CreateStore(
            collection: _db.Collection(CollectionName).WithWriteConcern(WriteConcern.Unacknowledged));

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(() =>
            store.DeleteCheckpointsAsync("session-w0"));

        Assert.Null(exception.InnerException);
    }

    [Fact]
    [FreshDatabase("It creates a TTL index and runs the server-wide fast TTL monitor, which would delete neighbours' documents.")]
    public async Task TtlIndexExpiresCheckpointsOnARealServer()
    {
        var store = CreateStore();
        DateTimeOffset past = DateTimeOffset.UtcNow.AddMinutes(-1);
        CheckpointInfo gone = await SaveAsync(
            CreateStore(defaultExpiration: TimeSpan.FromMinutes(1), clock: () => past.AddMinutes(-1)), "session-ttl");
        CheckpointInfo unexpired = await SaveAsync(CreateStore(defaultExpiration: TimeSpan.FromDays(1)), "session-ttl");
        CheckpointInfo noExpiry = await SaveAsync(store, "session-ttl");
        // Another kind of document in the same collection with an expired date: outside the index's checkpoint-only
        // partial filter, so never reaped.
        await _db.Collection(CollectionName).InsertOneAsync(
            new BsonDocument { { "_kind", "other" }, { "expires_at", past.UtcDateTime } });
        FilterDefinition<BsonDocument> expired = Builders<BsonDocument>.Filter.Eq("checkpoint_id", gone.CheckpointId);

        // Counted before the TTL index exists, so no monitor pass (the other TTL test may be running it fast) can have
        // removed it yet; from here on only the index can.
        Assert.Equal(1, await _db.Collection(CollectionName).CountDocumentsAsync(expired));
        await store.EnsureIndexesAsync();
        await FastTtlMonitor.WaitUntilDeletedAsync(_db.Client, _db.Collection(CollectionName), expired);

        List<BsonDocument> remaining = await _db.DocumentsAsync(CollectionName);
        Assert.Equal(
            new[] { noExpiry.CheckpointId, unexpired.CheckpointId }.Order(StringComparer.Ordinal),
            remaining.Where(d => d["_kind"] == "checkpoint").Select(d => d["checkpoint_id"].AsString)
                .Order(StringComparer.Ordinal));
        Assert.Single(remaining, d => d["_kind"] == "sequence");
        Assert.Single(remaining, d => d["_kind"] == "other");
    }

    private MongoDBCheckpointStore CreateStore(
        string? tenantId = null,
        TimeSpan? defaultExpiration = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? persistenceTimeout = null,
        IMongoCollection<BsonDocument>? collection = null,
        TimeSpan? retrievalTimeout = null)
    {
        var options = new MongoDBCheckpointStoreOptions
        {
            TenantId = tenantId,
            WorkflowId = "workflow",
            Retention = defaultExpiration,
            PersistenceTimeout = persistenceTimeout,
            RetrievalTimeout = retrievalTimeout,
        };
        IMongoCollection<BsonDocument> target = collection ?? _db.Collection(CollectionName);
        return clock is null
            ? new MongoDBCheckpointStore(target, options)
            : new MongoDBCheckpointStore(target, options, clock);
    }

    private static IEnumerable<BsonDocument> FindCommands(CommandRecorder recorder)
    {
        IReadOnlyList<string> commands = recorder.Commands;
        IReadOnlyList<BsonDocument> documents = recorder.Documents;
        return Enumerable.Range(0, commands.Count).Where(index => commands[index] == "find").Select(index => documents[index]);
    }

    private async Task<List<BsonDocument>> CheckpointDocumentsAsync() =>
        (await _db.DocumentsAsync(CollectionName)).Where(document => document["_kind"] == "checkpoint").ToList();

    /// <summary>Rewrites one field of the single stored checkpoint in the real collection.</summary>
    private async Task SetCheckpointFieldAsync(string field, BsonValue value)
    {
        UpdateResult result = await _db.Collection(CollectionName).UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_kind", "checkpoint"),
            Builders<BsonDocument>.Update.Set(field, value));
        Assert.Equal(1, result.ModifiedCount);
    }

    private static Task<CheckpointInfo> SaveAsync(
        MongoDBCheckpointStore store,
        string sessionId,
        JsonElement? payload = null,
        CheckpointInfo? parent = null) =>
        store.CreateCheckpointAsync(sessionId, payload ?? JsonSerializer.SerializeToElement("value"), parent).AsTask();

    private async Task<BsonDocument> StoredAsync(CheckpointInfo checkpoint) =>
        (await CheckpointDocumentsAsync()).Single(document => document["checkpoint_id"] == checkpoint.CheckpointId);

    private static void AssertUniqueAndGapFree(IReadOnlyCollection<long> sequences) =>
        Assert.Equal(Enumerable.Range(1, sequences.Count).Select(value => (long)value), sequences.Order());

    /// <summary>
    /// Creates the collection before a race gated on the loser's retry. Created implicitly by the first save instead,
    /// the loser's counter upsert gets no immediate WriteConflict (implicit collection creation defers the conflict
    /// to commit), so the loser never retries, its retry signal never fires and the winner waits out its hang guard.
    /// With the collection already there, the loser's upsert conflicts at once and retries.
    /// </summary>
    private Task CreateCollectionForAGatedRaceAsync() => _db.EnsureCollectionAsync(CollectionName);

    /// <summary>
    /// A settable fake clock used to prove sequence allocation is independent of timestamp ordering, without a
    /// real sleep: <see cref="Read"/> is passed as the store's injected "now" provider.
    /// </summary>
    private sealed class MutableClock(DateTimeOffset initial)
    {
        public DateTimeOffset Now { get; set; } = initial;

        public DateTimeOffset Read() => Now;
    }
}
