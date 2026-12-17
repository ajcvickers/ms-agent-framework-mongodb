using System.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// The class-scoped shared databases behind <see cref="RealDatabase.ForTestAsync"/>, on the real container. Each test
/// drives the registry with its own synthetic "test class" keys (the nested types below), so no test depends on the
/// state another one left behind.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
public sealed class SharedDatabaseTests
{
    [Fact]
    public async Task ViewsForOneClassShareTheDatabaseAndTheClientAndAnotherClassGetsItsOwn()
    {
        RealDatabase first = await RealDatabase.ForTestAsync(typeof(ShareKey));
        await first.DisposeAsync();
        RealDatabase second = await RealDatabase.ForTestAsync(typeof(ShareKey));
        RealDatabase other = await RealDatabase.ForTestAsync(typeof(OtherShareKey));
        try
        {
            Assert.True(first.IsShared);
            Assert.True(second.IsShared);
            Assert.Equal(first.Name, second.Name);
            Assert.Same(first.Client, second.Client);
            Assert.Same(first.Database, second.Database);
            Assert.StartsWith($"aftest_{nameof(ShareKey)}_", first.Name, StringComparison.Ordinal);

            Assert.True(other.IsShared);
            Assert.NotEqual(first.Name, other.Name);
            Assert.NotSame(first.Client, other.Client);
        }
        finally
        {
            await second.DisposeAsync();
            await other.DisposeAsync();
        }
    }

