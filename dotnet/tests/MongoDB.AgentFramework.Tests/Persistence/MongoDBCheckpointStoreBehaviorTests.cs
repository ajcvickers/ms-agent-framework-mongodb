using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Security.Cryptography;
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

        MongoDBCheckpointRecord created = await store.SaveCheckpointAsync("session-1", "checkpoint-1", payload);

        Assert.Equal(1L, created.Sequence);
        BsonDocument stored = (await _db.DocumentsAsync(CollectionName)).Single(document => document["doc_type"] == "checkpoint");
        Assert.Equal(MongoDBCheckpointStore.SchemaVersion, stored["schema_version"].AsInt32);

        // Stored as a document people can read.
        Assert.Equal("pending_approval", stored["checkpoint"]["kind"].AsString);
        Assert.Equal(9007199254740993L, stored["checkpoint"]["bigInt"].AsInt64);

        // The framework's JSON must round-trip exactly, including a bigint beyond double precision and a decimal's
        // trailing zeros: it is opaque, framework-internal state such as pending-approval/resumption data.
        MongoDBCheckpointRecord? loaded = await store.LoadCheckpointAsync("session-1", "checkpoint-1");
        Assert.NotNull(loaded);
        Assert.Equal("9007199254740993", loaded!.Payload.GetProperty("bigInt").GetRawText());
        Assert.Equal("1.50000", loaded.Payload.GetProperty("trailingZero").GetRawText());
        Assert.Equal("pending_approval", loaded.Payload.GetProperty("kind").GetString());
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

        await store.SaveCheckpointAsync("session-text", "checkpoint-1", payload);
        MongoDBCheckpointRecord retried = await store.SaveCheckpointAsync("session-text", "checkpoint-1", payload);

        Assert.Equal(1L, retried.Sequence);
        Assert.Equal(json, retried.Payload.GetRawText());
        Assert.Equal(json, Assert.Single(await CheckpointDocumentsAsync())["checkpoint"].AsString);
        Assert.Equal(json, (await store.LoadCheckpointAsync("session-text", "checkpoint-1"))!.Payload.GetRawText());
    }

    [Fact]
    public async Task ACheckpointTooLargeAsADocumentIsStoredAsJsonText()
    {
        // About 4 MB of JSON and over 16 MiB as a BSON array.
        JsonElement payload = JsonSerializer.SerializeToElement(new { v = Enumerable.Repeat(1, 2_000_000).ToArray() });

        await CreateStore().SaveCheckpointAsync("session-numbers", "checkpoint-1", payload);

        BsonDocument stored = Assert.Single(await CheckpointDocumentsAsync());
        Assert.True(payload.GetRawText() == stored["checkpoint"].AsString);
    }

    [Fact]
    public async Task SaveWithIdenticalRetryConvergesWithoutConflictOrNewSequence()
    {
        var store = CreateStore();
        JsonElement payload = JsonSerializer.SerializeToElement("same-payload");

        MongoDBCheckpointRecord first = await store.SaveCheckpointAsync("session-2", "checkpoint-1", payload);
        MongoDBCheckpointRecord retry = await store.SaveCheckpointAsync("session-2", "checkpoint-1", payload);

        Assert.Equal(first.Sequence, retry.Sequence);
        Assert.Single(await CheckpointDocumentsAsync());
    }

    [Fact]
    public async Task SaveWithConflictingPayloadThrowsConcurrencyException()
    {
        var store = CreateStore();

        await store.SaveCheckpointAsync("session-3", "checkpoint-1", JsonSerializer.SerializeToElement("first"));

        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            store.SaveCheckpointAsync("session-3", "checkpoint-1", JsonSerializer.SerializeToElement("second")));
    }

    [Fact]
    public async Task SaveWithConflictingParentThrowsConcurrencyException()
    {
        var store = CreateStore();
        JsonElement payload = JsonSerializer.SerializeToElement("value");

        await store.SaveCheckpointAsync("session-4", "root", payload);
        await store.SaveCheckpointAsync("session-4", "child", payload, parentCheckpointId: "root");

        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            store.SaveCheckpointAsync("session-4", "child", payload, parentCheckpointId: "different-root"));
    }

    [Fact]
    public async Task TenantAndWorkflowScopesAreIsolatedForTheSameSessionAndCheckpointId()
    {
        var tenantAStore = CreateStore(tenantId: "tenant-a");
        var tenantBStore = CreateStore(tenantId: "tenant-b");
        JsonElement payload = JsonSerializer.SerializeToElement("value");

        await tenantAStore.SaveCheckpointAsync("shared-session", "shared-checkpoint", payload);

        MongoDBCheckpointRecord? crossTenant =
            await tenantBStore.LoadCheckpointAsync("shared-session", "shared-checkpoint");
        MongoDBCheckpointRecord? sameTenant =
            await tenantAStore.LoadCheckpointAsync("shared-session", "shared-checkpoint");

        Assert.Null(crossTenant);
        Assert.NotNull(sameTenant);
    }

    [Fact]
    public async Task LoadNeverReturnsADocumentWhoseStoredTenantDiffersFromTheStoresTenant()
    {
        var store = CreateStore(tenantId: "tenant-a");
        await store.SaveCheckpointAsync("session-scope-fields", "cp-1", JsonSerializer.SerializeToElement("value"));

        // The document id is a hash of the scope, but the stored scope fields are checked too: a document whose
        // tenant_id no longer matches (edited by hand, or migrated wrongly) is never served to this tenant.
        UpdateResult rewritten = await _db.Collection(CollectionName).UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("doc_type", "checkpoint"),
            Builders<BsonDocument>.Update.Set("tenant_id", "tenant-b"));
        Assert.Equal(1, rewritten.ModifiedCount);

        Assert.Null(await store.LoadCheckpointAsync("session-scope-fields", "cp-1"));
    }

    [Fact]
    public async Task SequenceIsMonotonicAcrossSavesRegardlessOfTimestampOrder()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var store = CreateStore(clock: clock.Read);
        JsonElement payload = JsonSerializer.SerializeToElement("value");

        MongoDBCheckpointRecord first = await store.SaveCheckpointAsync("session-5", "cp-1", payload);

        // The clock moves backward for the second save; sequence allocation must still be strictly increasing
        // because it is driven by an atomic counter, never by the (now out-of-order) timestamp.
        clock.Now -= TimeSpan.FromDays(1);
        MongoDBCheckpointRecord second = await store.SaveCheckpointAsync("session-5", "cp-2", payload);

        Assert.True(second.Sequence > first.Sequence);
        Assert.True(second.CreatedAt < first.CreatedAt);
    }

    [Fact]
    public async Task GetLatestCheckpointAsyncReturnsHighestSequenceNotNewestTimestamp()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var store = CreateStore(clock: clock.Read);
        JsonElement payload = JsonSerializer.SerializeToElement("value");

        await store.SaveCheckpointAsync("session-6", "cp-1", payload);
        clock.Now -= TimeSpan.FromDays(1);
        MongoDBCheckpointRecord second = await store.SaveCheckpointAsync("session-6", "cp-2", payload);

        MongoDBCheckpointRecord? latest = await store.GetLatestCheckpointAsync("session-6");

        Assert.NotNull(latest);
        Assert.Equal(second.CheckpointId, latest!.CheckpointId);
    }

    [Fact]
    public async Task ListCheckpointsAsyncReturnsAscendingSequenceOrderAcrossStablePages()
    {
        var store = CreateStore();
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        for (int i = 0; i < 5; i++)
        {
            await store.SaveCheckpointAsync("session-7", $"cp-{i}", payload);
        }

        Assert.Equal(["cp-0", "cp-1", "cp-2", "cp-3", "cp-4"], await ListAllAsync(store, "session-7", limit: 2));
    }

    [Fact]
    public async Task ListingQueriesProjectThePayloadOutAndStillReturnTheSameResults()
    {
        var writer = CreateStore();
        // Payloads big enough that downloading them would be the dominant cost of a listing.
        JsonElement big = JsonSerializer.SerializeToElement(new string('x', 200_000));
        var rootExpiry = new DateTimeOffset(2090, 1, 2, 3, 4, 5, TimeSpan.Zero);
        await writer.SaveCheckpointAsync("session-proj", "root", big, expiresAt: rootExpiry);
        await writer.SaveCheckpointAsync("session-proj", "child-a", big, parentCheckpointId: "root");
        await writer.SaveCheckpointAsync("session-proj", "child-b", big, parentCheckpointId: "root");

        var recorder = new CommandRecorder { DatabaseName = _db.Name };
        using MongoClient client = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        var store = CreateStore(collection: client.GetDatabase(_db.Name).GetCollection<BsonDocument>(CollectionName));

        IEnumerable<CheckpointInfo> all = await store.RetrieveIndexAsync("session-proj");
        IEnumerable<CheckpointInfo> children = await store.RetrieveIndexAsync(
            "session-proj", withParent: new CheckpointInfo("session-proj", "root"));
        MongoDBCheckpointPage firstPage = await store.ListCheckpointsAsync("session-proj", limit: 2);
        MongoDBCheckpointPage secondPage = await store.ListCheckpointsAsync(
            "session-proj", limit: 2, firstPage.ContinuationToken);

        Assert.Equal(["root", "child-a", "child-b"], all.Select(info => info.CheckpointId));
        Assert.Equal(["child-a", "child-b"], children.Select(info => info.CheckpointId));
        Assert.Equal(["root", "child-a"], firstPage.Items.Select(item => item.CheckpointId));
        Assert.Equal(["child-b"], secondPage.Items.Select(item => item.CheckpointId));
        // The summary fields the projection keeps still arrive: the expiry set on the root, and a creation time.
        Assert.Equal(rootExpiry, firstPage.Items[0].ExpiresAt);
        Assert.Null(firstPage.Items[1].ExpiresAt);
        Assert.All(firstPage.Items, item => Assert.NotEqual(default, item.CreatedAt));
        Assert.Equal(
            ["root", "root"],
            secondPage.Items.Concat(firstPage.Items).Where(item => item.ParentCheckpointId is not null)
                .Select(item => item.ParentCheckpointId!));

        // Every find the listings sent carries an inclusion projection without the payload field.
        List<BsonDocument> finds = FindCommands(recorder).ToList();
        Assert.NotEmpty(finds);
        Assert.All(finds, find =>
        {
            Assert.True(find.Contains("projection"), "a listing find has no projection: " + find);
            BsonDocument projection = find["projection"].AsBsonDocument;
            Assert.False(projection.Contains("checkpoint"), find.ToString());
            Assert.True(projection.Contains("sequence"), find.ToString());
        });
        // The paging finds need the whole summary (and the schema marker); the max-sequence find needs only the sequence.
        string[] summaryFields =
            ["session_id", "checkpoint_id", "parent_checkpoint_id", "sequence", "created_at", "expires_at", "schema_version"];
        Assert.Contains(finds, find => summaryFields.All(field => find["projection"].AsBsonDocument.Contains(field)));
        // The max-sequence find (the only one with limit 1) projects exactly the sequence and nothing else.
        List<BsonDocument> maxSequenceFinds = finds.Where(find => find["limit"] == 1).ToList();
        Assert.NotEmpty(maxSequenceFinds);
        Assert.All(maxSequenceFinds, find =>
            Assert.Equal(new BsonDocument { { "sequence", 1 }, { "_id", 0 } }, find["projection"].AsBsonDocument));
    }

    [Fact]
    public async Task ContinuationTokenFromADifferentScopeIsRejected()
    {
        var storeA = CreateStore(tenantId: "tenant-a");
        var storeB = CreateStore(tenantId: "tenant-b");
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        for (int i = 0; i < 3; i++)
        {
            await storeA.SaveCheckpointAsync("session-8", $"cp-{i}", payload);
        }

        MongoDBCheckpointPage firstPage = await storeA.ListCheckpointsAsync("session-8", limit: 1);
        Assert.NotNull(firstPage.ContinuationToken);

        await Assert.ThrowsAsync<MongoDBConfigurationException>(() =>
            storeB.ListCheckpointsAsync("session-8", limit: 1, firstPage.ContinuationToken));
    }

    [Fact]
    public async Task PagingTheSameSessionFromTwoTenantsNeverReturnsTheOtherTenantsCheckpoints()
    {
        var storeA = CreateStore(tenantId: "tenant-a");
        var storeB = CreateStore(tenantId: "tenant-b");
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        for (int i = 0; i < 5; i++)
        {
            // Interleaved, so each tenant's checkpoints sit between the other's in insertion order.
            await storeA.SaveCheckpointAsync("shared-session", $"a-{i}", payload);
            await storeB.SaveCheckpointAsync("shared-session", $"b-{i}", payload);
        }

        Assert.Equal(10, (await CheckpointDocumentsAsync()).Count);
        Assert.Equal(["a-0", "a-1", "a-2", "a-3", "a-4"], await ListAllAsync(storeA, "shared-session", limit: 2));
        Assert.Equal(["b-0", "b-1", "b-2", "b-3", "b-4"], await ListAllAsync(storeB, "shared-session", limit: 2));
        Assert.Equal("a-4", (await storeA.GetLatestCheckpointAsync("shared-session"))!.CheckpointId);
        Assert.Equal(
            ["a-0", "a-1", "a-2", "a-3", "a-4"],
            (await storeA.RetrieveIndexAsync("shared-session")).Select(info => info.CheckpointId));
    }

    [Fact]
    public async Task TamperedContinuationTokenIsRejected()
    {
        var store = CreateStore();
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        for (int i = 0; i < 3; i++)
        {
            await store.SaveCheckpointAsync("session-9", $"cp-{i}", payload);
        }

        MongoDBCheckpointPage firstPage = await store.ListCheckpointsAsync("session-9", limit: 1);
        string[] parts = firstPage.ContinuationToken!.Split('.');

        // Flip the first signature character: every bit of it is significant (the last base64url character of a
        // 32-byte signature carries two padding bits, so changing only those could leave the decoded bytes intact).
        string tampered = parts[0] + "." + (parts[1][0] == 'A' ? 'B' : 'A') + parts[1][1..];

        await Assert.ThrowsAsync<MongoDBConfigurationException>(() =>
            store.ListCheckpointsAsync("session-9", limit: 1, tampered));
    }

    [Fact]
    public async Task DeleteCheckpointAsyncRemovesTheDocumentAndIsIdempotent()
    {
        var store = CreateStore();
        await store.SaveCheckpointAsync("session-10", "cp-1", JsonSerializer.SerializeToElement("value"));

        Assert.True(await store.DeleteCheckpointAsync("session-10", "cp-1"));
        Assert.Null(await store.LoadCheckpointAsync("session-10", "cp-1"));
        Assert.Empty(await CheckpointDocumentsAsync());
        Assert.False(await store.DeleteCheckpointAsync("session-10", "cp-1"));
    }

    [Fact]
    public async Task LoadCheckpointAsyncReturnsNullWhenAbsent()
    {
        var store = CreateStore();

        Assert.Null(await store.LoadCheckpointAsync("session-11", "missing"));
    }

    [Fact]
    public async Task SaveCheckpointAsyncWithIncompatibleSchemaVersionThrowsMappingException()
    {
        var store = CreateStore();
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        await store.SaveCheckpointAsync("session-12", "cp-1", payload);

        // Rewrite the stored document directly in the real collection, as a future schema version would leave it.
        UpdateResult rewritten = await _db.Collection(CollectionName).UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("doc_type", "checkpoint"),
            Builders<BsonDocument>.Update.Set("schema_version", 999));
        Assert.Equal(1, rewritten.ModifiedCount);

        await Assert.ThrowsAsync<MongoDBMappingException>(() => store.LoadCheckpointAsync("session-12", "cp-1"));
        await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            store.SaveCheckpointAsync("session-12", "cp-1", payload));
        await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            store.SaveCheckpointAsync("session-12", "cp-1", JsonSerializer.SerializeToElement("other")));
    }

    [Fact]
    public async Task BranchedLineageTracksMultipleChildrenOfTheSameParent()
    {
        var store = CreateStore();
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        await store.SaveCheckpointAsync("session-13", "root", payload);
        await store.SaveCheckpointAsync("session-13", "branch-a", payload, parentCheckpointId: "root");
        await store.SaveCheckpointAsync("session-13", "branch-b", payload, parentCheckpointId: "root");

        IEnumerable<CheckpointInfo> children =
            await store.RetrieveIndexAsync("session-13", withParent: new CheckpointInfo("session-13", "root"));

        Assert.Equal(["branch-a", "branch-b"], children.Select(child => child.CheckpointId).Order(StringComparer.Ordinal));
    }

    [Fact]
    [FreshDatabase("It creates the store's indexes, which the shared database's structure check would report.")]
    public async Task EnsureIndexesAsyncCreatesTheRequiredRegularAndTtlIndexesAndValidateIndexesAsyncSucceeds()
    {
        var store = CreateStore(defaultExpiration: TimeSpan.FromDays(1));

        IReadOnlyList<string> created = await store.EnsureIndexesAsync();

        Assert.Contains("checkpoint_identity_lookup", created);
        Assert.Contains("checkpoint_sequence_lookup", created);
        Assert.Contains("checkpoint_expiration_ttl", created);
        await store.ValidateIndexesAsync();
    }

    [Fact]
    public async Task SaveCheckpointAsyncAppliesDefaultExpirationWhenNoneIsExplicitlyProvided()
    {
        // A whole-second timestamp avoids a spurious mismatch against the BSON DateTime round-trip, which
        // truncates to millisecond precision (DateTimeOffset.UtcNow carries sub-millisecond ticks).
        var now = DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var store = CreateStore(defaultExpiration: TimeSpan.FromHours(2), clock: () => now);

        MongoDBCheckpointRecord created =
            await store.SaveCheckpointAsync("session-14", "cp-1", JsonSerializer.SerializeToElement("value"));

        Assert.Equal(now + TimeSpan.FromHours(2), created.ExpiresAt);
        BsonDocument stored = Assert.Single(await CheckpointDocumentsAsync());
        Assert.Equal((now + TimeSpan.FromHours(2)).UtcDateTime, stored["expires_at"].ToUniversalTime());
    }

    [Fact]
    public async Task SaveCheckpointAsyncLeavesExpiresAtNullWhenNoDefaultOrExplicitExpiryIsConfigured()
    {
        var store = CreateStore();

        MongoDBCheckpointRecord created =
            await store.SaveCheckpointAsync("session-15", "cp-1", JsonSerializer.SerializeToElement("value"));

        Assert.Null(created.ExpiresAt);
        BsonDocument stored = Assert.Single(await CheckpointDocumentsAsync());
        Assert.True(stored["expires_at"].IsBsonNull);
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
    public async Task ConcurrentSaveCheckpointAsyncCallsAllocateSequenceAndAreListedInCommitOrder()
    {
        await CreateCollectionForAGatedRaceAsync();
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        var writerBRetrying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<MongoDBCheckpointRecord>? writerB = null;
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName));
        var store = CreateStore(collection: injector.Collection);
        injector
            // Writer A has allocated its sequence inside its transaction and is about to insert. Start writer B,
            // which contends for the same counter document, and hold A here until B's first attempt has been
            // rejected by the real server and B is retrying, so the ordering below reflects real contention.
            .OnCall("InsertOneAsync", 1, async () =>
            {
                writerB = Task.Run(() => store.SaveCheckpointAsync("session-interleave", "writer-b", payload));
                await HangGuard.WaitAsync(writerBRetrying.Task, "writer B's retry (call 3 to FindOneAndUpdateAsync)");
            })
            // Counter increments: #1 is writer A's, #2 is writer B's first attempt (it conflicts with A's
            // uncommitted increment), #3 is writer B's retry.
            .OnCall("FindOneAndUpdateAsync", 3, () =>
            {
                writerBRetrying.SetResult();
                return Task.CompletedTask;
            });

        MongoDBCheckpointRecord recordA = await store.SaveCheckpointAsync("session-interleave", "writer-a", payload);
        MongoDBCheckpointRecord recordB = await writerB!;

        Assert.Equal(1L, recordA.Sequence);
        Assert.Equal(2L, recordB.Sequence);
        AssertUniqueAndGapFree([recordA.Sequence, recordB.Sequence]);
        Assert.True(injector.CallCount("FindOneAndUpdateAsync") >= 3);

        MongoDBCheckpointPage page = await store.ListCheckpointsAsync("session-interleave", limit: 10);
        Assert.Equal(["writer-a", "writer-b"], page.Items.Select(item => item.CheckpointId));
    }

    [Fact]
    public async Task ManyConcurrentSavesGetUniqueGapFreeSequencesListedInSequenceOrder()
    {
        var store = CreateStore();
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        const int Writers = 8;

        MongoDBCheckpointRecord[] records = await Task.WhenAll(Enumerable.Range(0, Writers).Select(i =>
            Task.Run(() => store.SaveCheckpointAsync("session-many-writers", $"writer-{i}", payload))));

        AssertUniqueAndGapFree(records.Select(record => record.Sequence).ToArray());
        IEnumerable<string> bySequence =
            records.OrderBy(record => record.Sequence).Select(record => record.CheckpointId);
        Assert.Equal(bySequence, await ListAllAsync(store, "session-many-writers", limit: 3));
    }

    [Fact]
    public async Task ConcurrentFirstSavesOfTheSameIdConvergeOnOneDocumentWithoutBurningASequence()
    {
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        (MongoDBCheckpointRecord winner, Task<MongoDBCheckpointRecord> loser) =
            await RaceTwoFirstSavesAsync("session-race", "same-id", payload, payload);

        // The loser's pre-check ran while the winner was uncommitted, so it could only converge through the real
        // duplicate-key error its own insert got after the winner committed.
        MongoDBCheckpointRecord converged = await loser;

        Assert.Equal(1L, winner.Sequence);
        Assert.Equal(1L, converged.Sequence);
        Assert.Equal("same-id", converged.CheckpointId);
        Assert.Single(await CheckpointDocumentsAsync());

        MongoDBCheckpointRecord next =
            await CreateStore().SaveCheckpointAsync("session-race", "next", payload);
        Assert.Equal(2L, next.Sequence);
    }

    [Fact]
    public async Task ConcurrentFirstSavesOfTheSameIdWithDifferentPayloadsLeaveOneDocumentAndOneConflict()
    {
        (MongoDBCheckpointRecord winner, Task<MongoDBCheckpointRecord> loser) = await RaceTwoFirstSavesAsync(
            "session-race-conflict",
            "same-id",
            JsonSerializer.SerializeToElement("winner"),
            JsonSerializer.SerializeToElement("loser"));

        MongoDBConcurrencyException conflict = await Assert.ThrowsAsync<MongoDBConcurrencyException>(() => loser);

        Assert.Equal(1L, winner.Sequence);
        MongoException duplicate = Assert.IsAssignableFrom<MongoException>(conflict.InnerException);
        Assert.Contains("E11000", duplicate.Message, StringComparison.Ordinal);
        BsonDocument stored = Assert.Single(await CheckpointDocumentsAsync());
        Assert.Equal("\"winner\"", stored["checkpoint"].AsString);   // not an object, so stored as its JSON text
    }

    [Fact]
    public async Task ASaveWhoseInsertFailsAfterReachingTheServerIsRolledBackAndBurnsNoSequence()
    {
        var lostReply = new MongoClientException("lost reply");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailAfter("InsertOneAsync", 1, lostReply);
        var store = CreateStore(collection: injector.Collection);
        JsonElement payload = JsonSerializer.SerializeToElement("value");

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(() =>
            store.SaveCheckpointAsync("session-rollback", "cp-1", payload));

        Assert.Same(lostReply, exception.InnerException);
        // The insert reached the server inside the transaction; the failure aborted it, so neither the checkpoint
        // nor the counter increment committed.
        Assert.Empty(await _db.DocumentsAsync(CollectionName));

        MongoDBCheckpointRecord retried = await store.SaveCheckpointAsync("session-rollback", "cp-1", payload);
        Assert.Equal(1L, retried.Sequence);
        Assert.Single(await CheckpointDocumentsAsync());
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
            var store = CreateStore(collection: collection);

            MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(() =>
                store.SaveCheckpointAsync("session-standalone", "cp-1", JsonSerializer.SerializeToElement("value")));

            // The store's own pre-check has already connected, so the driver knows the server is standalone and
            // refuses the transaction itself; the server's code-20 error is never reached.
            Assert.IsType<NotSupportedException>(exception.InnerException);
            Assert.Empty(await collection.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync());
        }
        finally
        {
            await client.DropDatabaseAsync(databaseName);
        }
    }

    // Only the two shapes an unsupported deployment produces are capability errors (the History counterparts are in
    // TransactionUnsupportedGuardTests). On the standalone above the driver refuses before the server can reply, so
    // the server's own "no transactions" reply (code 20) and its look-alikes are injected inside the save's real
    // transaction.

    [Fact]
    public async Task CheckpointTheServersNoTransactionsReplyInsideATransactionIsACapabilityError()
    {
        MongoCommandException injected = ServerErrors.CommandFailed(
            20, "Transaction numbers are only allowed on a replica set member or mongos");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("InsertOneAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => store.SaveCheckpointAsync("s", "c", JsonSerializer.SerializeToElement("v")));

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
            () => store.SaveCheckpointAsync("s", "c", JsonSerializer.SerializeToElement("v")));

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
            () => store.SaveCheckpointAsync("s", "c", JsonSerializer.SerializeToElement("v")));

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
        JsonElement payload = JsonSerializer.SerializeToElement("value");

        // Under a naive '|'-joined-then-hashed document ID, "sess|A" + "|B" and "sess|A|" + "B" would both
        // flatten to the literal string "sess|A|B" and collide onto the same document ID.
        await store.SaveCheckpointAsync("sess|A", "|B", payload);
        await store.SaveCheckpointAsync("sess|A|", "B", payload);

        List<BsonDocument> checkpoints = await CheckpointDocumentsAsync();
        Assert.Equal(2, checkpoints.Count);
        Assert.NotNull(await store.LoadCheckpointAsync("sess|A", "|B"));
        Assert.NotNull(await store.LoadCheckpointAsync("sess|A|", "B"));

        string[] ids = checkpoints
            .Select(document => document["_id"].AsString)
            .Distinct()
            .ToArray();
        Assert.Equal(2, ids.Length);
    }

    [Fact]
    public async Task ParentLineageMatchingIsExactEvenWhenIdentifiersContainDelimiterCharacters()
    {
        var store = CreateStore();
        JsonElement payload = JsonSerializer.SerializeToElement("value");

        await store.SaveCheckpointAsync("session-lineage", "root|1", payload);
        await store.SaveCheckpointAsync("session-lineage", "root", payload);
        await store.SaveCheckpointAsync("session-lineage", "child", payload, parentCheckpointId: "root|1");

        IEnumerable<CheckpointInfo> children = await store.RetrieveIndexAsync(
            "session-lineage", withParent: new CheckpointInfo("session-lineage", "root|1"));

        Assert.Equal(["child"], children.Select(child => child.CheckpointId));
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

        Assert.Equal(new BsonDocument("doc_type", "checkpoint"), identity["partialFilterExpression"]);
        Assert.Equal(new BsonDocument("doc_type", "checkpoint"), sequence["partialFilterExpression"]);
        Assert.Equal(
            new BsonDocument { { "doc_type", "checkpoint" }, { "expires_at", new BsonDocument("$type", "date") } },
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
        // checkpoint documents from any other doc_type sharing this collection (e.g. sequence_counter) --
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
    // Blocker 5: configurable, redacted HMAC signing key for continuation tokens.
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ContinuationTokensDecodeAcrossStoreInstancesSharingTheSameSigningKeyAndScope()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        var storeA = CreateStore(signingKey: key);
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        for (int i = 0; i < 3; i++)
        {
            await storeA.SaveCheckpointAsync("session-token", $"cp-{i}", payload);
        }

        MongoDBCheckpointPage firstPage = await storeA.ListCheckpointsAsync("session-token", limit: 2);
        Assert.NotNull(firstPage.ContinuationToken);

        // A second store instance with the same key and same scope must decode the first store's token --
        // proves validity is determined by the configured secret key, not per-instance state.
        var storeB = CreateStore(signingKey: key);
        MongoDBCheckpointPage secondPage = await storeB.ListCheckpointsAsync(
            "session-token", limit: 2, continuationToken: firstPage.ContinuationToken);

        Assert.Single(secondPage.Items);
        Assert.Equal("cp-2", secondPage.Items[0].CheckpointId);
    }

    [Fact]
    public async Task ContinuationTokenIsRejectedWhenDecodedByAStoreConfiguredWithADifferentSigningKey()
    {
        var storeA = CreateStore(signingKey: RandomNumberGenerator.GetBytes(32));
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        for (int i = 0; i < 3; i++)
        {
            await storeA.SaveCheckpointAsync("session-token-2", $"cp-{i}", payload);
        }

        MongoDBCheckpointPage firstPage = await storeA.ListCheckpointsAsync("session-token-2", limit: 2);
        Assert.NotNull(firstPage.ContinuationToken);

        var storeB = CreateStore(signingKey: RandomNumberGenerator.GetBytes(32));
        await Assert.ThrowsAsync<MongoDBConfigurationException>(() =>
            storeB.ListCheckpointsAsync("session-token-2", limit: 2, continuationToken: firstPage.ContinuationToken));
    }

    [Fact]
    public async Task ConstructorClonesTheContinuationTokenSigningKeyDefensivelyAsync()
    {
        // Keep an independent copy of the original key bytes to reconstruct a second, unrelated store below --
        // this proves what the first store's *token production* actually depended on, without reaching into
        // private state.
        byte[] originalKeyBytes = (byte[])CheckpointStoreTestSigningKey.Bytes.Clone();
        byte[] callerOwnedKey = (byte[])CheckpointStoreTestSigningKey.Bytes.Clone();

        var store = CreateStore(signingKey: callerOwnedKey);

        JsonElement payload = JsonSerializer.SerializeToElement("value");
        for (int i = 0; i < 2; i++)
        {
            await store.SaveCheckpointAsync("session-defensive-copy", $"cp-{i}", payload);
        }

        // Mutate the caller's original array *after* construction. If the store had merely retained a reference
        // to this array (instead of cloning it), every continuation token it signs from this point on would be
        // signed with all-zero bytes instead of the original key material.
        Array.Clear(callerOwnedKey);

        MongoDBCheckpointPage page = await store.ListCheckpointsAsync("session-defensive-copy", limit: 1);
        Assert.NotNull(page.ContinuationToken);

        // An independent store on the same collection, constructed with a fresh copy of the *original*
        // (pre-mutation) key bytes, must still be able to decode the token the first store produced after the
        // mutation. This is only possible if the first store's internal signing key still held the original bytes --
        // i.e. it took its own defensive copy at construction rather than holding a reference to the caller-owned
        // array.
        var verifyingStore = CreateStore(signingKey: originalKeyBytes);

        MongoDBCheckpointPage decoded = await verifyingStore.ListCheckpointsAsync(
            "session-defensive-copy", limit: 1, continuationToken: page.ContinuationToken);
        Assert.Equal("cp-1", Assert.Single(decoded.Items).CheckpointId);
    }

    // ---------------------------------------------------------------------------------------------------
    // Blocker 6: stable exception wrapping for every public write/delete/read path.
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task SaveCheckpointAsyncWrapsAGenericDriverFailureAsPersistenceException()
    {
        var injected = new MongoClientException("injected");
        // The insert runs inside the save's transaction, after the sequence allocation.
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("InsertOneAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(() =>
            store.SaveCheckpointAsync("session-x", "cp-1", JsonSerializer.SerializeToElement("value")));

        Assert.Same(injected, exception.InnerException);
        // The transaction was aborted, so the counter increment did not commit either.
        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    [Fact]
    public async Task SaveCheckpointAsyncWrapsARealServerCommandErrorAsAPersistenceNotACapabilityException()
    {
        var store = CreateStore();
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        await store.SaveCheckpointAsync("session-corrupt-counter", "cp-1", payload);

        // A non-numeric sequence counter makes the next allocation's $inc fail on the server with a command error
        // (TypeMismatch) that has nothing to do with transaction support.
        UpdateResult corrupted = await _db.Collection(CollectionName).UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("doc_type", "sequence_counter"),
            Builders<BsonDocument>.Update.Set("sequence_value", "not-a-number"));
        Assert.Equal(1, corrupted.ModifiedCount);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(() =>
            store.SaveCheckpointAsync("session-corrupt-counter", "cp-2", payload));

        MongoCommandException command = Assert.IsType<MongoCommandException>(exception.InnerException);
        Assert.Equal(14, command.Code);
        Assert.Single(await CheckpointDocumentsAsync());
    }

    [Fact]
    public async Task LoadCheckpointAsyncWrapsAGenericDriverFailureAsRetrievalException()
    {
        var injected = new MongoClientException("injected");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBRetrievalException exception = await Assert.ThrowsAsync<MongoDBRetrievalException>(
            () => store.LoadCheckpointAsync("session-x", "cp-1"));

        Assert.Same(injected, exception.InnerException);
    }

    // A driver TimeoutException (server selection, connection pool) is not a MongoException. Each catch that maps one
    // is pinned below, with the exact wrapper type.

    [Fact]
    public async Task ADriverTimeoutInTheSavesPreCheckReadIsAPersistenceFailureAndWritesNothing()
    {
        var timeout = new TimeoutException("server selection");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindAsync", 1, timeout);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(() =>
            CreateStore(collection: injector.Collection)
                .SaveCheckpointAsync("session-x", "cp-1", JsonSerializer.SerializeToElement("value")));

        Assert.Same(timeout, exception.InnerException);
        Assert.Equal(["FindAsync"], injector.Calls);
        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    [Fact]
    public async Task ADriverTimeoutInTheSavesTransactionIsAPersistenceFailureAndWritesNothing()
    {
        var timeout = new TimeoutException("server selection");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("InsertOneAsync", 1, timeout);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(() =>
            CreateStore(collection: injector.Collection)
                .SaveCheckpointAsync("session-x", "cp-1", JsonSerializer.SerializeToElement("value")));

        Assert.Same(timeout, exception.InnerException);
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertOneAsync"], injector.Calls);
        // The transaction was aborted, so the counter increment did not commit either.
        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    [Fact]
    public async Task ADriverTimeoutOnDeleteIsAPersistenceFailureAndLeavesTheCheckpoint()
    {
        await CreateStore().SaveCheckpointAsync("session-x", "cp-1", JsonSerializer.SerializeToElement("value"));
        var timeout = new TimeoutException("server selection");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("DeleteOneAsync", 1, timeout);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(() =>
            CreateStore(collection: injector.Collection).DeleteCheckpointAsync("session-x", "cp-1"));

        Assert.Same(timeout, exception.InnerException);
        Assert.Equal(["DeleteOneAsync"], injector.Calls);
        Assert.Single(await CheckpointDocumentsAsync());
    }

    [Theory]
    [InlineData("load", 1)]
    [InlineData("latest", 1)]
    [InlineData("list", 1)]
    [InlineData("index", 1)] // RetrieveIndexAsync's upper-bound lookup
    [InlineData("index", 2)] // its first page
    public async Task ADriverTimeoutOnAReadIsARetrievalFailure(string read, int failingFind)
    {
        await CreateStore().SaveCheckpointAsync("session-x", "cp-1", JsonSerializer.SerializeToElement("value"));
        var timeout = new TimeoutException("server selection");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindAsync", failingFind, timeout);
        var store = CreateStore(collection: injector.Collection);

        MongoDBRetrievalException exception = await Assert.ThrowsAsync<MongoDBRetrievalException>(() => read switch
        {
            "load" => (Task)store.LoadCheckpointAsync("session-x", "cp-1"),
            "latest" => store.GetLatestCheckpointAsync("session-x"),
            "list" => store.ListCheckpointsAsync("session-x", limit: 10),
            _ => store.RetrieveIndexAsync("session-x").AsTask(),
        });

        Assert.Same(timeout, exception.InnerException);
        Assert.Equal(Enumerable.Repeat("FindAsync", failingFind), injector.Calls);
    }

    [Fact]
    public async Task ADriverTimeoutWhileProvisioningOrValidatingIndexesIsAPersistenceOrRetrievalFailure()
    {
        // The index calls go through the collection's index manager, which FaultInjector doesn't wrap; a real client
        // with no server behind it gets the driver's own server-selection TimeoutException instead.
        var store = CreateStore(collection: LazyCollection.Create());

        MongoDBPersistenceException ensure =
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => store.EnsureIndexesAsync());
        Assert.IsType<TimeoutException>(ensure.InnerException);

        MongoDBRetrievalException validate =
            await Assert.ThrowsAsync<MongoDBRetrievalException>(() => store.ValidateIndexesAsync());
        Assert.IsType<TimeoutException>(validate.InnerException);
    }

    [Fact]
    public async Task ListCheckpointsAsyncWrapsAGenericDriverFailureAsRetrievalException()
    {
        var injected = new MongoClientException("injected");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBRetrievalException exception = await Assert.ThrowsAsync<MongoDBRetrievalException>(
            () => store.ListCheckpointsAsync("session-x", limit: 10));

        Assert.Same(injected, exception.InnerException);
    }

    [Fact]
    public async Task GetLatestCheckpointAsyncWrapsAGenericDriverFailureAsRetrievalException()
    {
        var injected = new MongoClientException("injected");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBRetrievalException exception = await Assert.ThrowsAsync<MongoDBRetrievalException>(
            () => store.GetLatestCheckpointAsync("session-x"));

        Assert.Same(injected, exception.InnerException);
    }

    [Fact]
    public async Task DeleteCheckpointAsyncWrapsAGenericDriverFailureAsPersistenceException()
    {
        await CreateStore().SaveCheckpointAsync("session-x", "cp-1", JsonSerializer.SerializeToElement("value"));
        var injected = new MongoClientException("injected");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("DeleteOneAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => store.DeleteCheckpointAsync("session-x", "cp-1"));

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
        // The save's first call is its pre-check for an existing checkpoint, before any session or transaction.
        // (A hang inside the transaction strands it on the server: R-053 part 1. The cancellation test below
        // covers that path.)
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName)).Hang("FindAsync", 1);
        var store = CreateStore(persistenceTimeout: timeout, collection: injector.Collection);
        var clock = new FakeTimeProvider();
        store.TimeProvider = clock;
        DateTimeOffset start = clock.GetUtcNow();

        // JsonCheckpointStore.CreateCheckpointAsync -- the actual framework hook -- accepts no
        // CancellationToken parameter at all; this proves PersistenceTimeout is still enforced purely from
        // configuration, not merely when a caller happens to pass a token through the richer facade.
        Task<CheckpointInfo> create =
            store.CreateCheckpointAsync("session-timeout", JsonSerializer.SerializeToElement("value")).AsTask();
        await injector.WaitUntilReachedAsync("FindAsync", 1, create);

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => clock.RunAsync(() => create));
        Assert.True(clock.GetUtcNow() - start >= timeout);
        Assert.Equal(["FindAsync"], injector.Calls);
        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    [Fact]
    public async Task LoadCheckpointAsyncAppliesRetrievalTimeoutEvenWithNoCallerCancellationToken()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(30);
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName)).Hang("FindAsync", 1);
        var store = CreateStore(retrievalTimeout: timeout, collection: injector.Collection);
        var clock = new FakeTimeProvider();
        store.TimeProvider = clock;
        DateTimeOffset start = clock.GetUtcNow();

        Task<MongoDBCheckpointRecord?> load = store.LoadCheckpointAsync("session-x", "cp-1");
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
    public async Task CancellingASaveWhileItHoldsItsSessionEndsTheCallAndAFreshStoreThenSaves()
    {
        // A client with its own server-session pool (a distinct application name), so no other test can take the
        // server session the cancelled save leaves behind.
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(MongoTestEnvironment.Uri);
        settings.ApplicationName = $"checkpoint-cancel-{Guid.NewGuid():N}";
        using var client = new MongoClient(settings);
        IMongoCollection<BsonDocument> collection =
            client.GetDatabase(_db.Name).GetCollection<BsonDocument>(CollectionName);
        FaultInjector injector = FaultInjector.Over(collection).Hang("InsertOneAsync", 1);
        var store = CreateStore(collection: injector.Collection);
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        using var caller = new CancellationTokenSource();

        // The save has started its session and transaction and allocated a sequence; the insert hangs until the
        // caller cancels.
        Task<MongoDBCheckpointRecord> save =
            store.SaveCheckpointAsync("session-cancelled", "cp-1", payload, cancellationToken: caller.Token);
        await injector.WaitUntilReachedAsync("InsertOneAsync", 1, save);
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => save);
        Assert.Empty(await _db.DocumentsAsync(CollectionName));

        // The fresh store shares the client, so its transaction reuses the pooled server session, which ends the
        // transaction the cancelled save left open. MongoDBCheckpointStoreCancelStrandingTests covers a client with
        // another pool. The guard is a hang guard, not a sleep.
        using var guard = new CancellationTokenSource(HangGuard.DefaultTimeout);
        try
        {
            MongoDBCheckpointRecord saved = await CreateStore(collection: collection)
                .SaveCheckpointAsync("session-cancelled", "cp-1", payload, cancellationToken: guard.Token);
            Assert.Equal(1L, saved.Sequence);
        }
        catch (OperationCanceledException) when (guard.IsCancellationRequested)
        {
            Assert.Fail(
                $"The fresh store's save did not finish within {HangGuard.DefaultTimeout.TotalSeconds} s; the cancelled " +
                "save's transaction may still be open on the server.");
        }

        Assert.Single(await CheckpointDocumentsAsync());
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
        await writer.SaveCheckpointAsync("session-index-timeout", "cp-1", payload);
        await writer.SaveCheckpointAsync("session-index-timeout", "cp-2", payload);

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
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        await writer.SaveCheckpointAsync(SessionId, "cp-before-1", payload);
        await writer.SaveCheckpointAsync(SessionId, "cp-before-2", payload);

        // As soon as RetrieveIndexAsync's page fetch begins (its second FindAsync call, right after the
        // upper-bound snapshot lookup is the first), commit additional checkpoints through a second store --
        // simulating a writer that keeps committing new checkpoints while this enumeration is already in
        // progress. Because the snapshot upper bound was already captured, these late checkpoints must never
        // appear in the result, even though they are committed before the page query reaches the server.
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName)).OnCall("FindAsync", 2, async () =>
        {
            await writer.SaveCheckpointAsync(SessionId, "cp-after-1", payload);
            await writer.SaveCheckpointAsync(SessionId, "cp-after-2", payload);
        });
        var reader = CreateStore(collection: injector.Collection);

        CheckpointInfo[] index = (await reader.RetrieveIndexAsync(SessionId)).ToArray();

        Assert.Equal(["cp-before-1", "cp-before-2"], index.Select(info => info.CheckpointId));
        Assert.DoesNotContain(index, info => info.CheckpointId.StartsWith("cp-after-", StringComparison.Ordinal));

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
        JsonElement payload = JsonSerializer.SerializeToElement("value");

        // RetrieveIndexAsync pages internally in batches of 1,000; seeding one more than that forces a genuine
        // second internal page fetch (not merely a second call for a single small page).
        const int InitialCount = 1_001;
        for (int i = 0; i < InitialCount; i++)
        {
            await writer.SaveCheckpointAsync(SessionId, $"cp-{i:D5}", payload);
        }

        // Call 1 is the upper-bound snapshot lookup, call 2 is the first (1,000-item) page, call 3 is the
        // second (1-item) page. Committing new checkpoints exactly when call 3 begins proves they are excluded
        // from *this* enumeration's second page even though they exist in the collection by the time that
        // page's query actually executes.
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName)).OnCall("FindAsync", 3, async () =>
        {
            await writer.SaveCheckpointAsync(SessionId, "cp-late-1", payload);
            await writer.SaveCheckpointAsync(SessionId, "cp-late-2", payload);
        });
        var reader = CreateStore(collection: injector.Collection);

        CheckpointInfo[] index = (await reader.RetrieveIndexAsync(SessionId)).ToArray();

        Assert.Equal(3, injector.CallCount("FindAsync"));
        Assert.Equal(InitialCount, index.Length);
        Assert.DoesNotContain(index, info => info.CheckpointId.StartsWith("cp-late-", StringComparison.Ordinal));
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

    [Fact]
    public async Task SaveWithConflictingPayloadExceptionMessageExcludesScopedIdentifiers()
    {
        const string SentinelTenantId = "sentinel-tenant-6a1b3c9d";
        const string SentinelSessionId = "sentinel-session-3f9a2b6c";
        const string SentinelCheckpointId = "sentinel-checkpoint-71d0e5aa";
        const string SentinelParentId = "sentinel-parent-9c4d8e12";
        var store = CreateStore(tenantId: SentinelTenantId);
        JsonElement payload = JsonSerializer.SerializeToElement("value");

        await store.SaveCheckpointAsync(
            SentinelSessionId, SentinelCheckpointId, payload, parentCheckpointId: SentinelParentId);

        MongoDBConcurrencyException exception = await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            store.SaveCheckpointAsync(
                SentinelSessionId,
                SentinelCheckpointId,
                JsonSerializer.SerializeToElement("different-value"),
                parentCheckpointId: SentinelParentId));

        Assert.DoesNotContain(SentinelSessionId, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SentinelCheckpointId, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SentinelParentId, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SentinelTenantId, exception.Message, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------------------------------------
    // Branches the doubles never reached (R-050): continuation-token edges, index validation, duplicate keys,
    // schema gates and error mapping, all against the real server.
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ContinuationTokenFromAnotherSessionInTheSameScopeIsRejected()
    {
        var store = CreateStore();
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        for (int i = 0; i < 3; i++)
        {
            await store.SaveCheckpointAsync("session-token-a", $"a-{i}", payload);
            await store.SaveCheckpointAsync("session-token-b", $"b-{i}", payload);
        }

        MongoDBCheckpointPage firstPage = await store.ListCheckpointsAsync("session-token-a", limit: 1);
        Assert.NotNull(firstPage.ContinuationToken);

        // Same store, key and scope, so the signature verifies; only the session inside the token rejects it.
        // Accepted, it would page session B from session A's position.
        await Assert.ThrowsAsync<MongoDBConfigurationException>(() =>
            store.ListCheckpointsAsync("session-token-b", limit: 1, firstPage.ContinuationToken));
    }

    [Theory]
    [InlineData("")]
    [InlineData("no-separator")]
    [InlineData("a.b.c")]
    public async Task MalformedContinuationTokensAreRejected(string token)
    {
        var store = CreateStore();
        await store.SaveCheckpointAsync("session-malformed", "cp-1", JsonSerializer.SerializeToElement("value"));

        await Assert.ThrowsAsync<MongoDBConfigurationException>(() =>
            store.ListCheckpointsAsync("session-malformed", limit: 10, token));
    }

    [Fact]
    public async Task AValidContinuationTokenWithAnExtraPartIsRejected()
    {
        var store = CreateStore();
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        for (int i = 0; i < 3; i++)
        {
            await store.SaveCheckpointAsync("session-extra-part", $"cp-{i}", payload);
        }

        string token = (await store.ListCheckpointsAsync("session-extra-part", limit: 1)).ContinuationToken!;

        // The first two parts still verify; only the part count rejects it.
        await Assert.ThrowsAsync<MongoDBConfigurationException>(() =>
            store.ListCheckpointsAsync("session-extra-part", limit: 1, token + ".extra"));
    }

    [Fact]
    public async Task AContinuationTokenThatIsNotBase64UrlIsRejectedAsInvalid()
    {
        var store = CreateStore();
        await store.SaveCheckpointAsync("session-malformed", "cp-1", JsonSerializer.SerializeToElement("value"));

        MongoDBConfigurationException exception = await Assert.ThrowsAsync<MongoDBConfigurationException>(() =>
            store.ListCheckpointsAsync("session-malformed", limit: 10, "!!!!.!!!!"));

        Assert.IsType<FormatException>(exception.InnerException);
    }

    [Fact]
    public async Task AContinuationTokenWithATruncatedSignatureIsRejected()
    {
        var store = CreateStore();
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        for (int i = 0; i < 3; i++)
        {
            await store.SaveCheckpointAsync("session-truncated", $"cp-{i}", payload);
        }

        string[] parts = (await store.ListCheckpointsAsync("session-truncated", limit: 1)).ContinuationToken!.Split('.');

        // Still valid base64url, but it decodes to fewer bytes than an HMAC-SHA256 signature.
        await Assert.ThrowsAsync<MongoDBConfigurationException>(() =>
            store.ListCheckpointsAsync("session-truncated", limit: 1, parts[0] + "." + parts[1][..^4]));
    }

    [Fact]
    public async Task ListCheckpointsAsyncAcceptsTheSmallestAndLargestLimits()
    {
        var store = CreateStore();
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        await store.SaveCheckpointAsync("session-limits", "cp-1", payload);
        await store.SaveCheckpointAsync("session-limits", "cp-2", payload);

        MongoDBCheckpointPage smallest = await store.ListCheckpointsAsync("session-limits", limit: 1);
        MongoDBCheckpointPage largest = await store.ListCheckpointsAsync("session-limits", limit: 10_000);

        Assert.Equal(["cp-1"], smallest.Items.Select(item => item.CheckpointId));
        Assert.NotNull(smallest.ContinuationToken);
        Assert.Equal(["cp-1", "cp-2"], largest.Items.Select(item => item.CheckpointId));
        Assert.Null(largest.ContinuationToken);
    }

    [Fact]
    public async Task GetLatestCheckpointAsyncReturnsNullForASessionWithNoCheckpointsInScope()
    {
        var store = CreateStore(tenantId: "tenant-a");
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        await store.SaveCheckpointAsync("session-with-checkpoints", "cp-1", payload);
        await CreateStore(tenantId: "tenant-b").SaveCheckpointAsync("session-other-tenant", "cp-1", payload);

        Assert.Null(await store.GetLatestCheckpointAsync("session-empty"));
        Assert.Null(await store.GetLatestCheckpointAsync("session-other-tenant"));
    }

    [Fact]
    [FreshDatabase("It needs the indexes to be absent, then creates and drops them.")]
    public async Task ValidateIndexesAsyncReportsEachMissingRequiredIndexByName()
    {
        var store = CreateStore();

        // No collection at all: the real server reports no indexes.
        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => store.ValidateIndexesAsync());

        foreach (string name in new[]
                 { "checkpoint_identity_lookup", "checkpoint_sequence_lookup", "checkpoint_expiration_ttl" })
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
                PartialFilterExpression = new BsonDocument("doc_type", "checkpoint"),
            }));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => store.ValidateIndexesAsync());

        // The required definition passes again, so the rejection came from the uniqueness alone.
        await _db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(
            keys,
            new CreateIndexOptions<BsonDocument>
            {
                Name = "checkpoint_identity_lookup",
                Unique = true,
                PartialFilterExpression = new BsonDocument("doc_type", "checkpoint"),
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
            PartialFilterExpression = new BsonDocument("doc_type", "checkpoint"),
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
            { "doc_type", "checkpoint" },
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
    public async Task ACheckpointOfAnotherSchemaVersionCanBeDeleted()
    {
        var store = CreateStore();
        await store.SaveCheckpointAsync("session-delete-schema", "cp-1", JsonSerializer.SerializeToElement("value"));
        await SetCheckpointFieldAsync("schema_version", 999);

        Assert.True(await store.DeleteCheckpointAsync("session-delete-schema", "cp-1"));

        Assert.DoesNotContain(await _db.DocumentsAsync(CollectionName), document => document["doc_type"] == "checkpoint");
    }

    [Fact]
    public async Task ListLatestAndIndexReadsReportAnIncompatibleSchemaAsAMappingException()
    {
        var store = CreateStore();
        await store.SaveCheckpointAsync("session-read-schema", "cp-1", JsonSerializer.SerializeToElement("value"));
        await SetCheckpointFieldAsync("schema_version", 999);

        // The exact type: the mapping exception is never re-wrapped as a retrieval failure.
        await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            store.ListCheckpointsAsync("session-read-schema", limit: 10));
        await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            store.GetLatestCheckpointAsync("session-read-schema"));
        await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            store.RetrieveIndexAsync("session-read-schema").AsTask());
    }

    [Fact]
    public async Task AStoredPayloadThatIsNotJsonIsReportedAsAMappingException()
    {
        var store = CreateStore();
        await store.SaveCheckpointAsync("session-corrupt-payload", "cp-1", JsonSerializer.SerializeToElement("value"));

        await SetCheckpointFieldAsync("checkpoint", 42);
        await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            store.LoadCheckpointAsync("session-corrupt-payload", "cp-1"));

        await SetCheckpointFieldAsync("checkpoint", "{not json");
        MongoDBMappingException exception = await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            store.LoadCheckpointAsync("session-corrupt-payload", "cp-1"));
        Assert.IsAssignableFrom<JsonException>(exception.InnerException);
    }

    [Fact]
    public async Task RetrieveIndexAsyncWrapsAGenericDriverFailureAsRetrievalException()
    {
        await CreateStore().SaveCheckpointAsync("session-x", "cp-1", JsonSerializer.SerializeToElement("value"));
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
    public async Task ASaveWhosePreCheckReadFailsIsAPersistenceFailureAndWritesNothing()
    {
        var injected = new MongoClientException("injected");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(() =>
            store.SaveCheckpointAsync("session-x", "cp-1", JsonSerializer.SerializeToElement("value")));

        Assert.Same(injected, exception.InnerException);
        Assert.Equal(["FindAsync"], injector.Calls);
        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    [Fact]
    public async Task DeleteCheckpointAsyncWithAnUnacknowledgedWriteConcernFailsRatherThanGuessTheResult()
    {
        await CreateStore().SaveCheckpointAsync("session-w0", "cp-1", JsonSerializer.SerializeToElement("value"));
        var store = CreateStore(
            collection: _db.Collection(CollectionName).WithWriteConcern(WriteConcern.Unacknowledged));

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(() =>
            store.DeleteCheckpointAsync("session-w0", "cp-1"));

        Assert.Null(exception.InnerException);
    }

    [Fact]
    public async Task ASaveWhoseIdIsTakenByADocumentOutsideTheScopeConflictsOnTheRealDuplicateKeyAndBurnsNoSequence()
    {
        var store = CreateStore(tenantId: "tenant-a");
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        await store.SaveCheckpointAsync("session-moved", "cp-1", payload);

        // Hand-edit the stored tenant. The _id (a hash of the original scope) stays, so the store's pre-check no longer
        // sees the document but its insert still collides with it.
        await SetCheckpointFieldAsync("tenant_id", "tenant-b");
        byte[] before = await StoredCheckpointBytesAsync();

        MongoDBConcurrencyException conflict = await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            store.SaveCheckpointAsync("session-moved", "cp-1", payload));

        MongoException duplicate = Assert.IsAssignableFrom<MongoException>(conflict.InnerException);
        Assert.Contains("E11000", duplicate.Message, StringComparison.Ordinal);
        Assert.Equal(before, await StoredCheckpointBytesAsync());
        BsonDocument counter = (await _db.DocumentsAsync(CollectionName))
            .Single(document => document["doc_type"] == "sequence_counter");
        Assert.Equal(1L, counter["sequence_value"].ToInt64());
    }

    [Fact]
    public async Task ARetryConvergesOnlyWhenItsParentIsExactlyTheStoredParent()
    {
        var store = CreateStore();
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        await store.SaveCheckpointAsync("session-parent-retry", "root", payload);
        MongoDBCheckpointRecord orphan = await store.SaveCheckpointAsync("session-parent-retry", "orphan", payload);
        MongoDBCheckpointRecord child =
            await store.SaveCheckpointAsync("session-parent-retry", "child", payload, parentCheckpointId: "root");

        // Stored without a parent, retried with one; stored with a parent, retried without.
        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            store.SaveCheckpointAsync("session-parent-retry", "orphan", payload, parentCheckpointId: "root"));
        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            store.SaveCheckpointAsync("session-parent-retry", "child", payload));

        Assert.Equal(
            orphan.Sequence,
            (await store.SaveCheckpointAsync("session-parent-retry", "orphan", payload)).Sequence);
        Assert.Equal(
            child.Sequence,
            (await store.SaveCheckpointAsync("session-parent-retry", "child", payload, parentCheckpointId: "root")).Sequence);
        Assert.Equal(3, (await CheckpointDocumentsAsync()).Count);
    }

    [Fact]
    public async Task AnExplicitExpiryOverridesTheDefaultExpiration()
    {
        var now = DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var store = CreateStore(defaultExpiration: TimeSpan.FromHours(2), clock: () => now);
        DateTimeOffset explicitExpiry = now + TimeSpan.FromMinutes(5);

        MongoDBCheckpointRecord created = await store.SaveCheckpointAsync(
            "session-explicit-expiry", "cp-1", JsonSerializer.SerializeToElement("value"), expiresAt: explicitExpiry);

        Assert.Equal(explicitExpiry, created.ExpiresAt);
        Assert.Equal(
            explicitExpiry.UtcDateTime,
            Assert.Single(await CheckpointDocumentsAsync())["expires_at"].ToUniversalTime());
    }

    [Fact]
    [FreshDatabase("It creates two collections of its own (via_database, via_client), which would change the shared structure.")]
    public async Task DatabaseAndClientConstructorsUseTheNamedCollectionAndLeaveTheClientCallerOwned()
    {
        var options = new MongoDBCheckpointStoreOptions
        {
            WorkflowId = "workflow",
            ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
        };
        var viaDatabase = new MongoDBCheckpointStore(_db.Database, "via_database", options);
        var viaClient = new MongoDBCheckpointStore(_db.Client, _db.Name, "via_client", options);
        JsonElement payload = JsonSerializer.SerializeToElement("value");

        await viaDatabase.SaveCheckpointAsync("session-ctor", "from-database", payload);
        await viaClient.SaveCheckpointAsync("session-ctor", "from-client", payload);
        Assert.False(viaDatabase.OwnsClient);
        Assert.False(viaClient.OwnsClient);
        await viaDatabase.DisposeAsync();
        await viaClient.DisposeAsync();

        // Both stores are disposed and the caller's client still works.
        Assert.Equal(
            "from-database",
            (await _db.DocumentsAsync("via_database")).Single(d => d["doc_type"] == "checkpoint")["checkpoint_id"].AsString);
        Assert.Equal(
            "from-client",
            (await _db.DocumentsAsync("via_client")).Single(d => d["doc_type"] == "checkpoint")["checkpoint_id"].AsString);
    }

    [Fact]
    [FreshDatabase("It creates a TTL index and runs the server-wide fast TTL monitor, which would delete neighbours' documents.")]
    public async Task TtlIndexExpiresCheckpointsOnARealServer()
    {
        var store = CreateStore();
        JsonElement payload = JsonSerializer.SerializeToElement("value");
        DateTimeOffset past = DateTimeOffset.UtcNow.AddMinutes(-1);
        await store.SaveCheckpointAsync("session-ttl", "expired", payload, expiresAt: past);
        await store.SaveCheckpointAsync("session-ttl", "unexpired", payload, expiresAt: DateTimeOffset.UtcNow.AddDays(1));
        await store.SaveCheckpointAsync("session-ttl", "no-expiry", payload);
        // Another kind of document in the same collection with an expired date: outside the index's checkpoint-only
        // partial filter, so never reaped.
        await _db.Collection(CollectionName).InsertOneAsync(
            new BsonDocument { { "doc_type", "other" }, { "expires_at", past.UtcDateTime } });
        FilterDefinition<BsonDocument> expired = Builders<BsonDocument>.Filter.Eq("checkpoint_id", "expired");

        // Counted before the TTL index exists, so no monitor pass (the other TTL test may be running it fast) can have
        // removed it yet; from here on only the index can.
        Assert.Equal(1, await _db.Collection(CollectionName).CountDocumentsAsync(expired));
        await store.EnsureIndexesAsync();
        await FastTtlMonitor.WaitUntilDeletedAsync(_db.Client, _db.Collection(CollectionName), expired);

        List<BsonDocument> remaining = await _db.DocumentsAsync(CollectionName);
        Assert.Equal(
            ["no-expiry", "unexpired"],
            remaining.Where(d => d["doc_type"] == "checkpoint").Select(d => d["checkpoint_id"].AsString)
                .Order(StringComparer.Ordinal));
        Assert.Single(remaining, d => d["doc_type"] == "sequence_counter");
        Assert.Single(remaining, d => d["doc_type"] == "other");
    }

    private MongoDBCheckpointStore CreateStore(
        string? tenantId = null,
        TimeSpan? defaultExpiration = null,
        Func<DateTimeOffset>? clock = null,
        byte[]? signingKey = null,
        TimeSpan? persistenceTimeout = null,
        IMongoCollection<BsonDocument>? collection = null,
        TimeSpan? retrievalTimeout = null)
    {
        var options = new MongoDBCheckpointStoreOptions
        {
            TenantId = tenantId,
            WorkflowId = "workflow",
            DefaultExpiration = defaultExpiration,
            ContinuationTokenSigningKey = signingKey ?? CheckpointStoreTestSigningKey.Bytes,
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
        (await _db.DocumentsAsync(CollectionName)).Where(document => document["doc_type"] == "checkpoint").ToList();

    /// <summary>The single stored checkpoint's BSON bytes, to prove a rejected call left it untouched.</summary>
    private async Task<byte[]> StoredCheckpointBytesAsync() => Assert.Single(await CheckpointDocumentsAsync()).ToBson();

    /// <summary>Rewrites one field of the single stored checkpoint in the real collection.</summary>
    private async Task SetCheckpointFieldAsync(string field, BsonValue value)
    {
        UpdateResult result = await _db.Collection(CollectionName).UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("doc_type", "checkpoint"),
            Builders<BsonDocument>.Update.Set(field, value));
        Assert.Equal(1, result.ModifiedCount);
    }

    private static async Task<List<string>> ListAllAsync(MongoDBCheckpointStore store, string sessionId, int limit)
    {
        var seen = new List<string>();
        string? token = null;
        do
        {
            MongoDBCheckpointPage page = await store.ListCheckpointsAsync(sessionId, limit, token);
            seen.AddRange(page.Items.Select(item => item.CheckpointId));
            token = page.ContinuationToken;
        } while (token is not null);

        return seen;
    }

    private static void AssertUniqueAndGapFree(IReadOnlyCollection<long> sequences) =>
        Assert.Equal(Enumerable.Range(1, sequences.Count).Select(value => (long)value), sequences.Order());

    /// <summary>
    /// Two stores save the same checkpoint id of a fresh session. The first (the winner) is held inside its
    /// transaction, after its counter increment and before its insert, until the second (the loser) has passed its
    /// pre-check (nothing committed yet), been rejected once by the real server on the counter document and is
    /// retrying. The winner then commits; the loser's retry hits the real duplicate key. Returns the winner's record
    /// and the loser's still-running save.
    /// </summary>
    private async Task<(MongoDBCheckpointRecord Winner, Task<MongoDBCheckpointRecord> Loser)> RaceTwoFirstSavesAsync(
        string sessionId,
        string checkpointId,
        JsonElement winnerPayload,
        JsonElement loserPayload)
    {
        await CreateCollectionForAGatedRaceAsync();
        var loserRetrying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FaultInjector loserInjector = FaultInjector.Over(_db.Collection(CollectionName))
            .OnCall("FindOneAndUpdateAsync", 2, () =>
            {
                loserRetrying.SetResult();
                return Task.CompletedTask;
            });
        var loserStore = CreateStore(collection: loserInjector.Collection);
        Task<MongoDBCheckpointRecord>? loser = null;
        FaultInjector winnerInjector = FaultInjector.Over(_db.Collection(CollectionName))
            .OnCall("InsertOneAsync", 1, async () =>
            {
                loser = Task.Run(() => loserStore.SaveCheckpointAsync(sessionId, checkpointId, loserPayload));
                await HangGuard.WaitAsync(loserRetrying.Task, "the loser's retry (call 2 to FindOneAndUpdateAsync)");
            });

        MongoDBCheckpointRecord winner = await CreateStore(collection: winnerInjector.Collection)
            .SaveCheckpointAsync(sessionId, checkpointId, winnerPayload);
        return (winner, loser!);
    }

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
