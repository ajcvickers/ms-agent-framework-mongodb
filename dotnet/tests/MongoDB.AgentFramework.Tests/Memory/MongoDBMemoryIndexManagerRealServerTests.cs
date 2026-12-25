using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// <see cref="MongoDBMemoryIndexManager"/> against a real Atlas Local server: List/Get/Validate/Ensure/Create/Update/Drop
/// and their idempotence, with call counts taken from a <see cref="FaultInjector"/> over the real collection.
/// Real-server observations that differ from the hand-written double the tests used before are noted on each test.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-index-management")]
[FreshDatabase("Its tests create, list, update and drop a vector search index.")]
public sealed class MongoDBMemoryIndexManagerRealServerTests : MemoryRealServerTestBase
{
    private MongoDBMemoryIndexManager CreateManager(IMongoCollection<BsonDocument>? collection = null) =>
        new(collection ?? Collection, new MongoDBVectorSearchIndexDefinition(FacadeIndex, "embedding", 3));

    // Real server vs double: an index is Building (not queryable) for about a second after it is created, where the
    // double's indexes were Ready at once. Tests that Validate/Get an index created by the helper wait for queryable first.

    [Fact]
    public async Task GetIndexReturnsNullWhenMissingAndNeverMutates()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        MongoDBIndexInfo? index = await manager.GetIndexAsync();