    [Fact]
    public async Task TheNextViewFindsEveryCollectionEmptiedAndTheIndexesKept()
    {
        RealDatabase first = await RealDatabase.ForTestAsync(typeof(ResetKey));
        await first.EnsureCollectionAsync("records");
        await first.Collection().Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("x"), new CreateIndexOptions { Name = "x_1" }));
        await first.Collection().InsertOneAsync(new BsonDocument { { "_id", 1 }, { "x", 1 } });
        await first.Collection("other").InsertOneAsync(new BsonDocument("_id", 2));
        await first.DisposeAsync();

        RealDatabase second = await RealDatabase.ForTestAsync(typeof(ResetKey));
        try
        {
            Assert.Equal(first.Name, second.Name);
            Assert.Empty(await second.DocumentsAsync());
            Assert.Empty(await second.DocumentsAsync("other"));
            List<string> indexes = (await (await second.Collection().Indexes.ListAsync()).ToListAsync())
                .Select(index => index["name"].AsString)
                .ToList();
            Assert.Contains("x_1", indexes);
            Assert.Contains("_id_", indexes);
        }
        finally
        {
            await second.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("index")]
    [InlineData("collection")]
    [InlineData("view")]
    [InlineData("search index")]
    [InlineData("index replaced as unique")]
    [InlineData("index replaced as TTL")]
    [InlineData("index dropped")]
    [InlineData("validator")]
    public async Task ATestThatChangesTheSharedStructureFailsAtDisposeAndTheNextTestDoesNot(string change)
    {
        Type key = change switch
        {
            "index" => typeof(DriftIndexKey),
            "collection" => typeof(DriftCollectionKey),
            "view" => typeof(DriftViewKey),
            "search index" => typeof(DriftSearchIndexKey),
            "index replaced as unique" => typeof(DriftUniqueKey),
            "index replaced as TTL" => typeof(DriftTtlKey),
            "index dropped" => typeof(DriftDroppedIndexKey),
            _ => typeof(DriftValidatorKey),
        };

        RealDatabase baseline = await RealDatabase.ForTestAsync(key);
        await baseline.EnsureCollectionAsync("records");
        await baseline.Collection().Indexes.CreateOneAsync(XIndex(new CreateIndexOptions { Name = "x_1" }));
        await baseline.Collection().InsertOneAsync(new BsonDocument("_id", 1));
        await baseline.DisposeAsync();

        RealDatabase drifting = await RealDatabase.ForTestAsync(key);
        // Text the report must contain: the changed item, and for a replaced index what changed about it.
        string[] expected;
        switch (change)
        {
            case "index":
                expected = ["added [", "extra_1"];
                await drifting.Collection().Indexes.CreateOneAsync(
                    new CreateIndexModel<BsonDocument>(
                        Builders<BsonDocument>.IndexKeys.Ascending("extra"), new CreateIndexOptions { Name = "extra_1" }));
                break;
            case "collection":
                expected = ["added [", "extra_collection"];
                await drifting.EnsureCollectionAsync("extra_collection");
                break;
            case "view":
                expected = ["added [", "records_view"];
                await drifting.Database.CreateViewAsync<BsonDocument, BsonDocument>(
                    "records_view", "records", new EmptyPipelineDefinition<BsonDocument>());
                break;
            case "search index":
                expected = ["added [", "extra_search"];
                await drifting.Collection().SearchIndexes.CreateOneAsync(
                    new CreateSearchIndexModel(
                        "extra_search", SearchIndexType.Search, new BsonDocument("mappings", new BsonDocument("dynamic", true))));
                await WaitUntilSearchIndexListedAsync(drifting.Collection(), "extra_search");
                break;
            case "index replaced as unique":
                // Same name and keys, different options: only the index specification shows the change.
                expected = ["added [", "removed [", "x_1", "unique"];
                await drifting.ReplaceIndexAsync("records", XIndex(new CreateIndexOptions { Name = "x_1", Unique = true }));
                break;
            case "index replaced as TTL":
                expected = ["added [", "removed [", "x_1", "expireAfterSeconds"];
                await drifting.ReplaceIndexAsync(
                    "records", XIndex(new CreateIndexOptions { Name = "x_1", ExpireAfter = TimeSpan.FromHours(1) }));
                break;
            case "index dropped":
                expected = ["removed [", "x_1"];
                await drifting.Collection().Indexes.DropOneAsync("x_1");
                break;
            default:
                // A collection option (collMod), not an index: only the collection's listCollections options show it.
                // validationAction "warn" so the validator can't reject a later write.
                expected = ["added [", "removed [", "validator", "warn"];
                await drifting.Database.RunCommandAsync<BsonDocument>(
                    new BsonDocument
                    {
                        { "collMod", "records" },
                        { "validator", new BsonDocument("x", new BsonDocument("$exists", true)) },
                        { "validationAction", "warn" },
                    });
                break;
        }

        InvalidOperationException drift =
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await drifting.DisposeAsync());
        Assert.Contains("FreshDatabase", drift.Message, StringComparison.Ordinal);
        foreach (string text in expected)
        {
            Assert.Contains(text, drift.Message, StringComparison.Ordinal);
        }

        if (change == "index dropped")
        {
            Assert.DoesNotContain("added [", drift.Message, StringComparison.Ordinal);
        }

        Assert.Contains(TestContext.Current.Test!.TestDisplayName, drift.Message, StringComparison.Ordinal);

        // The changed structure is the new baseline: the class's next test is not blamed again.
        RealDatabase next = await RealDatabase.ForTestAsync(key);
        Assert.Empty(await next.DocumentsAsync());
        await next.DisposeAsync();
    }

    [Fact]
    public async Task AViewNeverDisposedIsCheckedByTheNextTestAndBlamedOnItsOwnTest()
    {
        // The earlier test asked for the database and then failed before xUnit could dispose it (xUnit skips
        // DisposeAsync when InitializeAsync throws), after adding an index.
        RealDatabase abandoned = await RealDatabase.ForTestNamedAsync(typeof(AbandonedKey), "Earlier.TestThatNeverDisposed");
        await abandoned.Collection().InsertOneAsync(new BsonDocument("_id", 1));
        await abandoned.Collection().Indexes.CreateOneAsync(XIndex(new CreateIndexOptions { Name = "x_1" }));

        // The first view of the class has no baseline to compare with, so it is the baseline: no report yet.
        RealDatabase second = await RealDatabase.ForTestNamedAsync(typeof(AbandonedKey), "Second.TestThatNeverDisposed");
        Assert.Empty(await second.DocumentsAsync());
        await second.Collection().Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("extra"), new CreateIndexOptions { Name = "extra_1" }));
        await second.Collection().InsertOneAsync(new BsonDocument("_id", 2));

        InvalidOperationException drift =
            await Assert.ThrowsAsync<InvalidOperationException>(() => RealDatabase.ForTestAsync(typeof(AbandonedKey)));

        Assert.StartsWith("Second.TestThatNeverDisposed changed the structure", drift.Message, StringComparison.Ordinal);
        Assert.Contains("extra_1", drift.Message, StringComparison.Ordinal);
        Assert.Contains("never disposed", drift.Message, StringComparison.Ordinal);
        Assert.Contains(TestContext.Current.Test!.TestDisplayName, drift.Message, StringComparison.Ordinal);
        Assert.Contains("FreshDatabase", drift.Message, StringComparison.Ordinal);

        // Rebaselined, and a late dispose of the superseded views checks (and reports) nothing.
        await abandoned.DisposeAsync();
        await second.DisposeAsync();
        RealDatabase next = await RealDatabase.ForTestAsync(typeof(AbandonedKey));
        Assert.Empty(await next.DocumentsAsync());
        await next.DisposeAsync();
    }

    [Fact]
    public async Task OneTestAskingTwiceWhileItsFirstViewIsOpenThrowsAndLeavesTheFirstViewAlone()
    {
        RealDatabase first = await RealDatabase.ForTestAsync(typeof(TwiceKey));
        await first.Collection().InsertOneAsync(new BsonDocument("_id", 1));

        InvalidOperationException twice =
            await Assert.ThrowsAsync<InvalidOperationException>(() => RealDatabase.ForTestAsync(typeof(TwiceKey)));

        Assert.Contains(TestContext.Current.Test!.TestDisplayName, twice.Message, StringComparison.Ordinal);
        Assert.Contains("second time", twice.Message, StringComparison.Ordinal);
        Assert.Single(await first.DocumentsAsync());

        await first.DisposeAsync();
        RealDatabase next = await RealDatabase.ForTestAsync(typeof(TwiceKey));
        Assert.Empty(await next.DocumentsAsync());
        await next.DisposeAsync();
    }

    [Fact]
    public async Task ADisposedViewIsBlamedAtItsDisposeUnderItsOwnTestAndNotCheckedAgain()
    {
        RealDatabase baseline = await RealDatabase.ForTestNamedAsync(typeof(DisposedDriftKey), "Baseline.Test");
        await baseline.EnsureCollectionAsync("records");
        await baseline.DisposeAsync();

        RealDatabase drifting = await RealDatabase.ForTestNamedAsync(typeof(DisposedDriftKey), "Drifting.Test");
        await drifting.Collection().Indexes.CreateOneAsync(XIndex(new CreateIndexOptions { Name = "x_1" }));
        InvalidOperationException drift =
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await drifting.DisposeAsync());
        Assert.StartsWith("Drifting.Test changed the structure", drift.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("never disposed", drift.Message, StringComparison.Ordinal);

        // Disposed, so neither a second dispose nor the next test's call reports it again.
        await drifting.DisposeAsync();
        RealDatabase next = await RealDatabase.ForTestAsync(typeof(DisposedDriftKey));
        await next.DisposeAsync();
    }

    [Fact]
    public async Task AResetBlockedByALeftoverTransactionFailsAtItsDeadlineWithAdvice()
    {
        RealDatabase leaver = await RealDatabase.ForTestAsync(typeof(StrandedKey));
        await leaver.Collection().InsertOneAsync(new BsonDocument { { "_id", 1 }, { "x", 0 } });
        using IClientSessionHandle session = await leaver.Client.StartSessionAsync();
        session.StartTransaction();
        await leaver.Collection().UpdateOneAsync(
            session, Builders<BsonDocument>.Filter.Eq("_id", 1), Builders<BsonDocument>.Update.Set("x", 1));
        await leaver.DisposeAsync();

        TimeSpan previous = ClassDatabases.ResetTimeout;
        ClassDatabases.ResetTimeout = TimeSpan.FromSeconds(2);
        try
        {
            var elapsed = Stopwatch.StartNew();
            TimeoutException timeout =
                await Assert.ThrowsAsync<TimeoutException>(() => RealDatabase.ForTestAsync(typeof(StrandedKey)));
            elapsed.Stop();

            Assert.Contains("FreshDatabase", timeout.Message, StringComparison.Ordinal);
            Assert.Contains("transaction", timeout.Message, StringComparison.Ordinal);
            Assert.Contains("too large", timeout.Message, StringComparison.Ordinal);
            Assert.Contains("gave up after", timeout.Message, StringComparison.Ordinal);
            Assert.Contains(ClassDatabases.ResetTimeoutVariable, timeout.Message, StringComparison.Ordinal);
            Assert.True(elapsed.Elapsed >= TimeSpan.FromSeconds(1.5), $"Failed after {elapsed.Elapsed}, before the deadline.");
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(20), $"Failed only after {elapsed.Elapsed}.");

            // The server stopped the timed-out delete too: once the lock is released it doesn't empty the collection
            // under whatever runs next.
            await leaver.Collection().InsertOneAsync(new BsonDocument("_id", 2));
        }
        finally
        {
            ClassDatabases.ResetTimeout = previous;
            await session.AbortTransactionAsync();
        }

        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.Equal(2, (await leaver.DocumentsAsync()).Count);

        // Once the transaction is gone the reset goes through.
        RealDatabase next = await RealDatabase.ForTestAsync(typeof(StrandedKey));
        Assert.Empty(await next.DocumentsAsync());
        await next.DisposeAsync();
    }

    [Fact]
    [FreshDatabase("test of the method-level opt-out")]
    public async Task FreshDatabaseOnTheTestMethodGivesItsOwnDatabaseDroppedAtDispose()
    {
        using var observer = new MongoClient(await UriAsync());
        RealDatabase first = await RealDatabase.ForTestAsync(typeof(FreshMethodKey));
        RealDatabase second = await RealDatabase.ForTestAsync(typeof(FreshMethodKey));
        try
        {
            Assert.False(first.IsShared);
            Assert.NotEqual(first.Name, second.Name);
            await AssertDroppedAtDisposeAsync(observer, first);
            await AssertDroppedAtDisposeAsync(observer, second);
        }
        finally
        {
            await observer.DropDatabaseAsync(first.Name);
            await observer.DropDatabaseAsync(second.Name);
        }
    }

    [Theory]
    [InlineData(typeof(FreshClassKey))]
    [InlineData(typeof(FreshDerivedKey))]
    public async Task FreshDatabaseOnTheTestClassOrABaseClassGivesItsOwnDatabaseDroppedAtDispose(Type key)
    {
        using var observer = new MongoClient(await UriAsync());
        RealDatabase db = await RealDatabase.ForTestAsync(key);
        try
        {
            Assert.False(db.IsShared);
            Assert.StartsWith($"aftest_{key.Name}_", db.Name, StringComparison.Ordinal);
            await AssertDroppedAtDisposeAsync(observer, db);
        }
        finally
        {
            await observer.DropDatabaseAsync(db.Name);
        }
    }

    [Fact]
    public async Task ForSharedTestEnsuresTheCollectionsAndTheNextViewFindsThemEmpty()
    {
        RealDatabase first = await RealDatabase.ForSharedTestAsync(typeof(SharedHelperKey), "records", "other");
        await first.Collection().InsertOneAsync(new BsonDocument("_id", 1));
        await first.DisposeAsync();

        RealDatabase second = await RealDatabase.ForSharedTestAsync(typeof(SharedHelperKey), "records", "other");
        try
        {
            Assert.True(second.IsShared);
            Assert.Equal(first.Name, second.Name);
            List<string> names = await (await second.Database.ListCollectionNamesAsync()).ToListAsync();
            Assert.Contains("records", names);
            Assert.Contains("other", names);
            Assert.Empty(await second.DocumentsAsync());
        }
        finally
        {
            await second.DisposeAsync();
        }
    }

    [Fact]
    [FreshDatabase("test of the opt-out through ForSharedTestAsync")]
    public async Task ForSharedTestHonoursFreshDatabaseAndLeavesTheFreshDatabaseWithoutTheCollections()
    {
        using var observer = new MongoClient(await UriAsync());
        RealDatabase db = await RealDatabase.ForSharedTestAsync(typeof(SharedHelperFreshKey), "records");
        try
        {
            Assert.False(db.IsShared);
            Assert.Empty(await (await db.Database.ListCollectionNamesAsync()).ToListAsync());
            await AssertDroppedAtDisposeAsync(observer, db);
        }
        finally
        {
            await observer.DropDatabaseAsync(db.Name);
        }
    }

    [Fact]
    public async Task ForSharedTestReleasesTheViewAndRethrowsTheOriginalWhenEnsuringFails()
    {
        // A '$' in a collection name is refused by the server (InvalidNamespace), not an "already exists".
        MongoCommandException failure = await Assert.ThrowsAsync<MongoCommandException>(() =>
            RealDatabase.ForSharedTestAsync(typeof(SharedHelperFailKey), "records", "bad$name"));
        Assert.NotEqual(48, failure.Code);

        // The view was released: asking again is neither "a second view while the first is open" nor a drift report
        // (the baseline is taken from the first view that closes, which saw "records" only).
        RealDatabase next = await RealDatabase.ForSharedTestAsync(typeof(SharedHelperFailKey), "records");
        await next.DisposeAsync();
    }

    [Fact]
    public async Task EnsureCollectionTwiceAndDisposeTwiceAreHarmlessAndLeaveTheSharedClientUsable()
    {
        RealDatabase shared = await RealDatabase.ForTestAsync(typeof(IdempotentKey));
        await shared.EnsureCollectionAsync("records");
        await shared.EnsureCollectionAsync("records");
        await shared.DisposeAsync();
        await shared.DisposeAsync();

        // The shared client is still open: the view's dispose neither dropped the database nor disposed the client.
        Assert.Contains("records", await (await shared.Database.ListCollectionNamesAsync()).ToListAsync());
        RealDatabase next = await RealDatabase.ForTestAsync(typeof(IdempotentKey));
        Assert.Same(shared.Client, next.Client);
        await next.Collection().InsertOneAsync(new BsonDocument("_id", 1));
        await next.DisposeAsync();

        RealDatabase fresh = await RealDatabase.CreateAsync(nameof(EnsureCollectionTwiceAndDisposeTwiceAreHarmlessAndLeaveTheSharedClientUsable));
        try
        {
            Assert.False(fresh.IsShared);
            await fresh.EnsureCollectionAsync("records");
            await fresh.EnsureCollectionAsync("records");
            Assert.Contains("records", await (await fresh.Database.ListCollectionNamesAsync()).ToListAsync());
        }
        finally
        {
            await fresh.DisposeAsync();
        }
    }

    [Fact]
    public async Task TheRegisteredExternalCleanupDropsTheClassDatabasesItCreated()
    {
        RealDatabase x = await RealDatabase.ForTestAsync(typeof(CleanupKeyX));
        RealDatabase y = await RealDatabase.ForTestAsync(typeof(CleanupKeyY));
        await x.EnsureCollectionAsync("records");
        await y.EnsureCollectionAsync("records");
        await x.DisposeAsync();
        await y.DisposeAsync();

        Assert.True(MongoTestEnvironment.HasExternalCleanup(ClassDatabases.DropAllAsync));

        using var observer = new MongoClient(await UriAsync());
        try
        {
            List<string> before = await (await observer.ListDatabaseNamesAsync()).ToListAsync();
            Assert.Contains(x.Name, before);
            Assert.Contains(y.Name, before);

            // DropAllAsync is DropAsync over every key; dropping only this test's keys leaves other classes' databases alone.
            await ClassDatabases.DropAsync([typeof(CleanupKeyX), typeof(CleanupKeyY)]);

            List<string> after = await (await observer.ListDatabaseNamesAsync()).ToListAsync();
            Assert.DoesNotContain(x.Name, after);
            Assert.DoesNotContain(y.Name, after);
        }
        finally
        {
            await observer.DropDatabaseAsync(x.Name);
            await observer.DropDatabaseAsync(y.Name);
        }
    }

    private static CreateIndexModel<BsonDocument> XIndex(CreateIndexOptions options) =>
        new(Builders<BsonDocument>.IndexKeys.Ascending("x"), options);

    private static async Task AssertDroppedAtDisposeAsync(MongoClient observer, RealDatabase db)
    {
        await db.Collection().InsertOneAsync(new BsonDocument("_id", 1));
        Assert.Contains(db.Name, await (await observer.ListDatabaseNamesAsync()).ToListAsync());

        await db.DisposeAsync();

        Assert.DoesNotContain(db.Name, await (await observer.ListDatabaseNamesAsync()).ToListAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => db.Client.ListDatabaseNamesAsync());
    }

    private static async Task WaitUntilSearchIndexListedAsync(IMongoCollection<BsonDocument> collection, string name)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            List<BsonDocument> listed = await (await collection.SearchIndexes.ListAsync()).ToListAsync();
            if (listed.Any(index => index["name"].AsString == name))
            {
                return;
            }

            Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(30), $"Search index {name} was never listed.");
            await Task.Delay(100);
        }
    }

    private static async Task<string> UriAsync()
    {
        await AtlasLocalFixture.EnsureStartedAsync();
        return MongoTestEnvironment.Uri;
    }

    // Synthetic test-class keys: one (or a pair) per test, so the registry state each test sees is its own.
    private sealed class ShareKey;

    private sealed class OtherShareKey;

    private sealed class ResetKey;

    private sealed class DriftIndexKey;

    private sealed class DriftCollectionKey;

    private sealed class DriftViewKey;

    private sealed class DriftSearchIndexKey;

    private sealed class DriftUniqueKey;

    private sealed class DriftTtlKey;

    private sealed class DriftDroppedIndexKey;

    private sealed class DriftValidatorKey;

    private sealed class AbandonedKey;

    private sealed class TwiceKey;

    private sealed class DisposedDriftKey;

    private sealed class StrandedKey;

    private sealed class FreshMethodKey;

    [FreshDatabase("test of the class-level opt-out")]
    private sealed class FreshClassKey;

    [FreshDatabase("test of the opt-out inherited from a base class")]
    private class FreshBase;

    private sealed class FreshDerivedKey : FreshBase;

    private sealed class IdempotentKey;

    private sealed class SharedHelperKey;

    private sealed class SharedHelperFreshKey;

    private sealed class SharedHelperFailKey;

    private sealed class CleanupKeyX;

    private sealed class CleanupKeyY;
}

