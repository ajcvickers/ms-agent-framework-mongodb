using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.Persistence;

[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
public sealed class MongoDBAgentSessionStoreBehaviorTests : IAsyncLifetime
{
    private const string CollectionName = "sessions";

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
    public async Task SessionStateRoundTripsLosslesslyIncludingUnknownValues()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        var bag = new AgentSessionStateBag();
        bag.SetValue("counter", (object)42);
        bag.SetValue("flag", (object)true);
        bag.SetValue("nested", new Dictionary<string, object?> { ["a"] = 1, ["b"] = "two", ["c"] = null });
        bag.SetValue("array", new[] { 1, 2, 3 });
        bag.SetValue(
            "unknown_future_field",
            (object)JsonDocument.Parse(
                """
                {"kind":"future","payload":[1,"two",false,null],"bigInt":9007199254740993,"trailingZero":1.50000}
                """).RootElement);

        MongoDBAgentSessionRecord created = await store.CreateAsync(
            new("session-1"),
            new TestSession(bag),
            agent);

        Assert.StartsWith("1.", created.Version, StringComparison.Ordinal);
        BsonDocument stored = Assert.Single(await DocumentsAsync());
        Assert.Equal(MongoDBAgentSessionStore.SchemaVersion, stored["schema_version"].AsInt32);
        Assert.False(stored.Contains("framework_version"));

        // Stored as a document people can read, and exact: a bigint beyond double precision and a decimal's trailing
        // zeros are kept.
        BsonDocument state = Assert.IsType<BsonDocument>(stored["session"]);
        Assert.Equal(42, state["counter"].AsInt32);
        Assert.Equal("two", state["nested"]["b"].AsString);
        Assert.Equal(9007199254740993L, state["unknown_future_field"]["bigInt"].AsInt64);
        Assert.Equal("1.50000", state["unknown_future_field"]["trailingZero"].AsDecimal128.ToString());

        MongoDBAgentSessionRecord? loaded = await store.GetAsync(new("session-1"), agent);
        Assert.NotNull(loaded);
        AgentSessionStateBag restored = loaded!.Session.StateBag;
        Assert.Equal(42, ((JsonElement)restored.GetValue<object>("counter")!).GetInt32());
        Assert.True(((JsonElement)restored.GetValue<object>("flag")!).GetBoolean());
        Assert.Equal([1, 2, 3], restored.GetValue<int[]>("array")!);
        var unknown = (JsonElement)restored.GetValue<object>("unknown_future_field")!;
        Assert.Equal("future", unknown.GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Array, unknown.GetProperty("payload").ValueKind);
        Assert.Equal(4, unknown.GetProperty("payload").GetArrayLength());
        Assert.Equal("9007199254740993", unknown.GetProperty("bigInt").GetRawText());
        Assert.Equal("1.50000", unknown.GetProperty("trailingZero").GetRawText());
    }

    [Fact]
    public async Task StateADocumentCannotGiveBackIsStoredAsJsonTextAndReadsBackExactly()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        static TestSession Session()
        {
            var bag = new AgentSessionStateBag();
            bag.SetValue("odd", (object)JsonDocument.Parse("""{"n":1e300}""").RootElement);
            return new TestSession(bag);
        }

        await store.CreateAsync(new("session-text"), Session(), agent);
        MongoDBAgentSessionRecord retried = await store.CreateAsync(new("session-text"), Session(), agent);

        Assert.StartsWith("1.", retried.Version, StringComparison.Ordinal);
        BsonDocument stored = Assert.Single(await DocumentsAsync());
        Assert.Contains("\"n\":1e300", Assert.IsType<BsonString>(stored["session"]).Value, StringComparison.Ordinal);
        MongoDBAgentSessionRecord? loaded = await store.GetAsync(new("session-text"), agent);
        var odd = (JsonElement)loaded!.Session.StateBag.GetValue<object>("odd")!;
        Assert.Equal("1e300", odd.GetProperty("n").GetRawText());

        // A set replaces the text with a document once the state allows one.
        await store.SetAsync(new("session-text"), new TestSession(), agent);
        Assert.IsType<BsonDocument>(Assert.Single(await DocumentsAsync())["session"]);
    }

    [Fact]
    public async Task ASnapshotTooLargeAsADocumentIsStoredAsJsonText()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        int[] numbers = Enumerable.Repeat(1, 2_000_000).ToArray();   // about 4 MB of JSON and over 16 MiB as a BSON array
        var bag = new AgentSessionStateBag();
        bag.SetValue("numbers", numbers);

        MongoDBAgentSessionRecord created = await store.CreateAsync(new("session-numbers"), new TestSession(bag), agent);
        await store.SetAsync(new("session-numbers"), new TestSession(bag), agent, expectedVersion: created.Version);

        Assert.IsType<BsonString>(Assert.Single(await DocumentsAsync())["session"]);
        MongoDBAgentSessionRecord? loaded = await store.GetAsync(new("session-numbers"), agent);
        Assert.True(numbers.AsSpan().SequenceEqual(loaded!.Session.StateBag.GetValue<int[]>("numbers")));
    }

    [Fact]
    public async Task TenantAndUserScopesAreIsolatedForTheSameSessionId()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();

        await store.CreateAsync(new("shared-id", tenantId: "tenant-a"), new TestSession(), agent);

        MongoDBAgentSessionRecord? crossTenant = await store.GetAsync(new("shared-id", tenantId: "tenant-b"), agent);
        MongoDBAgentSessionRecord? crossUser =
            await store.GetAsync(new("shared-id", "user-2", "tenant-a"), agent);
        MongoDBAgentSessionRecord? sameTenant = await store.GetAsync(new("shared-id", tenantId: "tenant-a"), agent);

        Assert.Null(crossTenant);
        Assert.Null(crossUser);
        Assert.NotNull(sameTenant);
        Assert.Equal(1, (await DocumentsAsync()).Count(document => document["session_id"] == "shared-id"));
    }

    [Fact]
    public async Task OneStoreNeverListsTheSessionsOfAnotherUserOrTenant()
    {
        (string? User, string? Tenant)[] owners =
        [
            ("user-1", "tenant-a"),
            ("user-2", "tenant-a"),
            ("user-1", "tenant-b"),
            (null, "tenant-a"),
            ("user-1", null),
            (null, null),
        ];
        MongoDBAgentSessionStore store = CreateStore();
        var agent = new FakeSessionAgent();
        List<string>[] expected = owners.Select(_ => new List<string>()).ToArray();

        // Interleaved writes: every owner has some ids that every other owner also uses and some of its own, so each
        // page boundary falls among other owners' documents.
        for (int round = 0; round < 4; round++)
        {
            for (int o = 0; o < owners.Length; o++)
            {
                string sessionId = round % 2 == 0 ? $"shared-{round}" : $"own-{round}-{o}";
                await store.CreateAsync(new(sessionId, owners[o].User, owners[o].Tenant), new TestSession(), agent);
                expected[o].Add(sessionId);
            }
        }

        Assert.Equal(owners.Length * 4, (await DocumentsAsync()).Count);
        for (int o = 0; o < owners.Length; o++)
        {
            Assert.Equal(
                expected[o].Order(StringComparer.Ordinal),
                (await ListAllAsync(store, limit: 2, owners[o].User, owners[o].Tenant)).Order(StringComparer.Ordinal));
            for (int other = 0; other < owners.Length; other++)
            {
                if (other != o)
                {
                    Assert.Null(await store.GetAsync(
                        new($"own-1-{other}", owners[o].User, owners[o].Tenant), agent));
                }
            }
        }
    }

    [Fact]
    public async Task ALoadedSessionHasTheCallersIdentityWhateverWasStored()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        var caller = new MongoDBSessionIdentity("identity", "caller", "tenant");
        var session = new TestSession();
        var someoneElse = new MongoDBSessionIdentity("other", "someone-else");
        session.SetMongoDBIdentity(someoneElse);

        MongoDBAgentSessionRecord created = await store.CreateAsync(caller, session, agent);
        MongoDBAgentSessionRecord updated = await store.SetAsync(caller, session, agent);
        MongoDBAgentSessionRecord? loaded = await store.GetAsync(caller, agent);

        Assert.Equal(caller, created.Session.GetMongoDBIdentity());
        Assert.Equal(caller, updated.Session.GetMongoDBIdentity());
        Assert.Equal(caller, loaded!.Session.GetMongoDBIdentity());
        // The caller's own object is not touched.
        Assert.Equal(someoneElse, session.GetMongoDBIdentity());
    }

    [Fact]
    public async Task ASessionStoredWithoutAnIdentityIsLoadedWithTheCallers()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        await store.CreateAsync(new("identity", "caller"), new TestSession(), agent);

        MongoDBAgentSessionRecord? loaded = await store.GetAsync(new("identity", "caller"), agent);

        Assert.Equal(new MongoDBSessionIdentity("identity", "caller"), loaded!.Session.GetMongoDBIdentity());
    }

    [Fact]
    public async Task CreateWithIdenticalRetryConvergesWithoutConflict()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        var bag = new AgentSessionStateBag();
        bag.SetValue("value", "same");
        var session = new TestSession(bag);

        MongoDBAgentSessionRecord first = await store.CreateAsync(new("session-2"), session, agent);
        MongoDBAgentSessionRecord retry = await store.CreateAsync(new("session-2"), new TestSession(bag), agent);

        Assert.Equal(first.Version, retry.Version);
        Assert.Single(await DocumentsAsync());
    }

    [Fact]
    public async Task CreateWithConflictingContentThrowsConcurrencyException()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        var firstBag = new AgentSessionStateBag();
        firstBag.SetValue("value", "first");
        var secondBag = new AgentSessionStateBag();
        secondBag.SetValue("value", "second");

        await store.CreateAsync(new("session-3"), new TestSession(firstBag), agent);

        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            store.CreateAsync(new("session-3"), new TestSession(secondBag), agent));
    }

    [Fact]
    public async Task ACreateThatBuiltItsCandidateBeforeAnotherStoreStoredTheSameIdConvergesOnTheStoredDocument()
    {
        var bag = new AgentSessionStateBag();
        bag.SetValue("value", "same");

        // The loser's clock is a minute ahead, so its own candidate has a different CreatedAt (BSON keeps only
        // milliseconds, and two real clocks a fraction of a millisecond apart could otherwise tie).
        var loserClock = new MutableClock(DateTimeOffset.UtcNow.AddMinutes(1));
        (MongoDBAgentSessionRecord winner, Task<MongoDBAgentSessionRecord> loser) =
            await RaceTwoCreatesAsync("session-race", bag, bag, loserClock.Read);
        MongoDBAgentSessionRecord converged = await loser;

        Assert.StartsWith("1.", winner.Version, StringComparison.Ordinal);
        Assert.StartsWith("1.", converged.Version, StringComparison.Ordinal);
        // The loser returns the winner's persisted document, not its own candidate (whose timestamps differ).
        Assert.Equal(winner.CreatedAt, converged.CreatedAt);
        Assert.True(winner.CreatedAt < loserClock.Now, "the loser's own candidate would have a later CreatedAt");
        BsonDocument stored = Assert.Single(await DocumentsAsync());
        Assert.Equal(winner.CreatedAt.UtcDateTime, stored["created_at"].ToUniversalTime());
    }

    [Fact]
    public async Task ACreateThatBuiltItsCandidateBeforeAnotherStoreStoredTheSameIdWithDifferentContentConflicts()
    {
        var winnerBag = new AgentSessionStateBag();
        winnerBag.SetValue("value", "winner");
        var loserBag = new AgentSessionStateBag();
        loserBag.SetValue("value", "loser");

        (MongoDBAgentSessionRecord winner, Task<MongoDBAgentSessionRecord> loser) =
            await RaceTwoCreatesAsync("session-race-conflict", winnerBag, loserBag);

        // Never the driver's duplicate-key error itself: the store wraps it.
        MongoDBConcurrencyException conflict = await Assert.ThrowsAsync<MongoDBConcurrencyException>(() => loser);
        MongoWriteException duplicate = Assert.IsType<MongoWriteException>(conflict.InnerException);
        Assert.Equal(ServerErrorCategory.DuplicateKey, duplicate.WriteError.Category);

        Assert.StartsWith("1.", winner.Version, StringComparison.Ordinal);
        BsonDocument stored = Assert.Single(await DocumentsAsync());
        Assert.Contains(
            "winner",
            stored["session"].ToJson(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetAsyncWithoutExpectedVersionUpsertsUnconditionally()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();

        MongoDBAgentSessionRecord created = await store.SetAsync(new("session-4"), new TestSession(), agent);
        MongoDBAgentSessionRecord replaced = await store.SetAsync(new("session-4"), new TestSession(), agent);

        Assert.StartsWith("1.", created.Version, StringComparison.Ordinal);
        Assert.StartsWith("2.", replaced.Version, StringComparison.Ordinal);
        BsonDocument stored = Assert.Single(await DocumentsAsync());
        Assert.Equal(2L, stored["version"].AsInt64);
    }

    [Fact]
    public async Task SetAsyncWithMatchingExpectedVersionAppliesCompareAndSwap()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        MongoDBAgentSessionRecord created = await store.CreateAsync(new("session-5"), new TestSession(), agent);

        MongoDBAgentSessionRecord updated = await store.SetAsync(
            new("session-5"),
            new TestSession(),
            agent,
            expectedVersion: created.Version);

        Assert.StartsWith("2.", updated.Version, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetAsyncWithStaleExpectedVersionThrowsConcurrencyException()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        var firstUpdateBag = new AgentSessionStateBag();
        firstUpdateBag.SetValue("value", "first-update");
        var conflictingBag = new AgentSessionStateBag();
        conflictingBag.SetValue("value", "conflicting-update");
        MongoDBAgentSessionRecord created = await store.CreateAsync(new("session-6"), new TestSession(), agent);
        await store.SetAsync(new("session-6"), new TestSession(firstUpdateBag), agent, expectedVersion: created.Version);

        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            store.SetAsync(new("session-6"), new TestSession(conflictingBag), agent, expectedVersion: created.Version));

        BsonDocument stored = Assert.Single(await DocumentsAsync());
        Assert.Equal(2L, stored["version"].AsInt64);
        Assert.Contains(
            "first-update",
            stored["session"].ToJson(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetAsyncRetryWithSameContentAfterCasSuccessConverges()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        var bag = new AgentSessionStateBag();
        bag.SetValue("value", "converge");
        MongoDBAgentSessionRecord created = await store.CreateAsync(new("session-7"), new TestSession(bag), agent);

        MongoDBAgentSessionRecord updated = await store.SetAsync(
            new("session-7"),
            new TestSession(bag),
            agent,
            expectedVersion: created.Version);

        // Simulate a retried caller resending the exact same write with the pre-update expected version.
        MongoDBAgentSessionRecord retried = await store.SetAsync(
            new("session-7"),
            new TestSession(bag),
            agent,
            expectedVersion: created.Version);

        Assert.Equal(updated.Version, retried.Version);
        Assert.Equal(2L, Assert.Single(await DocumentsAsync())["version"].AsInt64);
    }

    [Fact]
    public async Task DeleteWithoutExpectedVersionIsIdempotentWhenAbsent()
    {
        var store = CreateStore();

        bool deleted = await store.DeleteAsync(new("missing-session"));

        Assert.False(deleted);
    }

    [Fact]
    public async Task DeleteRemovesMatchingSessionAndReturnsTrue()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        await store.CreateAsync(new("session-8"), new TestSession(), agent);

        bool deleted = await store.DeleteAsync(new("session-8"));

        Assert.True(deleted);
        Assert.Empty(await DocumentsAsync());
        Assert.False(await store.DeleteAsync(new("session-8")));
    }

    [Fact]
    public async Task DeleteWithStaleExpectedVersionThrowsConcurrencyException()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        await store.CreateAsync(new("session-9"), new TestSession(), agent);

        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            store.DeleteAsync(new("session-9"), expectedVersion: "99.a-save-nobody-made"));
        Assert.Single(await DocumentsAsync());
    }

    [Fact]
    public async Task RetentionPopulatesExpiresAtWhenNotExplicitlyProvided()
    {
        var store = CreateStore(defaultExpiration: TimeSpan.FromMinutes(30));
        var agent = new FakeSessionAgent();

        MongoDBAgentSessionRecord created = await store.CreateAsync(new("session-10"), new TestSession(), agent);

        Assert.NotNull(created.ExpiresAt);
        Assert.True(created.ExpiresAt > DateTimeOffset.UtcNow);
        BsonDocument stored = Assert.Single(await DocumentsAsync());
        Assert.Equal(created.ExpiresAt!.Value.UtcDateTime, stored["expires_at"].ToUniversalTime());
    }

    [Fact]
    public async Task NoExpirationConfiguredLeavesExpiresAtNull()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();

        MongoDBAgentSessionRecord created = await store.CreateAsync(new("session-11"), new TestSession(), agent);

        Assert.Null(created.ExpiresAt);
        Assert.Equal(BsonNull.Value, Assert.Single(await DocumentsAsync())["expires_at"]);
    }

    [Fact]
    public async Task ExplicitExpiresAtOverridesRetention()
    {
        var store = CreateStore(defaultExpiration: TimeSpan.FromMinutes(30));
        var agent = new FakeSessionAgent();
        // BSON DateTime has millisecond precision; truncate to match the stored/round-tripped value.
        DateTimeOffset explicitExpiry = DateTimeOffset.FromUnixTimeMilliseconds(
            DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds());

        MongoDBAgentSessionRecord created = await store.CreateAsync(
            new("session-12"),
            new TestSession(),
            agent,
            expiresAt: explicitExpiry);

        Assert.Equal(explicitExpiry, created.ExpiresAt);
        Assert.Equal(explicitExpiry.UtcDateTime, Assert.Single(await DocumentsAsync())["expires_at"].ToUniversalTime());
    }

    [Fact]
    public async Task ListAsyncReturnsTheMostRecentlySavedSessionsFirst()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture));
        var store = CreateStore(clock: clock.Read);
        var agent = new FakeSessionAgent();
        foreach (string id in new[] { "b", "c", "a" })
        {
            await store.CreateAsync(new(id), new TestSession(), agent);
            clock.Now += TimeSpan.FromMinutes(1);
        }

        // Saving the oldest one again makes it the most recent.
        await store.SetAsync(new("b"), new TestSession(), agent);

        MongoDBAgentSessionPage firstPage = await store.ListAsync(null, limit: 2);
        MongoDBAgentSessionPage secondPage =
            await store.ListAsync(null, limit: 2, continuationToken: firstPage.ContinuationToken);

        Assert.Equal(["b", "a"], firstPage.Items.Select(item => item.SessionId));
        // A query string without a value arrives as an empty token.
        Assert.Equal(
            ["b", "a"],
            (await store.ListAsync(null, limit: 2, continuationToken: "")).Items.Select(item => item.SessionId));
        Assert.NotNull(firstPage.ContinuationToken);
        Assert.Equal(["c"], secondPage.Items.Select(item => item.SessionId));
        Assert.Null(secondPage.ContinuationToken);
    }

    [Fact]
    public async Task ListAsyncPagesThroughSessionsSavedInTheSameMillisecondWithoutLossOrRepeats()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture));
        var store = CreateStore(clock: clock.Read);
        var agent = new FakeSessionAgent();
        await store.CreateAsync(new("z-older"), new TestSession(), agent);
        clock.Now += TimeSpan.FromMilliseconds(1);
        // Ids a token has to carry unharmed: the separator, whitespace and characters outside ASCII.
        string[] tied = ["a:1", " b", "c", "d\u00e9", "e"];
        foreach (string id in tied)
        {
            await store.CreateAsync(new(id), new TestSession(), agent);
        }

        foreach (int limit in new[] { 1, 2, 3, 6 })
        {
            Assert.Equal(["e", "d\u00e9", "c", "a:1", " b", "z-older"], await ListAllAsync(store, limit));
        }
    }

    [Fact]
    public async Task UnsupportedSchemaVersionIsRejectedWithActionableException()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        await store.CreateAsync(new("session-13"), new TestSession(), agent);
        await SetStoredFieldAsync("schema_version", 999);

        await Assert.ThrowsAsync<MongoDBMappingException>(() => store.GetAsync(new("session-13"), agent));
    }

    // The server does not repeat an upsert that loses the race to insert, so the store has to.
    [Fact]
    public async Task SetsWithoutAnExpectedVersionNeverConflictWithEachOther()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();

        for (int round = 0; round < 20; round++)
        {
            var identity = new MongoDBSessionIdentity($"raced-{round}");
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.SetAsync(identity, new TestSession(), agent)));

            Assert.StartsWith("8.", (await store.GetAsync(identity, agent))!.Version, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task FieldsThisPackageDoesNotKnowAreIgnored()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        await store.CreateAsync(new("session-14"), new TestSession(), agent);
        await SetStoredFieldAsync("framework_version", 999);

        Assert.NotNull(await store.GetAsync(new("session-14"), agent));
    }

    [Fact]
    [FreshDatabase("It creates the store's indexes, which the shared database's structure check would report.")]
    public async Task EnsureAndValidateIndexesRoundTripSucceeds()
    {
        var store = CreateStore();

        await store.EnsureIndexesAsync();
        await store.ValidateIndexesAsync();

        List<BsonDocument> indexes = await (await _db.Collection(CollectionName).Indexes.ListAsync()).ToListAsync();
        Assert.Equal(
            ["_id_", "session_expiration_ttl", "session_recent", "session_scope_lookup"],
            indexes.Select(index => index["name"].AsString).Order(StringComparer.Ordinal));
        BsonDocument lookup = indexes.Single(index => index["name"] == "session_scope_lookup");
        Assert.Equal(new BsonDocument { { "scope_discriminator", 1 }, { "session_id", 1 } }, lookup["key"]);
        Assert.True(lookup["unique"].AsBoolean);
        BsonDocument recent = indexes.Single(index => index["name"] == "session_recent");
        Assert.Equal(
            new BsonDocument { { "scope_discriminator", 1 }, { "updated_at", 1 }, { "session_id", 1 } }, recent["key"]);
        BsonDocument ttl = indexes.Single(index => index["name"] == "session_expiration_ttl");
        Assert.Equal(0, ttl["expireAfterSeconds"].ToInt32());
        Assert.Equal(
            new BsonDocument("expires_at", new BsonDocument("$type", "date")),
            ttl["partialFilterExpression"]);
    }

    [Fact]
    [FreshDatabase("It needs the collection to not exist yet, then creates it.")]
    public async Task ValidateIndexesFailsWhenIndexesAreMissing()
    {
        var store = CreateStore();

        // No collection yet, then a collection with only the _id index.
        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => store.ValidateIndexesAsync());
        await _db.Database.CreateCollectionAsync(CollectionName);
        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => store.ValidateIndexesAsync());
    }

    [Fact]
    public async Task CreateAsyncWithIncompatibleExistingSchemaThrowsMigrationExceptionWithoutMutating()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        await store.CreateAsync(new("session-17"), new TestSession(), agent);
        await SetStoredFieldAsync("schema_version", 999);
        byte[] snapshot = await StoredBytesAsync();

        await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            store.CreateAsync(new("session-17"), new TestSession(), agent));

        Assert.Equal(snapshot, await StoredBytesAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(999)]
    public async Task ASetWithoutAnExpectedVersionReplacesASessionOfAnotherSchemaVersion(int stored)
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        await store.CreateAsync(new("session-18"), new TestSession(), agent);
        await SetStoredFieldAsync("schema_version", stored);
        var bag = new AgentSessionStateBag();
        bag.SetValue("value", "new");

        await store.SetAsync(new("session-18"), new TestSession(bag), agent);

        MongoDBAgentSessionRecord? loaded = await store.GetAsync(new("session-18"), agent);
        Assert.Equal("new", loaded!.Session.StateBag.GetValue<string>("value"));
        Assert.StartsWith("2.", loaded.Version, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetAsyncWithExpectedVersionAndIncompatibleExistingSchemaThrowsMigrationExceptionWithoutMutating()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        MongoDBAgentSessionRecord created = await store.CreateAsync(new("session-19"), new TestSession(), agent);
        await SetStoredFieldAsync("schema_version", 999);
        byte[] snapshot = await StoredBytesAsync();

        await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            store.SetAsync(new("session-19"), new TestSession(), agent, expectedVersion: created.Version));

        Assert.Equal(snapshot, await StoredBytesAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASessionOfAnotherSchemaVersionCanBeDeleted(bool versioned)
    {
        var store = CreateStore();
        MongoDBAgentSessionRecord created =
            await store.CreateAsync(new("session-20"), new TestSession(), new FakeSessionAgent());
        await SetStoredFieldAsync("schema_version", 999);

        Assert.True(await store.DeleteAsync(new("session-20"), versioned ? created.Version : null));

        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    [Fact]
    public async Task DeletingASessionOfAnotherSchemaVersionStillChecksTheExpectedVersion()
    {
        var store = CreateStore();
        await store.CreateAsync(new("session-20"), new TestSession(), new FakeSessionAgent());
        await SetStoredFieldAsync("schema_version", 999);

        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() => store.DeleteAsync(new("session-20"), expectedVersion: "2.a-save-nobody-made"));

        Assert.Single(await _db.DocumentsAsync(CollectionName));
    }

    [Fact]
    public async Task CreateWithIdenticalContentButDifferentExpiryConflicts()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        var bag = new AgentSessionStateBag();
        bag.SetValue("value", "same");

        await store.CreateAsync(
            new("session-21"), new TestSession(bag), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(1));

        // Identical content alone must not converge a retry: a different intended expiry is a genuine conflict,
        // not a duplicate retry of the same logical write.
        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            store.CreateAsync(
                new("session-21"), new TestSession(bag), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(2)));
    }

    [Fact]
    public async Task SetAsyncRetryWithSameContentButDifferentExpiryConflicts()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        var bag = new AgentSessionStateBag();
        bag.SetValue("value", "converge");
        MongoDBAgentSessionRecord created = await store.CreateAsync(new("session-22"), new TestSession(bag), agent);

        await store.SetAsync(
            new("session-22"),
            new TestSession(bag),
            agent,
            expectedVersion: created.Version,
            expiresAt: DateTimeOffset.UtcNow.AddHours(1));

        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            store.SetAsync(
                new("session-22"),
                new TestSession(bag),
                agent,
                expectedVersion: created.Version,
                expiresAt: DateTimeOffset.UtcNow.AddHours(2)));
    }

    [Fact]
    public async Task ACreateRetryWithTheSameSubMillisecondExplicitExpiryConvergesOnOneDocument()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        var bag = new AgentSessionStateBag();
        bag.SetValue("value", "same");
        DateTimeOffset expiresAt = SubMillisecondExpiry();

        MongoDBAgentSessionRecord first = await store.CreateAsync(
            new("session-unrounded-create"), new TestSession(bag), agent, expiresAt: expiresAt);
        // BSON keeps milliseconds only, so the stored expiry differs from the one the retry resends.
        MongoDBAgentSessionRecord retry = await store.CreateAsync(
            new("session-unrounded-create"), new TestSession(bag), agent, expiresAt: expiresAt);

        Assert.Equal(first.Version, retry.Version);
        BsonDocument stored = Assert.Single(await DocumentsAsync());
        Assert.NotEqual(expiresAt.UtcDateTime, stored["expires_at"].ToUniversalTime());
    }

    [Fact]
    public async Task ASetRetryWithTheSameSubMillisecondExplicitExpiryConvergesOnOneDocument()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        var bag = new AgentSessionStateBag();
        bag.SetValue("value", "same");
        MongoDBAgentSessionRecord created = await store.CreateAsync(new("session-unrounded-set"), new TestSession(bag), agent);
        DateTimeOffset expiresAt = SubMillisecondExpiry();

        MongoDBAgentSessionRecord updated = await store.SetAsync(
            new("session-unrounded-set"), new TestSession(bag), agent, expectedVersion: created.Version, expiresAt: expiresAt);
        MongoDBAgentSessionRecord retried = await store.SetAsync(
            new("session-unrounded-set"), new TestSession(bag), agent, expectedVersion: created.Version, expiresAt: expiresAt);

        Assert.StartsWith("2.", updated.Version, StringComparison.Ordinal);
        Assert.Equal(updated.Version, retried.Version);
        Assert.Equal(2L, Assert.Single(await DocumentsAsync())["version"].AsInt64);
    }

    [Fact]
    public async Task LeadingAndTrailingWhitespaceSessionIdsAreDistinctAndReachable()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();

        await store.CreateAsync(new(" session-23"), new TestSession(), agent);
        await store.CreateAsync(new("session-23 "), new TestSession(), agent);
        await store.CreateAsync(new("session-23"), new TestSession(), agent);

        Assert.Equal(3, (await DocumentsAsync()).Count);
        MongoDBAgentSessionRecord? leading = await store.GetAsync(new(" session-23"), agent);
        MongoDBAgentSessionRecord? trailing = await store.GetAsync(new("session-23 "), agent);
        MongoDBAgentSessionRecord? plain = await store.GetAsync(new("session-23"), agent);

        Assert.NotNull(leading);
        Assert.NotNull(trailing);
        Assert.NotNull(plain);
        Assert.Equal(" session-23", leading!.SessionId);
        Assert.Equal("session-23 ", trailing!.SessionId);
        Assert.Equal("session-23", plain!.SessionId);
    }

    [Fact]
    public async Task ListAsyncExcludesExpiredSessions()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        await store.CreateAsync(new("session-24"), new TestSession(), agent);
        await store.CreateAsync(
            new("session-25"), new TestSession(), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(1));
        await store.CreateAsync(
            new("session-26"), new TestSession(), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(-1));

        MongoDBAgentSessionPage page = await store.ListAsync(null, limit: 10);

        Assert.Equal(["session-24", "session-25"], page.Items.Select(item => item.SessionId).Order(StringComparer.Ordinal));
        // The expired session is still stored (no TTL index here); only the listing leaves it out.
        Assert.Equal(3, (await DocumentsAsync()).Count);
    }

    [Fact]
    public async Task GetAsyncHidesALogicallyExpiredSessionButReturnsOnesExpiringLaterOrNever()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        await store.CreateAsync(new("get-never"), new TestSession(), agent);
        await store.CreateAsync(
            new("get-later"), new TestSession(), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(1));
        await store.CreateAsync(
            new("get-expired"), new TestSession(), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(-1));

        Assert.NotNull(await store.GetAsync(new("get-never"), agent));
        Assert.NotNull(await store.GetAsync(new("get-later"), agent));
        Assert.Null(await store.GetAsync(new("get-expired"), agent));
        // The expired session is still stored (no TTL index here, so the reaper cannot race this test); only the read hides it.
        Assert.Equal(3, (await DocumentsAsync()).Count);
    }

    [Fact]
    public async Task GetAsyncAndListAsyncAgreeOnTheExpiryBoundaryOnTheStoresClock()
    {
        DateTimeOffset expiry = DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture);
        var clock = new MutableClock(expiry - TimeSpan.FromSeconds(1));
        var store = CreateStore(clock: clock.Read);
        var agent = new FakeSessionAgent();
        await store.CreateAsync(new("boundary"), new TestSession(), agent, expiresAt: expiry);

        // Before the expiry: visible to both.
        Assert.NotNull(await store.GetAsync(new("boundary"), agent));
        Assert.Single((await store.ListAsync(null, limit: 10)).Items);

        // Exactly at the expiry: expired for both.
        clock.Now = expiry;
        Assert.Null(await store.GetAsync(new("boundary"), agent));
        Assert.Empty((await store.ListAsync(null, limit: 10)).Items);

        clock.Now = expiry + TimeSpan.FromSeconds(1);
        Assert.Null(await store.GetAsync(new("boundary"), agent));
        Assert.Empty((await store.ListAsync(null, limit: 10)).Items);
    }

    private static AgentSessionStateBag Bag(string value)
    {
        var bag = new AgentSessionStateBag();
        bag.SetValue("value", value);
        return bag;
    }

    private static string? ValueOf(MongoDBAgentSessionRecord? record) =>
        record?.Session.StateBag.GetValue<string>("value");

    [Fact]
    public async Task CreateAsyncReplacesALogicallyExpiredUnreapedSessionAtomicallyWithTheNextVersion()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        DateTimeOffset past = DateTimeOffset.UtcNow.AddHours(-1);
        MongoDBAgentSessionRecord first = await store.CreateAsync(
            new("create-over-expired"), new TestSession(Bag("old")), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(1));
        MongoDBAgentSessionRecord bumped = await store.SetAsync(
            new("create-over-expired"), new TestSession(Bag("old2")), agent, first.Version, past);
        Assert.StartsWith("2.", bumped.Version, StringComparison.Ordinal);
        Assert.Null(await store.GetAsync(new("create-over-expired"), agent));
        DateTimeOffset newExpiry = DateTimeOffset.UtcNow.AddHours(1);

        MongoDBAgentSessionRecord created = await store.CreateAsync(
            new("create-over-expired"), new TestSession(Bag("new")), agent, expiresAt: newExpiry);

        // Monotonic: the expired session was at version 2, so a holder of an old version can never match the new one.
        Assert.StartsWith("3.", created.Version, StringComparison.Ordinal);
        MongoDBAgentSessionRecord? loaded = await store.GetAsync(new("create-over-expired"), agent);
        Assert.StartsWith("3.", loaded?.Version, StringComparison.Ordinal);
        Assert.Equal("new", ValueOf(loaded));
        BsonDocument stored = Assert.Single(await DocumentsAsync());
        Assert.Equal(3L, stored["version"].ToInt64());
        Assert.True(Math.Abs((stored["expires_at"].ToUniversalTime() - newExpiry.UtcDateTime).TotalMilliseconds) < 1);
    }

    [Fact]
    public async Task CreateAsyncOverANonExpiredSessionWithDifferentContentStillConflicts()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        await store.CreateAsync(
            new("create-over-live"), new TestSession(Bag("first")), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(1));

        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() => store.CreateAsync(
            new("create-over-live"), new TestSession(Bag("second")), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(2)));
        Assert.Equal("first", ValueOf(await store.GetAsync(new("create-over-live"), agent)));
    }

    [Fact]
    public async Task SetAsyncWithAnExpectedVersionOnALogicallyExpiredSessionFailsAsNotFoundAndNeverRevivesIt()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        MongoDBAgentSessionRecord created = await store.CreateAsync(
            new("set-expired"), new TestSession(Bag("old")), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(-1));

        MongoDBConcurrencyException exception = await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            store.SetAsync(
                new("set-expired"), new TestSession(Bag("new")), agent, expectedVersion: created.Version,
                expiresAt: DateTimeOffset.UtcNow.AddHours(1)));

        Assert.Contains("No session exists", exception.Message, StringComparison.Ordinal);
        Assert.Null(await store.GetAsync(new("set-expired"), agent));
        Assert.Equal(1L, Assert.Single(await DocumentsAsync())["version"].ToInt64());
    }

    [Fact]
    public async Task SetAsyncWithoutAnExpectedVersionStillRewritesAnExpiredSessionInPlace()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        await store.CreateAsync(
            new("set-upsert-expired"), new TestSession(Bag("old")), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(-1));

        MongoDBAgentSessionRecord set = await store.SetAsync(
            new("set-upsert-expired"), new TestSession(Bag("new")), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(1));

        // The unconditional upsert is unchanged by R-018: it rewrites whatever is stored (version incremented).
        Assert.StartsWith("2.", set.Version, StringComparison.Ordinal);
        Assert.Equal("new", ValueOf(await store.GetAsync(new("set-upsert-expired"), agent)));
        Assert.Single(await DocumentsAsync());
    }

    [Fact]
    public async Task DeleteAsyncStillRemovesALogicallyExpiredSessionPhysically()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        MongoDBAgentSessionRecord created = await store.CreateAsync(
            new("delete-expired"), new TestSession(), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(-1));

        // Erasure works without a TTL index: an expired document is deleted like any other (R-018 leaves Delete as it was).
        Assert.True(await store.DeleteAsync(new("delete-expired"), created.Version));
        Assert.Empty(await DocumentsAsync());
    }

    [Fact]
    public async Task AStaleHolderOfAnExpiredSessionsVersionCannotSetOrDeleteTheSessionThatReplacedIt()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        MongoDBAgentSessionRecord old = await store.CreateAsync(
            new("aba"), new TestSession(Bag("old")), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(-1));
        MongoDBAgentSessionRecord replaced = await store.CreateAsync(
            new("aba"), new TestSession(Bag("new")), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(1));
        Assert.NotEqual(old.Version, replaced.Version);

        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            store.SetAsync(new("aba"), new TestSession(Bag("stale")), agent, expectedVersion: old.Version));
        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() => store.DeleteAsync(new("aba"), old.Version));

        Assert.Equal("new", ValueOf(await store.GetAsync(new("aba"), agent)));
    }

    // The number starts again when a session is deleted and created again; the token does not.
    [Fact]
    public async Task AStaleHolderOfADeletedSessionsVersionCannotSetOrDeleteTheOneCreatedAfterIt()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        MongoDBAgentSessionRecord old = await store.CreateAsync(new("recreated"), new TestSession(Bag("old")), agent);
        Assert.True(await store.DeleteAsync(new("recreated"), old.Version));
        MongoDBAgentSessionRecord replaced = await store.CreateAsync(new("recreated"), new TestSession(Bag("new")), agent);
        Assert.NotEqual(old.Version, replaced.Version);

        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            store.SetAsync(new("recreated"), new TestSession(Bag("stale")), agent, expectedVersion: old.Version));
        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() => store.DeleteAsync(new("recreated"), old.Version));

        Assert.Equal("new", ValueOf(await store.GetAsync(new("recreated"), agent)));
        Assert.Equal(replaced.Version, Assert.Single((await store.ListAsync(null)).Items).Version);
    }

    // A bare number is what a version looked like before it named the save.
    [Theory]
    [InlineData("1")]
    [InlineData("0.abc")]
    [InlineData("x.abc")]
    [InlineData("")]
    public async Task AVersionThisStoreDidNotGiveIsRejected(string version)
    {
        var store = CreateStore();
        await store.CreateAsync(new("session"), new TestSession(), new FakeSessionAgent());

        await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteAsync(new("session"), version));

        Assert.Single(await DocumentsAsync());
    }

    [Fact]
    public async Task CreateOverAnExpiredSessionTheReaperDeletesMidwayInsertsInsteadOfReportingAConflict()
    {
        var agent = new FakeSessionAgent();
        await CreateStore().CreateAsync(
            new("reaped"), new TestSession(Bag("old")), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(-1));
        // What the TTL reaper does: after the create has read the expired document, the document disappears.
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .OnCallCompleted("FindAsync", 1, async () =>
                await _db.Collection(CollectionName).DeleteManyAsync(Builders<BsonDocument>.Filter.Empty));

        MongoDBAgentSessionRecord created = await CreateStore(collection: injector.Collection).CreateAsync(
            new("reaped"), new TestSession(Bag("new")), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(1));

        Assert.StartsWith("1.", created.Version, StringComparison.Ordinal);
        Assert.Equal("new", ValueOf(await CreateStore().GetAsync(new("reaped"), agent)));
    }

    [Fact]
    public async Task TheReplaceOfAnExpiredSessionSwapsOnTheVersionItReadSoAnInterveningChangeIsNotOverwritten()
    {
        var agent = new FakeSessionAgent();
        await CreateStore().CreateAsync(
            new("cas"), new TestSession(Bag("old")), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(-1));
        // After the create reads version 1, the document changes (still expired) to version 7.
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .OnCallCompleted("FindAsync", 1, async () =>
                await _db.Collection(CollectionName).UpdateManyAsync(
                    Builders<BsonDocument>.Filter.Empty, Builders<BsonDocument>.Update.Set("version", 7L)));

        MongoDBAgentSessionRecord created = await CreateStore(collection: injector.Collection).CreateAsync(
            new("cas"), new TestSession(Bag("new")), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(1));

        // The first swap (on version 1) matched nothing; the retry read version 7 and swapped on that.
        Assert.StartsWith("8.", created.Version, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateThatLosesEveryReplaceRaceReportsRepeatedRacesNotDifferentContent()
    {
        var agent = new FakeSessionAgent();
        await CreateStore().CreateAsync(
            new("lost-replace"), new TestSession(Bag("old")), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(-1));
        // After each of the three reads the expired document changes (version 7, 8, 9; still expired), so each swap loses.
        IMongoCollection<BsonDocument> raw = _db.Collection(CollectionName);
        FaultInjector injector = FaultInjector.Over(raw);
        for (int n = 1; n <= 3; n++)
        {
            long version = 6 + n;
            injector.OnCallCompleted("FindAsync", n, async () => await raw.UpdateManyAsync(
                Builders<BsonDocument>.Filter.Empty, Builders<BsonDocument>.Update.Set("version", version)));
        }

        MongoDBConcurrencyException exception = await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            CreateStore(collection: injector.Collection).CreateAsync(
                new("lost-replace"), new TestSession(Bag("new")), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(1)));

        Assert.Contains("lost repeated races", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateThatLosesEveryInsertRaceToAnIdenticalWriterConvergesOnTheFreshDocument()
    {
        var agent = new FakeSessionAgent();
        DateTimeOffset expiry = DateTimeOffset.UtcNow.AddHours(1);
        await CreateStore().CreateAsync(
            new("lost-insert"), new TestSession(Bag("same")), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(-1));
        IMongoCollection<BsonDocument> raw = _db.Collection(CollectionName);
        // Attempt 1 reads the expired document, which then disappears (reaper) so its swap loses. Attempts 2 and 3 read
        // nothing and their inserts each lose to an identical writer. The call must judge a fresh read, not the null.
        FaultInjector injector = FaultInjector.Over(raw)
            .OnCallCompleted("FindAsync", 1, async () => await raw.DeleteManyAsync(Builders<BsonDocument>.Filter.Empty))
            .OnCall("InsertOneAsync", 2, async args => await raw.InsertOneAsync(((BsonDocument)args[0]!).DeepClone().AsBsonDocument))
            .OnCall("FindAsync", 3, async () => await raw.DeleteManyAsync(Builders<BsonDocument>.Filter.Empty))
            .OnCall("InsertOneAsync", 3, async args => await raw.InsertOneAsync(((BsonDocument)args[0]!).DeepClone().AsBsonDocument));

        MongoDBAgentSessionRecord created = await CreateStore(collection: injector.Collection).CreateAsync(
            new("lost-insert"), new TestSession(Bag("same")), agent, expiresAt: expiry);

        Assert.StartsWith("1.", created.Version, StringComparison.Ordinal);
        Assert.Equal("same", ValueOf(await CreateStore().GetAsync(new("lost-insert"), agent)));
    }

    [Fact]
    public async Task GetAsyncReportsAnIncompatibleSessionAsAMappingExceptionEvenWhenItHasExpired()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        await store.CreateAsync(new("incompat-expired"), new TestSession(), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(-1));
        await SetStoredFieldAsync("schema_version", 999);

        await Assert.ThrowsAsync<MongoDBMappingException>(() => store.GetAsync(new("incompat-expired"), agent));
        await Assert.ThrowsAsync<MongoDBMappingException>(() => store.CreateAsync(
            new("incompat-expired"), new TestSession(), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(1)));
        await Assert.ThrowsAsync<MongoDBMappingException>(() => store.SetAsync(
            new("incompat-expired"), new TestSession(), agent, expectedVersion: "1.a-save-nobody-made"));
    }

    [Fact]
    public async Task ConcurrentCreatesOverTheSameExpiredSessionHaveExactlyOneWinner()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        await store.CreateAsync(
            new("race-expired"), new TestSession(Bag("old")), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(-1));

        async Task<(MongoDBAgentSessionRecord? Record, Exception? Failure)> Attempt(int n)
        {
            try
            {
                return (
                    await store.CreateAsync(
                        new("race-expired"),
                        new TestSession(Bag($"contender-{n}")),
                        agent,
                        expiresAt: DateTimeOffset.UtcNow.AddHours(1)),
                    null);
            }
            catch (MongoDBConcurrencyException exception)
            {
                return (null, exception);
            }
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(n => Task.Run(() => Attempt(n))));

        MongoDBAgentSessionRecord winner = Assert.Single(results, result => result.Record is not null).Record!;
        Assert.Equal(7, results.Count(result => result.Failure is not null));
        Assert.Equal(2L, Assert.Single(await DocumentsAsync())["version"].ToInt64());
        Assert.Equal(ValueOf(winner), ValueOf(await store.GetAsync(new("race-expired"), agent)));
    }

    [Fact]
    public async Task RetrievalDeadlineElapsesOnTheStoresClock()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(30);
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName)).Hang("FindAsync", 1);
        var store = CreateStore(retrievalTimeout: timeout, collection: injector.Collection);
        var clock = new FakeTimeProvider();
        store.TimeProvider = clock;
        DateTimeOffset start = clock.GetUtcNow();

        Task<MongoDBAgentSessionRecord?> get = store.GetAsync(new("session-timeout"), new FakeSessionAgent());
        await injector.WaitUntilReachedAsync("FindAsync", 1, get);

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => clock.RunAsync(() => get));
        Assert.True(clock.GetUtcNow() - start >= timeout);
        Assert.Equal(["FindAsync"], injector.Calls);
    }

    [Fact]
    public async Task CreateWithRetentionRetryConvergesAcrossElapsedTimeWithoutExtendingExpiry()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture));
        var store = CreateStore(defaultExpiration: TimeSpan.FromMinutes(30), clock: clock.Read);
        var agent = new FakeSessionAgent();
        var bag = new AgentSessionStateBag();
        bag.SetValue("value", "same");

        MongoDBAgentSessionRecord first = await store.CreateAsync(new("session-27"), new TestSession(bag), agent);

        // Advance the fake clock so a retry's freshly recomputed default expiry (now + Retention) would
        // differ from the one the first, successful attempt already persisted.
        clock.Now += TimeSpan.FromMinutes(10);
        MongoDBAgentSessionRecord retry = await store.CreateAsync(new("session-27"), new TestSession(bag), agent);

        Assert.Equal(first.Version, retry.Version);
        Assert.Equal(first.ExpiresAt, retry.ExpiresAt);
        BsonDocument stored = Assert.Single(await DocumentsAsync());
        Assert.Equal(first.ExpiresAt!.Value.UtcDateTime, stored["expires_at"].ToUniversalTime());
    }

    [Fact]
    public async Task CreateWithRetentionAfterExistingExpiryHasPassedReplacesTheExpiredSession()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture));
        var store = CreateStore(defaultExpiration: TimeSpan.FromMinutes(30), clock: clock.Read);
        var agent = new FakeSessionAgent();
        var bag = new AgentSessionStateBag();
        bag.SetValue("value", "same");

        await store.CreateAsync(new("session-28"), new TestSession(bag), agent);

        // Advance the fake clock past the persisted default expiry: the existing document is logically expired, so it
        // is absent, not a convergence target even though the payload matches, and the create replaces it (R-018).
        clock.Now += TimeSpan.FromHours(1);
        MongoDBAgentSessionRecord replaced = await store.CreateAsync(new("session-28"), new TestSession(bag), agent);

        Assert.StartsWith("2.", replaced.Version, StringComparison.Ordinal);
        Assert.Equal(clock.Now + TimeSpan.FromMinutes(30), replaced.ExpiresAt);
        Assert.NotNull(await store.GetAsync(new("session-28"), agent));
    }

    [Fact]
    public async Task SetAsyncCasRetryWithRetentionConvergesAcrossElapsedTimeWithoutExtendingExpiry()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture));
        var store = CreateStore(defaultExpiration: TimeSpan.FromMinutes(30), clock: clock.Read);
        var agent = new FakeSessionAgent();
        var bag = new AgentSessionStateBag();
        bag.SetValue("value", "converge");
        MongoDBAgentSessionRecord created = await store.CreateAsync(new("session-29"), new TestSession(bag), agent);

        MongoDBAgentSessionRecord updated = await store.SetAsync(
            new("session-29"),
            new TestSession(bag),
            agent,
            expectedVersion: created.Version);

        // Simulate a retried caller resending the exact same write with the pre-update expected version, after
        // time has passed -- a freshly recomputed default expiry would differ from what was already persisted.
        clock.Now += TimeSpan.FromMinutes(10);
        MongoDBAgentSessionRecord retried = await store.SetAsync(
            new("session-29"),
            new TestSession(bag),
            agent,
            expectedVersion: created.Version);

        Assert.Equal(updated.Version, retried.Version);
        Assert.Equal(updated.ExpiresAt, retried.ExpiresAt);
        BsonDocument stored = Assert.Single(await DocumentsAsync());
        Assert.Equal(updated.ExpiresAt!.Value.UtcDateTime, stored["expires_at"].ToUniversalTime());
    }

    [Fact]
    public async Task SetAsyncIntentionalUpdateWithChangedPayloadGetsNewlyComputedDefaultExpiry()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture));
        var store = CreateStore(defaultExpiration: TimeSpan.FromMinutes(30), clock: clock.Read);
        var agent = new FakeSessionAgent();
        var originalBag = new AgentSessionStateBag();
        originalBag.SetValue("value", "original");
        MongoDBAgentSessionRecord created = await store.CreateAsync(
            new("session-30"), new TestSession(originalBag), agent);

        clock.Now += TimeSpan.FromMinutes(10);
        var changedBag = new AgentSessionStateBag();
        changedBag.SetValue("value", "changed");
        MongoDBAgentSessionRecord updated = await store.SetAsync(
            new("session-30"),
            new TestSession(changedBag),
            agent,
            expectedVersion: created.Version);

        // An actual content change is a genuine update, not a retry: it must get a freshly computed default
        // expiry based on the later "now", not the original create's expiry.
        Assert.NotEqual(created.ExpiresAt, updated.ExpiresAt);
        Assert.Equal(clock.Now + TimeSpan.FromMinutes(30), updated.ExpiresAt);
        Assert.Equal(
            (clock.Now + TimeSpan.FromMinutes(30)).UtcDateTime,
            Assert.Single(await DocumentsAsync())["expires_at"].ToUniversalTime());
    }

    // ---------------------------------------------------------------------------------------------------
    // A raw driver MongoException must never leak from a write path: every non-cancellation MongoException
    // (other than the specific duplicate-key/concurrency races each write path already interprets) is wrapped
    // as a stable MongoDBPersistenceException that preserves the original as InnerException, matching every
    // read path's existing MongoDBRetrievalException wrapping.
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task CreateAsync_WhenInsertFailsWithNonDuplicateKeyMongoException_ReportsUnavailablePreservingInner()
    {
        MongoConnectionException injected = ConnectionFailure();
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("InsertOneAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBUnavailableException thrown = await Assert.ThrowsAsync<MongoDBUnavailableException>(
            () => store.CreateAsync(new("session-wrap-1"), new TestSession(), new FakeSessionAgent()));

        Assert.Same(injected, thrown.InnerException);
        Assert.Empty(await DocumentsAsync());
    }

    [Fact]
    public async Task SetAsync_WhenUpdateFailsWithMongoException_ReportsUnavailablePreservingInner()
    {
        MongoConnectionException injected = ConnectionFailure();
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindOneAndUpdateAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBUnavailableException thrown = await Assert.ThrowsAsync<MongoDBUnavailableException>(
            () => store.SetAsync(new("session-wrap-2"), new TestSession(), new FakeSessionAgent()));

        Assert.Same(injected, thrown.InnerException);
        Assert.Empty(await DocumentsAsync());
    }

    [Fact]
    public async Task DeleteAsync_WhenDeleteFailsWithMongoException_ReportsUnavailablePreservingInner()
    {
        await CreateStore().CreateAsync(new("session-wrap-3"), new TestSession(), new FakeSessionAgent());
        MongoConnectionException injected = ConnectionFailure();
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("DeleteOneAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBUnavailableException thrown = await Assert.ThrowsAsync<MongoDBUnavailableException>(
            () => store.DeleteAsync(new("session-wrap-3")));

        Assert.Same(injected, thrown.InnerException);
        Assert.Single(await DocumentsAsync());
    }

    // ---------------------------------------------------------------------------------------------------
    // Branches the doubles never reached (R-050): index validation, duplicate keys, compare-and-swap and retry
    // edges, schema gates and error mapping, all against the real server.
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    [FreshDatabase("It creates the store's indexes and replaces one.")]
    public async Task ValidateIndexesRejectsALookupIndexThatIsNotUniqueIsPartialIsSparseOrHasItsKeysReversed()
    {
        var store = CreateStore();
        await store.EnsureIndexesAsync();
        IndexKeysDefinition<BsonDocument> keys =
            Builders<BsonDocument>.IndexKeys.Ascending("scope_discriminator").Ascending("session_id");

        await _db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(
            keys, new CreateIndexOptions<BsonDocument> { Name = "session_scope_lookup" }));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => store.ValidateIndexesAsync());

        await _db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(
            keys,
            new CreateIndexOptions<BsonDocument>
            {
                Name = "session_scope_lookup",
                Unique = true,
                PartialFilterExpression = new BsonDocument("session_id", new BsonDocument("$exists", true)),
            }));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => store.ValidateIndexesAsync());

        await _db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("session_id").Ascending("scope_discriminator"),
            new CreateIndexOptions<BsonDocument> { Name = "session_scope_lookup", Unique = true }));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => store.ValidateIndexesAsync());

        await _db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(
            keys, new CreateIndexOptions<BsonDocument> { Name = "session_scope_lookup", Unique = true, Sparse = true }));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => store.ValidateIndexesAsync());

        // The required definition passes again, so each rejection came from the one property changed.
        await _db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(
            keys, new CreateIndexOptions<BsonDocument> { Name = "session_scope_lookup", Unique = true }));
        await store.ValidateIndexesAsync();
    }

    [Fact]
    [FreshDatabase("It creates the store's indexes and replaces one.")]
    public async Task ValidateIndexesRejectsATtlIndexThatExpiresLateOrNotAtAll()
    {
        var store = CreateStore();
        await store.EnsureIndexesAsync();
        IndexKeysDefinition<BsonDocument> keys = Builders<BsonDocument>.IndexKeys.Ascending("expires_at");
        var partial = new BsonDocument("expires_at", new BsonDocument("$type", "date"));

        await _db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(
            keys,
            new CreateIndexOptions<BsonDocument>
            {
                Name = "session_expiration_ttl",
                ExpireAfter = TimeSpan.FromHours(1),
                PartialFilterExpression = partial,
            }));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => store.ValidateIndexesAsync());

        // A plain index under the TTL index's name never expires anything.
        await _db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(
            keys,
            new CreateIndexOptions<BsonDocument> { Name = "session_expiration_ttl", PartialFilterExpression = partial }));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => store.ValidateIndexesAsync());
    }

    [Fact]
    [FreshDatabase("It adds an index of its own under the store's index name.")]
    public async Task EnsureIndexesReportsAConflictingExistingIndexAsAPersistenceException()
    {
        // An index already under the store's name with other keys (an older layout, or made by hand): the real server
        // refuses to create the store's index.
        await _db.Collection(CollectionName).Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("session_id"),
            new CreateIndexOptions { Name = "session_scope_lookup" }));
        var store = CreateStore();

        MongoDBPersistenceException exception =
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => store.EnsureIndexesAsync());

        Assert.IsAssignableFrom<MongoCommandException>(exception.InnerException);
    }

    [Fact]
    [FreshDatabase("It replaces the collection's name with a view.")]
    public async Task ValidateIndexesOnAViewReportsTheServersRefusalAsARetrievalException()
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
    public async Task SetAsyncWithAnExpectedVersionForASessionThatDoesNotExistConflictsAndCreatesNothing()
    {
        var store = CreateStore();

        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            store.SetAsync(new("session-absent"), new TestSession(), new FakeSessionAgent(), expectedVersion: "1.a-save-nobody-made"));

        Assert.Empty(await DocumentsAsync());
    }

    [Fact]
    public async Task ACreateWhoseIdIsTakenByADocumentOutsideTheScopeConflictsOnTheRealDuplicateKey()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        await store.CreateAsync(new("session-moved", tenantId: "tenant-a"), new TestSession(), agent);

        // Hand-edit the stored tenant. The _id (a hash of the original scope) stays, so the store can no longer read
        // the document but its insert still collides with it.
        await SetStoredFieldAsync("tenant_id", "tenant-b");
        byte[] before = await StoredBytesAsync();

        MongoDBConcurrencyException conflict = await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            store.CreateAsync(new("session-moved", tenantId: "tenant-a"), new TestSession(), agent));

        MongoWriteException duplicate = Assert.IsType<MongoWriteException>(conflict.InnerException);
        Assert.Equal(ServerErrorCategory.DuplicateKey, duplicate.WriteError.Category);
        Assert.Equal(before, await StoredBytesAsync());
    }

    [Fact]
    public async Task AnUnconditionalSetWhoseIdIsTakenByADocumentOutsideTheScopeConflictsOnTheRealDuplicateKey()
    {
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName));
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        await store.CreateAsync(new("session-moved", tenantId: "tenant-a"), new TestSession(), agent);
        await SetStoredFieldAsync("tenant_id", "tenant-b");
        byte[] before = await StoredBytesAsync();

        // The upsert's filter doesn't match the hand-edited document, so the server tries to insert at the same _id,
        // each of the three times.
        MongoDBConcurrencyException conflict = await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            CreateStore(collection: injector.Collection).SetAsync(new("session-moved", tenantId: "tenant-a"), new TestSession(), agent));

        MongoCommandException duplicate = Assert.IsAssignableFrom<MongoCommandException>(conflict.InnerException);
        Assert.Equal(11000, duplicate.Code);
        Assert.Equal(3, injector.CallCount("FindOneAndUpdateAsync"));
        Assert.Equal(before, await StoredBytesAsync());
    }

    [Fact]
    public async Task ARetryWithoutTheOriginalExplicitExpiryConflicts()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        var bag = new AgentSessionStateBag();
        bag.SetValue("value", "same");
        await store.CreateAsync(
            new("session-expiry-retry"), new TestSession(bag), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(1));

        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            store.CreateAsync(new("session-expiry-retry"), new TestSession(bag), agent));
    }

    [Fact]
    public async Task ARetryWithADefaultExpiryDoesNotConvergeOnASessionStoredWithoutAnExpiry()
    {
        var agent = new FakeSessionAgent();
        var bag = new AgentSessionStateBag();
        bag.SetValue("value", "same");
        await CreateStore().CreateAsync(new("session-default-retry"), new TestSession(bag), agent);

        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() =>
            CreateStore(defaultExpiration: TimeSpan.FromMinutes(30))
                .CreateAsync(new("session-default-retry"), new TestSession(bag), agent));
    }

    [Fact]
    public async Task GetAsyncWrapsADriverFailureAsUnavailable()
    {
        MongoConnectionException injected = ConnectionFailure();
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBUnavailableException thrown = await Assert.ThrowsAsync<MongoDBUnavailableException>(
            () => store.GetAsync(new("session-x"), new FakeSessionAgent()));

        Assert.Same(injected, thrown.InnerException);
    }

    [Fact]
    public async Task ListAsyncWrapsADriverFailureAsUnavailable()
    {
        MongoConnectionException injected = ConnectionFailure();
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindAsync", 1, injected);
        var store = CreateStore(collection: injector.Collection);

        MongoDBUnavailableException thrown = await Assert.ThrowsAsync<MongoDBUnavailableException>(
            () => store.ListAsync(null, limit: 10));

        Assert.Same(injected, thrown.InnerException);
    }

    // A driver TimeoutException (server selection, connection pool) is not a MongoException. Each catch that maps one
    // is pinned below, with the exact wrapper type (R-058).

    [Fact]
    public async Task ADriverTimeoutOnCreateIsReportedAsUnavailableAndWritesNothing()
    {
        var timeout = new TimeoutException("server selection");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("InsertOneAsync", 1, timeout);

        MongoDBUnavailableException exception = await Assert.ThrowsAsync<MongoDBUnavailableException>(() =>
            CreateStore(collection: injector.Collection)
                .CreateAsync(new("session-x"), new TestSession(), new FakeSessionAgent()));

        Assert.Same(timeout, exception.InnerException);
        Assert.Equal(["InsertOneAsync"], injector.Calls);
        Assert.Empty(await DocumentsAsync());
    }

    [Fact]
    public async Task ADriverTimeoutOnSetIsReportedAsUnavailableAndWritesNothing()
    {
        var timeout = new TimeoutException("server selection");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindOneAndUpdateAsync", 1, timeout);

        MongoDBUnavailableException exception = await Assert.ThrowsAsync<MongoDBUnavailableException>(() =>
            CreateStore(collection: injector.Collection)
                .SetAsync(new("session-x"), new TestSession(), new FakeSessionAgent()));

        Assert.Same(timeout, exception.InnerException);
        Assert.Equal(["FindOneAndUpdateAsync"], injector.Calls);
        Assert.Empty(await DocumentsAsync());
    }

    [Fact]
    public async Task ADriverTimeoutOnDeleteIsReportedAsUnavailableAndLeavesTheSession()
    {
        await CreateStore().CreateAsync(new("session-x"), new TestSession(), new FakeSessionAgent());
        var timeout = new TimeoutException("server selection");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("DeleteOneAsync", 1, timeout);

        MongoDBUnavailableException exception = await Assert.ThrowsAsync<MongoDBUnavailableException>(() =>
            CreateStore(collection: injector.Collection).DeleteAsync(new("session-x")));

        Assert.Same(timeout, exception.InnerException);
        Assert.Equal(["DeleteOneAsync"], injector.Calls);
        Assert.Single(await DocumentsAsync());
    }

    [Theory]
    [InlineData("get")]
    [InlineData("list")]
    public async Task ADriverTimeoutOnAReadIsReportedAsUnavailable(string read)
    {
        await CreateStore().CreateAsync(new("session-x"), new TestSession(), new FakeSessionAgent());
        var timeout = new TimeoutException("server selection");
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindAsync", 1, timeout);
        var store = CreateStore(collection: injector.Collection);

        MongoDBUnavailableException exception = await Assert.ThrowsAsync<MongoDBUnavailableException>(() => read switch
        {
            "get" => (Task)store.GetAsync(new("session-x"), new FakeSessionAgent()),
            _ => store.ListAsync(null, limit: 10),
        });

        Assert.Same(timeout, exception.InnerException);
        Assert.Equal(["FindAsync"], injector.Calls);
    }

    // The follow-up reads that run after a write found a conflict or matched nothing (R-059) map driver failures too.

    public static TheoryData<Exception> DriverReadFailures => new()
    {
        new TimeoutException("server selection"),
        ConnectionFailure(),
    };

    [Theory]
    [MemberData(nameof(DriverReadFailures))]
    public async Task ADriverFailureReadingTheExistingSessionAfterACreateConflictIsReportedAsUnavailable(
        Exception failure)
    {
        await CreateStore().CreateAsync(new("session-x"), new TestSession(), new FakeSessionAgent());
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindAsync", 1, failure);

        MongoDBUnavailableException exception = await Assert.ThrowsAsync<MongoDBUnavailableException>(() =>
            CreateStore(collection: injector.Collection)
                .CreateAsync(new("session-x"), new TestSession(), new FakeSessionAgent()));

        Assert.Same(failure, exception.InnerException);
        Assert.Equal(["InsertOneAsync", "FindAsync"], injector.Calls);
    }

    [Theory]
    [MemberData(nameof(DriverReadFailures))]
    public async Task ADriverFailureReadingTheExistingSessionAfterAVersionMismatchOnSetIsReportedAsUnavailable(
        Exception failure)
    {
        await CreateStore().CreateAsync(new("session-x"), new TestSession(), new FakeSessionAgent());
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindAsync", 1, failure);

        MongoDBUnavailableException exception = await Assert.ThrowsAsync<MongoDBUnavailableException>(() =>
            CreateStore(collection: injector.Collection)
                .SetAsync(new("session-x"), new TestSession(), new FakeSessionAgent(), expectedVersion: "99.a-save-nobody-made"));

        Assert.Same(failure, exception.InnerException);
        Assert.Equal(["FindOneAndUpdateAsync", "FindAsync"], injector.Calls);
    }

    [Theory]
    [MemberData(nameof(DriverReadFailures))]
    public async Task ADriverFailureReadingTheExistingSessionAfterAVersionMismatchOnDeleteIsReportedAsUnavailable(
        Exception failure)
    {
        await CreateStore().CreateAsync(new("session-x"), new TestSession(), new FakeSessionAgent());
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore("FindAsync", 1, failure);

        MongoDBUnavailableException exception = await Assert.ThrowsAsync<MongoDBUnavailableException>(() =>
            CreateStore(collection: injector.Collection).DeleteAsync(new("session-x"), expectedVersion: "99.a-save-nobody-made"));

        Assert.Same(failure, exception.InnerException);
        Assert.Equal(["DeleteOneAsync", "FindAsync"], injector.Calls);
        Assert.Single(await DocumentsAsync());
    }

    // A follow-up read honors the caller's token and the store's own deadline like the write before it: cancellation
    // is never reported as a persistence failure.

    [Theory]
    [InlineData("create")]
    [InlineData("set")]
    [InlineData("delete")]
    public async Task ACallerCancellationDuringAFollowUpReadSurfacesAsACancellation(string trigger)
    {
        FollowUpRead write = await SessionStoreFollowUpReads.ArrangeAsync(_db.Collection(CollectionName), trigger);
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName)).Hang("FindAsync", 1);
        using var cancellation = new CancellationTokenSource();

        Task operation = write.Run(CreateStore(collection: injector.Collection), cancellation.Token);
        await injector.WaitUntilReachedAsync("FindAsync", 1, operation);
        cancellation.Cancel();
        await HangGuard.WaitAsync(Task.WhenAny(operation), "the write to end after its token was cancelled");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal([write.Write, "FindAsync"], injector.Calls);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("set")]
    [InlineData("delete")]
    public async Task ThePersistenceDeadlineElapsingDuringAFollowUpReadIsATimeout(string trigger)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(30);
        FollowUpRead write = await SessionStoreFollowUpReads.ArrangeAsync(_db.Collection(CollectionName), trigger);
        FaultInjector injector = FaultInjector.Over(_db.Collection(CollectionName)).Hang("FindAsync", 1);
        var store = CreateStore(collection: injector.Collection, persistenceTimeout: timeout);
        var clock = new FakeTimeProvider();
        store.TimeProvider = clock;
        DateTimeOffset start = clock.GetUtcNow();

        Task operation = write.Run(store, CancellationToken.None);
        // The write before the read runs on the real server; the clock only moves once the read is held.
        await injector.WaitUntilReachedAsync("FindAsync", 1, operation);

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => clock.RunAsync(() => operation));
        Assert.True(clock.GetUtcNow() - start >= timeout);
        Assert.Equal([write.Write, "FindAsync"], injector.Calls);
    }

    // A follow-up read decides whether a write conflicted or already happened, so it goes to the primary: a lagging
    // secondary may not have the first attempt's write and would report a false conflict or a false "no session". Atlas
    // Local is one node behind a direct connection, so the read preference is asserted on the wire, not by where the
    // read lands.

    [Theory]
    [InlineData("create")]
    [InlineData("set")]
    [InlineData("delete")]
    public async Task AFollowUpReadGoesToThePrimaryOnACollectionThatReadsFromSecondaries(string trigger)
    {
        FollowUpRead write = await SessionStoreFollowUpReads.ArrangeAsync(_db.Collection(CollectionName), trigger);
        var recorder = new CommandRecorder { DatabaseName = _db.Name };
        using MongoClient client = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        var store = CreateStore(collection: client.GetDatabase(_db.Name)
            .GetCollection<BsonDocument>(CollectionName)
            .WithReadPreference(ReadPreference.Secondary));

        Exception? thrown = await Record.ExceptionAsync(() => write.Run(store, CancellationToken.None));

        Assert.Equal(write.Outcome, thrown?.GetType());
        BsonDocument find = Assert.Single(FindCommands(recorder));
        Assert.True(
            !find.Contains("$readPreference") || find["$readPreference"]["mode"] == "primary",
            find.ToString());
    }

    [Fact]
    public async Task GetAsyncReadsWithTheCollectionsReadPreference()
    {
        await CreateStore().CreateAsync(new("session-x"), new TestSession(), new FakeSessionAgent());
        var recorder = new CommandRecorder { DatabaseName = _db.Name };
        using MongoClient client = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        var store = CreateStore(collection: client.GetDatabase(_db.Name)
            .GetCollection<BsonDocument>(CollectionName)
            .WithReadPreference(ReadPreference.Secondary));

        Assert.NotNull(await store.GetAsync(new("session-x"), new FakeSessionAgent()));

        BsonDocument find = Assert.Single(FindCommands(recorder));
        Assert.Equal("secondary", find["$readPreference"]["mode"].AsString);
    }

    // The agent's own DeserializeSessionAsync runs outside the read's try, so whatever it throws, a driver exception
    // type included, is the agent's failure and escapes unwrapped, never as a retrieval failure (R-059).

    public static TheoryData<Exception> AgentDeserializerFailures => new()
    {
        ConnectionFailure(),
        ServerErrors.CommandFailed(2, "the agent's own"),
        new TimeoutException("the agent's own"),
        new InvalidOperationException("the agent's own"),
    };

    [Theory]
    [MemberData(nameof(AgentDeserializerFailures))]
    public async Task AFailureThrownByTheAgentsDeserializerEscapesUnwrapped(Exception failure)
    {
        await CreateStore().CreateAsync(new("session-x"), new TestSession(), new FakeSessionAgent());

        Exception thrown = await Assert.ThrowsAnyAsync<Exception>(() =>
            CreateStore().GetAsync(new("session-x"), new FakeSessionAgent { DeserializeFailure = failure }));

        Assert.Same(failure, thrown);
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
    public async Task ASessionOfAnotherSchemaVersionIsListedSoThatAUsersDataCanBeDeleted()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        foreach (string id in new[] { "a", "b", "c" })
        {
            await store.CreateAsync(new(id, "user"), new TestSession(), agent);
        }

        await _db.Collection(CollectionName).UpdateOneAsync(
            new BsonDocument("session_id", "b"), new BsonDocument("$set", new BsonDocument("schema_version", 999)));

        string? page = null;
        var listed = new List<string>();
        do
        {
            MongoDBAgentSessionPage sessions = await store.ListAsync("user", limit: 1, continuationToken: page);
            page = sessions.ContinuationToken;
            foreach (MongoDBAgentSessionSummary session in sessions.Items)
            {
                listed.Add(session.SessionId);
                Assert.True(await store.DeleteAsync(new(session.SessionId, "user"), session.Version));
            }
        }
        while (page is not null);

        Assert.Equal(["a", "b", "c"], listed.Order(StringComparer.Ordinal));
        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    [Fact]
    public async Task AStoredPayloadThatIsNotJsonIsReportedAsAMappingException()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        await store.CreateAsync(new("session-corrupt-payload"), new TestSession(), agent);

        await SetStoredFieldAsync("session", 42);
        await Assert.ThrowsAsync<MongoDBMappingException>(() => store.GetAsync(new("session-corrupt-payload"), agent));

        await SetStoredFieldAsync("session", "{not json");
        MongoDBMappingException exception = await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            store.GetAsync(new("session-corrupt-payload"), agent));
        Assert.IsAssignableFrom<JsonException>(exception.InnerException);
    }

    [Fact]
    public async Task DeleteWithAnUnacknowledgedWriteConcernFailsRatherThanGuessTheResult()
    {
        await CreateStore().CreateAsync(new("session-w0"), new TestSession(), new FakeSessionAgent());
        var store = CreateStore(
            collection: _db.Collection(CollectionName).WithWriteConcern(WriteConcern.Unacknowledged));

        MongoDBPersistenceException exception =
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => store.DeleteAsync(new("session-w0")));

        Assert.Null(exception.InnerException);
    }

    [Fact]
    [FreshDatabase("It creates a TTL index and runs the server-wide fast TTL monitor, which would delete neighbours' documents.")]
    public async Task TtlIndexExpiresSessionsOnARealServer()
    {
        var store = CreateStore();
        var agent = new FakeSessionAgent();
        await store.CreateAsync(new("expired"), new TestSession(), agent, expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1));
        await store.CreateAsync(new("unexpired"), new TestSession(), agent, expiresAt: DateTimeOffset.UtcNow.AddDays(1));
        await store.CreateAsync(new("no-expiry"), new TestSession(), agent);
        FilterDefinition<BsonDocument> expired = Builders<BsonDocument>.Filter.Eq("session_id", "expired");

        // Counted before the TTL index exists, so no monitor pass (the other TTL test may be running it fast) can have
        // removed it yet; from here on only the index can.
        Assert.Equal(1, await _db.Collection(CollectionName).CountDocumentsAsync(expired));
        await store.EnsureIndexesAsync();
        await FastTtlMonitor.WaitUntilDeletedAsync(_db.Client, _db.Collection(CollectionName), expired);

        Assert.Equal(
            ["no-expiry", "unexpired"],
            (await DocumentsAsync()).Select(document => document["session_id"].AsString).Order(StringComparer.Ordinal));
    }

    private MongoDBAgentSessionStore CreateStore(
        TimeSpan? defaultExpiration = null,
        Func<DateTimeOffset>? clock = null,
        IMongoCollection<BsonDocument>? collection = null,
        TimeSpan? retrievalTimeout = null,
        TimeSpan? persistenceTimeout = null)
    {
        var options = new MongoDBAgentSessionStoreOptions
        {
            ApplicationId = "app",
            AgentId = "agent",
            Retention = defaultExpiration,
            RetrievalTimeout = retrievalTimeout,
            PersistenceTimeout = persistenceTimeout,
        };
        IMongoCollection<BsonDocument> target = collection ?? _db.Collection(CollectionName);
        return clock is null
            ? new MongoDBAgentSessionStore(target, options)
            : new MongoDBAgentSessionStore(target, options, clock);
    }

    private Task<List<BsonDocument>> DocumentsAsync() => _db.DocumentsAsync(CollectionName);

    private static IEnumerable<BsonDocument> FindCommands(CommandRecorder recorder)
    {
        IReadOnlyList<string> commands = recorder.Commands;
        IReadOnlyList<BsonDocument> documents = recorder.Documents;
        return Enumerable.Range(0, commands.Count).Where(index => commands[index] == "find").Select(index => documents[index]);
    }

    /// <summary>An hour from now, with a sub-millisecond part a BSON date can't hold.</summary>
    private static DateTimeOffset SubMillisecondExpiry()
    {
        DateTimeOffset later = DateTimeOffset.UtcNow.AddHours(1);
        return later.AddTicks(5_000 - (later.Ticks % TimeSpan.TicksPerMillisecond));
    }

    /// <summary>The single stored document's BSON bytes, to prove a rejected write left it untouched.</summary>
    private async Task<byte[]> StoredBytesAsync() => Assert.Single(await DocumentsAsync()).ToBson();

    /// <summary>Rewrites one field of the single stored session in the real collection.</summary>
    private async Task SetStoredFieldAsync(string field, BsonValue value)
    {
        UpdateResult result = await _db.Collection(CollectionName).UpdateOneAsync(
            FilterDefinition<BsonDocument>.Empty,
            Builders<BsonDocument>.Update.Set(field, value));
        Assert.Equal(1, result.ModifiedCount);
    }

    private static async Task<List<string>> ListAllAsync(
        MongoDBAgentSessionStore store, int limit, string? userId = null, string? tenantId = null)
    {
        var seen = new List<string>();
        string? token = null;
        do
        {
            MongoDBAgentSessionPage page = await store.ListAsync(userId, tenantId, limit, token);
            Assert.True(page.Items.Count <= limit);
            List<string> ids = page.Items.Select(item => item.SessionId).ToList();
            // A page that brings nothing new would make this loop endless.
            Assert.NotEmpty(ids);
            Assert.Empty(ids.Intersect(seen));
            seen.AddRange(ids);
            token = page.ContinuationToken;
        } while (token is not null);

        return seen;
    }

    /// <summary>
    /// Two stores create the same session id, interleaved rather than concurrent. The winner's insert is held until
    /// the loser has built its candidate and entered its own insert; the loser's insert is then held until the winner's
    /// create has returned, so it reaches the server second and gets the real duplicate-key error. Returns the winner's
    /// record and the loser's still-running create.
    /// </summary>
    private async Task<(MongoDBAgentSessionRecord Winner, Task<MongoDBAgentSessionRecord> Loser)> RaceTwoCreatesAsync(
        string sessionId,
        AgentSessionStateBag winnerBag,
        AgentSessionStateBag loserBag,
        Func<DateTimeOffset>? loserClock = null)
    {
        var agent = new FakeSessionAgent();
        var winnerCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FaultInjector loserInjector = FaultInjector.Over(_db.Collection(CollectionName))
            .OnCall("InsertOneAsync", 1, () =>
                HangGuard.WaitAsync(winnerCreated.Task, "the winner's create to return (loser held at InsertOneAsync 1)"));
        var loserStore = CreateStore(collection: loserInjector.Collection, clock: loserClock);
        Task<MongoDBAgentSessionRecord>? loser = null;
        FaultInjector winnerInjector = FaultInjector.Over(_db.Collection(CollectionName))
            .OnCall("InsertOneAsync", 1, async () =>
            {
                loser = Task.Run(() => loserStore.CreateAsync(new(sessionId), new TestSession(loserBag), agent));
                await HangGuard.WaitAsync(
                    loserInjector.Reached("InsertOneAsync", 1), "the loser to reach call 1 to InsertOneAsync");
            });

        MongoDBAgentSessionRecord winner = await CreateStore(collection: winnerInjector.Collection)
            .CreateAsync(new(sessionId), new TestSession(winnerBag), agent);
        winnerCreated.SetResult();
        return (winner, loser!);
    }

    private static MongoConnectionException ConnectionFailure() =>
        new(
            new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            "simulated connection failure");

    /// <summary>
    /// A settable fake clock used to prove default-expiration retry-convergence behavior across elapsed time
    /// without a real sleep: <see cref="Read"/> is passed as the store's injected "now" provider.
    /// </summary>
    private sealed class MutableClock(DateTimeOffset initial)
    {
        public DateTimeOffset Now { get; set; } = initial;

        public DateTimeOffset Read() => Now;
    }
}