        Assert.Null(index);
        Assert.Equal(0, injector.CallCount("SearchIndexes.CreateOneAsync"));
        Assert.Equal(0, injector.CallCount("SearchIndexes.UpdateAsync"));
        Assert.Equal(0, injector.CallCount("SearchIndexes.DropOneAsync"));
        Assert.Empty(await ListRealIndexesAsync());
    }

    [Fact]
    public async Task GetIndexReturnsInspectedSnapshotWhenPresent()
    {
        await PrepareAsync();
        await CreateRealIndexAsync();
        await WaitQueryableAsync(FacadeIndex);
        MongoDBMemoryIndexManager manager = CreateManager();

        MongoDBIndexInfo? index = await manager.GetIndexAsync();

        Assert.NotNull(index);
        Assert.Equal(FacadeIndex, index!.Name);
        Assert.Equal(MongoDBIndexStatus.Ready, index.Status);
        Assert.True(index.Queryable);
    }

    [Fact]
    public async Task ListIndexesReturnsEveryIndexWithoutMutating()
    {
        await PrepareAsync();
        await CreateRealIndexAsync(FacadeIndex);
        await CreateRealIndexAsync("other_index");
        var injector = FaultInjector.Over(Collection);
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        IReadOnlyList<MongoDBIndexInfo> indexes = await manager.ListIndexesAsync();

        Assert.Equal(2, indexes.Count);
        Assert.Contains(indexes, i => i.Name == FacadeIndex);
        Assert.Contains(indexes, i => i.Name == "other_index");
        Assert.Equal(0, injector.CallCount("SearchIndexes.CreateOneAsync"));
        Assert.Equal(0, injector.CallCount("SearchIndexes.UpdateAsync"));
        Assert.Equal(0, injector.CallCount("SearchIndexes.DropOneAsync"));
    }

    [Fact]
    public async Task ValidateThrowsMissingWhenIndexDoesNotExist()
    {
        await PrepareAsync();
        MongoDBMemoryIndexManager manager = CreateManager();

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => manager.ValidateIndexAsync());
    }

    [Fact]
    public async Task ValidateDistinguishesActionableMismatchFromCompatibleDifference()
    {
        await PrepareAsync();
        await CreateRealIndexAsync(FacadeIndex, 3, "extra_field");
        await WaitQueryableAsync(FacadeIndex);
        MongoDBMemoryIndexManager manager = CreateManager();

        // An extra, unrequired filter field is a compatible difference (does not break the manager's own
        // required filter fields), so validation must succeed rather than throw.
        MongoDBIndexComparison comparison = await manager.ValidateIndexAsync();

        Assert.True(comparison.IsCompatible);
        Assert.Contains(comparison.CompatibleDifferences, d => d.Contains("extra_field"));
    }

    [Fact]
    public async Task ValidateThrowsMismatchForWrongDimensions()
    {
        await PrepareAsync();
        await CreateRealIndexAsync(FacadeIndex, 99);
        await WaitQueryableAsync(FacadeIndex);
        MongoDBMemoryIndexManager manager = CreateManager();

        MongoDBIndexMismatchException exception = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => manager.ValidateIndexAsync());
        Assert.Contains("dimensions", exception.Message);
    }

    [Fact]
    public async Task EnsureCreatesIndexOnlyWhenExplicitlyCalledAndNeverOnGetOrValidate()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        await manager.GetIndexAsync();
        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => manager.ValidateIndexAsync());
        Assert.Equal(0, injector.CallCount("SearchIndexes.CreateOneAsync"));
        Assert.Empty(await ListRealIndexesAsync());

        MongoDBIndexInfo info = await manager.EnsureIndexAsync();

        Assert.Equal(FacadeIndex, info.Name);
        Assert.Equal(1, injector.CallCount("SearchIndexes.CreateOneAsync"));
        Assert.Contains(await ListRealIndexesAsync(), i => i["name"] == FacadeIndex);
    }

    [Fact]
    public async Task ConcurrentEnsureCallsAllSucceedWithExactlyOneWinningCreate()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        // Several genuinely concurrent Ensure calls race on the real server. A sequential duplicate create is a no-op on
        // Atlas Local, but when creates truly overlap the loser gets MongoCommandException 'Command createSearchIndexes
        // failed: duplicate index names for the same collection: <id>.' (not code 68, no "already exists"). The double
        // rejected losers with code 68, which hid that MongoDBSearchIndexes.IsAlreadyExists missed this shape; it now
        // recognises it, so every caller still ends up with the one index.
        MongoDBIndexInfo[] results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => manager.EnsureIndexAsync()));

        Assert.All(results, result => Assert.Equal(FacadeIndex, result.Name));
        Assert.True(injector.CallCount("SearchIndexes.CreateOneAsync") >= 1);
        Assert.Single(await ListRealIndexesAsync());
    }

    // R-081: on a new database nothing has been stored yet, so the collection does not exist and the server rejects the
    // index. These tests skip PrepareAsync, which is what hid it.
    [Fact]
    public async Task EnsureCreatesTheCollectionWhenItDoesNotExist()
    {
        MongoDBMemoryIndexManager manager = CreateManager();

        MongoDBIndexInfo info = await manager.EnsureIndexAsync(waitUntilReady: true, timeout: TimeSpan.FromMinutes(1));

        Assert.True(info.Queryable);
        Assert.Equal([CollectionName], await (await Db.Database.ListCollectionNamesAsync()).ToListAsync());
    }

    [Fact]
    public async Task ConcurrentEnsureCallsAllSucceedWhenTheCollectionDoesNotExist()
    {
        MongoDBMemoryIndexManager manager = CreateManager();

        MongoDBIndexInfo[] results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => manager.EnsureIndexAsync()));

        Assert.All(results, result => Assert.Equal(FacadeIndex, result.Name));
        Assert.Single(await ListRealIndexesAsync());
    }

    // A current server accepts creating a collection that already exists with the same options. One that answers
    // NamespaceExists instead is covered by MongoDBSearchIndexesTests.CreateMapsTheSecondMissingCollectionFailureInsteadOfLooping.
    [Fact]
    public async Task EnsureSucceedsWhenAnotherCallerCreatesTheCollectionFirst()
    {
        var injector = FaultInjector.Over(Collection);
        injector.OnCall("Database.CreateCollectionAsync", 1, () => Db.Database.CreateCollectionAsync(CollectionName));
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        MongoDBIndexInfo info = await manager.EnsureIndexAsync();

        Assert.Equal(FacadeIndex, info.Name);
        Assert.Equal(1, injector.CallCount("Database.CreateCollectionAsync"));
    }

    // A provisioner that may only manage search indexes must not start needing the createCollection privilege.
    [Fact]
    public async Task EnsureNeverTriesToCreateACollectionThatExists()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        await manager.EnsureIndexAsync();
        await manager.EnsureIndexAsync();

        Assert.Equal(0, injector.CallCount("Database.CreateCollectionAsync"));
    }

    [Fact]
    public async Task EnsureReportsAMissingPrivilegeToCreateTheCollection()
    {
        // Simulates an identity without createCollection: the test server runs without authentication.
        MongoCommandException denied = ServerErrors.CommandFailed(13, "Unauthorized", "not authorized to create");
        var injector = FaultInjector.Over(Collection).FailBefore("Database.CreateCollectionAsync", 1, denied);
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        MongoDBIndexPrivilegeException exception = await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(
            () => manager.EnsureIndexAsync());

        Assert.Same(denied, exception.InnerException);
    }

    [Fact]
    public async Task CreateOnlyDoesNotCreateAMissingCollection()
    {
        MongoDBMemoryIndexManager manager = CreateManager();

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => manager.CreateIndexAsync());

        // What Ensure recognises as a missing collection, as the real server reports it.
        Assert.Equal(26, Assert.IsType<MongoCommandException>(exception.InnerException).Code);
        Assert.Empty(await (await Db.Database.ListCollectionNamesAsync()).ToListAsync());
    }

    [Fact]
    public async Task ConcurrentDropCallsAllSucceedAsIdempotentNoOps()
    {
        await PrepareAsync();
        await CreateRealIndexAsync();
        MongoDBMemoryIndexManager manager = CreateManager();

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => manager.DropIndexAsync()));

        await WaitForIndexAbsentAsync(FacadeIndex);
    }

    private async Task WaitForIndexAbsentAsync(string name)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while ((await ListRealIndexesAsync()).Any(i => i["name"] == name))
        {
            Assert.True(DateTime.UtcNow < deadline, $"Index '{name}' was still listed after 30 s.");
            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    [Fact]
    public async Task CreateSucceedsWhenTheIndexIsMissing()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        MongoDBIndexInfo info = await manager.CreateIndexAsync();

        // Real server vs double: the double reported Ready at once; Atlas Local returns Building (not queryable) straight
        // after the create and becomes Ready about a second later, so either is a correct answer here.
        Assert.Equal(FacadeIndex, info.Name);
        Assert.True(
            info.Status is MongoDBIndexStatus.Building or MongoDBIndexStatus.Ready,
            $"Unexpected status {info.Status}.");
        Assert.Equal(1, injector.CallCount("SearchIndexes.CreateOneAsync"));
        Assert.Contains(await ListRealIndexesAsync(), i => i["name"] == FacadeIndex);
    }

    [Fact]
    public async Task CreateFailsImmediatelyWhenTheIndexAlreadyExistsWithoutAttemptingTheDriverCall()
    {
        await PrepareAsync();
        await CreateRealIndexAsync();
        var injector = FaultInjector.Over(Collection);
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        // Create-only pre-checks existence before ever calling CreateOneAsync.
        await Assert.ThrowsAsync<MongoDBIndexAlreadyExistsException>(() => manager.CreateIndexAsync());

        Assert.Equal(0, injector.CallCount("SearchIndexes.CreateOneAsync"));
    }

    // The update tests that need a real update are in MongoDBMemoryIndexManagerFaultTests, not here: Atlas Local rejects
    // updateSearchIndex for a vectorSearch index ('Command updateSearchIndex failed: "mappings" is required.': it validates
    // the new definition as a `search` index, and the command has no type field), so a successful update can't be
    // exercised. Those tests assert the manager's request and the server's rejection.
    [Fact]
    public async Task UpdateThrowsMissingWhenIndexDoesNotExist()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => manager.UpdateIndexAsync());
        Assert.Equal(0, injector.CallCount("SearchIndexes.UpdateAsync"));
    }

    [Fact]
    public async Task DropIsIdempotentNoOpWhenAlreadyAbsent()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        await manager.DropIndexAsync();

        Assert.Equal(1, injector.CallCount("SearchIndexes.DropOneAsync"));
    }

    [Fact]
    public async Task EnsureThrowsMismatchForWrongIndexTypeWithoutAttemptingUpdate()
    {
        await PrepareAsync();
        await Collection.SearchIndexes.CreateOneAsync(new CreateSearchIndexModel(
            FacadeIndex,
            SearchIndexType.Search,
            new BsonDocument { { "mappings", new BsonDocument("dynamic", true) } }));
        await WaitForIndexListedAsync(FacadeIndex);
        var injector = FaultInjector.Over(Collection);
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        // Real server vs double: Atlas Local accepts a `search`-type index under the name the manager expects as
        // vectorSearch, so the wrong-type case can be made real.
        MongoDBIndexMismatchException exception = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => manager.EnsureIndexAsync());

        Assert.Contains("found type 'search'", exception.Message, StringComparison.OrdinalIgnoreCase);
        // Replacing the definition would not change the type, so the message must not suggest it.
        Assert.DoesNotContain("Update", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, injector.CallCount("SearchIndexes.UpdateAsync"));
        Assert.Equal(0, injector.CallCount("SearchIndexes.CreateOneAsync"));
    }
}