/// <summary>The parts of the shared-database infrastructure that need no server.</summary>
public sealed class SharedDatabaseUnitTests
{
    [Fact]
    public void DefaultOrderLeavesTheOrderAlone()
    {
        int[] cases = [3, 1, 4, 1, 5, 9, 2, 6];

        Assert.Equal(cases, TestOrder.Apply(TestOrder.Parse(null), cases));
        Assert.Equal(cases, TestOrder.Apply(TestOrder.Parse(""), cases));
        Assert.Equal(cases, TestOrder.Apply(TestOrder.Parse("default"), cases));
    }

    [Fact]
    public void ReverseOrderReversesTheOrder()
    {
        int[] cases = [3, 1, 4, 1, 5, 9, 2, 6];

        Assert.Equal([6, 2, 9, 5, 1, 4, 1, 3], TestOrder.Apply(TestOrder.Parse("reverse"), cases));
    }

    [Fact]
    public void ShuffleIsADeterministicPermutationForASeed()
    {
        int[] cases = Enumerable.Range(0, 50).ToArray();

        IReadOnlyList<int> one = TestOrder.Apply(TestOrder.Parse("shuffle:1"), cases);
        IReadOnlyList<int> again = TestOrder.Apply(TestOrder.Parse("shuffle:1"), cases);
        IReadOnlyList<int> two = TestOrder.Apply(TestOrder.Parse("shuffle:2"), cases);

        Assert.Equal(one, again);
        Assert.Equal(cases, one.OrderBy(value => value));
        Assert.Equal(cases, two.OrderBy(value => value));
        Assert.NotEqual(cases, one);
        Assert.NotEqual(one, two);
    }

    [Theory]
    [InlineData("backwards")]
    [InlineData("shuffle")]
    [InlineData("shuffle:")]
    [InlineData("shuffle:x")]
    public void AnUnknownOrderIsRejected(string value)
    {
        ArgumentException rejected = Assert.Throws<ArgumentException>(() => TestOrder.Parse(value));
        Assert.Contains("AF_TEST_ORDER", rejected.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExternalCleanupsAllRunEvenWhenOneFailsAndTheFailureIsReported()
    {
        var ran = new List<string>();
        List<Func<Task>> cleanups =
        [
            () => { ran.Add("first"); return Task.CompletedTask; },
            () => { ran.Add("second"); throw new InvalidOperationException("drop failed"); },
            async () => { await Task.Yield(); ran.Add("third"); },
        ];

        AggregateException failure =
            await Assert.ThrowsAsync<AggregateException>(() => MongoTestEnvironment.RunCleanupsAsync(cleanups));

        Assert.Equal(["first", "second", "third"], ran);
        Assert.Equal("drop failed", Assert.Single(failure.InnerExceptions).Message);
    }

    [Fact]
    public async Task AFailedClassDatabaseCreationIsCachedSoEveryTestOfTheClassFailsFastWithTheSameException()
    {
        int calls = 0;
        Func<Type, Task<ClassDatabase>> failing = _ =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("MongoDB is not available.");
        };

        InvalidOperationException first = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ClassDatabases.GetAsync(typeof(FailedCreationKey), failing));
        InvalidOperationException second = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ClassDatabases.GetAsync(typeof(FailedCreationKey), failing));

        Assert.Same(first, second);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(null, 30.0)]
    [InlineData("", 30.0)]
    [InlineData(" ", 30.0)]
    [InlineData("5", 5.0)]
    [InlineData("1.5", 1.5)]
    [InlineData("120", 120.0)]
    public void TheResetDeadlineVariableIsSecondsAndUnsetMeansTheDefault(string? value, double seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), ClassDatabases.ParseResetTimeout(value));

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("1,5")]
    [InlineData("NaN")]
    [InlineData("1e9")]
    public void AnInvalidResetDeadlineVariableFailsLoudly(string value)
    {
        InvalidOperationException rejected =
            Assert.Throws<InvalidOperationException>(() => ClassDatabases.ParseResetTimeout(value));
        Assert.Contains(ClassDatabases.ResetTimeoutVariable, rejected.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheFreshDatabaseLookupThrowsOutsideARunningTestInsteadOfFallingBackToShared()
    {
        Task<bool> outside;
        // With the execution context's flow suppressed, the task sees no xUnit test context (TestContext.Current is
        // async-local), as code outside any test would.
        using (ExecutionContext.SuppressFlow())
        {
            outside = Task.Run(() => FreshDatabaseAttribute.AppliesTo(typeof(FailedCreationKey)));
        }

        InvalidOperationException rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => outside);
        Assert.Contains("outside a running xUnit test", rejected.Message, StringComparison.Ordinal);
        Assert.False(FreshDatabaseAttribute.AppliesTo(typeof(FailedCreationKey)));
    }

    [Fact]
    public async Task DroppingClassDatabasesRunsTheDropsConcurrentlyAndReportsEveryFailure()
    {
        // Real clients with no server behind them (500 ms server selection timeout): each drop fails with a
        // TimeoutException. Run one after another, eight would take at least 4 s.
        Type[] keys = [typeof(DropKey1), typeof(DropKey2), typeof(DropKey3), typeof(DropKey4), typeof(DropKey5), typeof(DropKey6), typeof(DropKey7), typeof(DropKey8)];
        var clients = new List<MongoClient>();
        foreach (Type key in keys)
        {
            var client = new MongoClient(LazyCollection.UnreachableConnectionString("classdatabases"));
            clients.Add(client);
            await ClassDatabases.GetAsync(key, type => Task.FromResult(new ClassDatabase(type, client, $"unreachable_{type.Name}")));
        }

        var elapsed = Stopwatch.StartNew();
        AggregateException failure = await Assert.ThrowsAsync<AggregateException>(() => ClassDatabases.DropAsync(keys));
        elapsed.Stop();

        Assert.Equal(keys.Length, failure.InnerExceptions.Count);
        Assert.All(failure.InnerExceptions, exception => Assert.IsType<TimeoutException>(exception));
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(3), $"The drops took {elapsed.Elapsed}, as if run one after another.");
        foreach (MongoClient client in clients)
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => client.ListDatabaseNamesAsync());
        }
    }

    private sealed class FailedCreationKey;

    private sealed class DropKey1;

    private sealed class DropKey2;

    private sealed class DropKey3;

    private sealed class DropKey4;

    private sealed class DropKey5;

    private sealed class DropKey6;

    private sealed class DropKey7;

    private sealed class DropKey8;
}
