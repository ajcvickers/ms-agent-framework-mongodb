using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// <see cref="MongoDBRAGIndexManager"/> against a real Atlas Local server: List/Get/Validate/Ensure/Create/Update/Drop,
/// Hybrid's two indexes, and their idempotence, with call counts taken from a <see cref="FaultInjector"/> over the real
/// collection and state read from the real index listing. Real-server observations that differ from the hand-written
/// double these tests used before are noted on each test. The failure-injection and deadline tests are in
/// <see cref="MongoDBRAGIndexManagerFaultTests"/>, and the no-server (constructor and ownership) tests in
/// <see cref="MongoDBRAGIndexManagerLifecycleTests"/>.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-index-management")]
[FreshDatabase("Its tests create, update and drop vector and search indexes.")]
public sealed class MongoDBRAGIndexManagerRealServerTests : RAGRealServerTestBase
{
    private const string VectorName = "facade_vector";
    private const string SearchName = "facade_search";
    private const string Create = "SearchIndexes.CreateOneAsync";
    private const string Update = "SearchIndexes.UpdateAsync";
    private const string Drop = "SearchIndexes.DropOneAsync";

    private static readonly TimeSpan IndexDeadline = TimeSpan.FromSeconds(30);

    // Real server vs double (every test here): a new index is listed at once as PENDING (not queryable), so the manager's
    // returned MongoDBIndexInfo is Building, and it is queryable within about 0.1 to 1 s; the double's indexes were READY at
    // once. Validate requires readiness by default and throws MongoDBIndexNotReadyException ("is not queryable") on a
    // PENDING index, so tests that Validate an index they created wait for it to be queryable first.

    private MongoDBRAGIndexManager CreateManager(
        bool vector = true,
        bool search = false,
        IMongoCollection<BsonDocument>? collection = null) =>
        new(collection ?? Collection, vector ? VectorDef() : null, search ? SearchDef() : null);

    private static MongoDBVectorSearchIndexDefinition VectorDef(int dimensions = 3, params string[] filterFieldPaths) =>
        new(VectorName, "embedding", dimensions, filterFieldPaths: filterFieldPaths);

    private static MongoDBSearchIndexDefinition SearchDef() => new(SearchName, ["text"]);

    private async Task CreateRealVectorAsync(
        MongoDBVectorSearchIndexDefinition? definition = null, bool waitQueryable = true)
    {
        MongoDBVectorSearchIndexDefinition d = definition ?? VectorDef();
        await Collection.SearchIndexes.CreateOneAsync(new CreateSearchIndexModel(
            d.IndexName, SearchIndexType.VectorSearch, VectorSearchIndexEquivalence.BuildDefinition(d)));
        await RAGSearchHelpers.WaitForIndexAsync(Collection, d.IndexName, waitQueryable, IndexDeadline);
    }

    /// <summary>Creates a real <c>search</c> index named <see cref="SearchName"/> whose mappings are <paramref name="mappings"/>.</summary>
    private async Task CreateRealSearchAsync(BsonDocument mappings, bool waitQueryable = true)
    {
        await Collection.SearchIndexes.CreateOneAsync(new CreateSearchIndexModel(
            SearchName, SearchIndexType.Search, new BsonDocument("mappings", mappings)));
        await RAGSearchHelpers.WaitForIndexAsync(Collection, SearchName, waitQueryable, IndexDeadline);
    }

    private async Task CreateRealSearchAsync(bool waitQueryable = true) =>
        await CreateRealSearchAsync(
            SearchIndexEquivalence.BuildDefinition(SearchDef())["mappings"].AsBsonDocument, waitQueryable);

    private static BsonDocument FieldMappings(params (string Path, string Type)[] fields)
    {
        var fieldDocument = new BsonDocument();
        foreach ((string path, string type) in fields)
        {
            fieldDocument[path] = new BsonDocument("type", type);
        }

        return new BsonDocument { { "dynamic", false }, { "fields", fieldDocument } };
    }

    /// <summary>
    /// Polls the real listing until <paramref name="name"/> reports status <c>READY</c> and, when given, a latest
    /// definition whose first vector field has <paramref name="dimensions"/> dimensions; bounded. Atlas Local 9.0.9 lists
    /// an updated index as BUILDING with <c>queryable: true</c> for about 3 s, so queryable alone is not "updated".
    /// </summary>
    private async Task<BsonDocument> WaitForReadyVectorAsync(string name, int dimensions)
    {
        DateTime stop = DateTime.UtcNow + IndexDeadline;
        while (true)
        {
            BsonDocument? index = (await RAGSearchHelpers.ListIndexesAsync(Collection)).FirstOrDefault(i => i["name"] == name);
            if (index is not null
                && index["status"] == "READY"
                && index["latestDefinition"]["fields"][0]["numDimensions"].ToInt32() == dimensions)
            {
                return index;
            }

            Assert.True(DateTime.UtcNow < stop, $"Search index '{name}' was not READY with {dimensions} dimensions within {IndexDeadline.TotalSeconds:0} s.");
            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    private async Task AssertNoMutationsAsync(FaultInjector injector, params string[] listedNames)
    {
        Assert.Equal(0, injector.CallCount(Create));
        Assert.Equal(0, injector.CallCount(Update));
        Assert.Equal(0, injector.CallCount(Drop));
        List<BsonDocument> indexes = await RAGSearchHelpers.ListIndexesAsync(Collection);
        Assert.Equal(
            listedNames.OrderBy(name => name, StringComparer.Ordinal),
            indexes.Select(index => index["name"].AsString).OrderBy(name => name, StringComparer.Ordinal));
    }

    [Fact]
    public async Task GetVectorSearchIndexReturnsNullWhenMissingAndNeverMutates()
    {
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGIndexManager manager = CreateManager(collection: injector.Collection);

        Assert.Null(await manager.GetVectorSearchIndexAsync());
        await AssertNoMutationsAsync(injector);
    }

    [Fact]
    public async Task ListIndexesReturnsBothVectorAndSearchIndexes()
    {
        await CreateRealVectorAsync(waitQueryable: false);
        await CreateRealSearchAsync(waitQueryable: false);
        MongoDBRAGIndexManager manager = CreateManager(search: true);

        IReadOnlyList<MongoDBIndexInfo> indexes = await manager.ListIndexesAsync();

        Assert.Equal(2, indexes.Count);
        Assert.Contains(indexes, index => index.Name == VectorName);
        Assert.Contains(indexes, index => index.Name == SearchName);
    }

    [Fact]
    public async Task ValidateVectorThrowsMissingWhenAbsent()
    {
        MongoDBRAGIndexManager manager = CreateManager();

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => manager.ValidateVectorSearchIndexAsync());
    }

    [Fact]
    public async Task ValidateVectorThrowsMismatchOnWrongDimensions()
    {
        await CreateRealVectorAsync(VectorDef(dimensions: 99));
        MongoDBRAGIndexManager manager = CreateManager();

        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => manager.ValidateVectorSearchIndexAsync());
    }

    [Fact]
    public async Task ValidateVectorRequiresEveryMandatoryFilterFieldAsFilterType()
    {
        await CreateRealVectorAsync();
        var manager = new MongoDBRAGIndexManager(Collection, VectorDef(filterFieldPaths: ["tenant_id"]));

        MongoDBIndexMismatchException exception = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => manager.ValidateVectorSearchIndexAsync());
        Assert.Contains("tenant_id", exception.Message);
    }

    [Fact]
    public async Task ValidateSearchTreatsExtraFieldsAsCompatibleDifference()
    {
        await CreateRealSearchAsync(FieldMappings(("text", "string"), ("priority", "number")));
        MongoDBRAGIndexManager manager = CreateManager(vector: false, search: true);

        // Atlas Local accepts the extra number-mapped field; the real listing also adds default options to the
        // string mapping (indexOptions, store, norms), which the comparison ignores.
        MongoDBIndexComparison comparison = await manager.ValidateSearchIndexAsync();

        Assert.True(comparison.IsCompatible);
    }

    [Fact]
    public async Task ValidateSearchThrowsMismatchWhenTextFieldNotTextSearchable()
    {
        await CreateRealSearchAsync(FieldMappings(("text", "number")));
        MongoDBRAGIndexManager manager = CreateManager(vector: false, search: true);

        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => manager.ValidateSearchIndexAsync());
    }

    [Fact]
    public async Task ValidateSearchDoesNotThrowForUncheckableDynamicMapping()
    {
        await CreateRealSearchAsync(new BsonDocument("dynamic", true));
        MongoDBRAGIndexManager manager = CreateManager(vector: false, search: true);

        // A dynamic mapping indexes every field automatically; index-management.md requires this be treated as
        // a documented limitation rather than an invented automatic mapping change, so validation must not throw.
        MongoDBIndexComparison comparison = await manager.ValidateSearchIndexAsync();

        Assert.True(comparison.IsCompatible);
    }

    [Fact]
    public async Task ValidateHybridValidatesBothIndexes()
    {
        await CreateRealVectorAsync();
        await CreateRealSearchAsync();
        MongoDBRAGIndexManager manager = CreateManager(search: true);

        await manager.ValidateHybridAsync();
    }

    [Fact]
    public async Task ValidateHybridThrowsWhenOnlyTheVectorIndexIsMissing()
    {
        await CreateRealSearchAsync();
        MongoDBRAGIndexManager manager = CreateManager(search: true);

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => manager.ValidateHybridAsync());
    }

    [Fact]
    public async Task EnsureVectorCreatesOnlyWhenExplicitlyCalled()
    {
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGIndexManager manager = CreateManager(collection: injector.Collection);

        await manager.GetVectorSearchIndexAsync();
        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => manager.ValidateVectorSearchIndexAsync());
        await AssertNoMutationsAsync(injector);

        MongoDBIndexInfo info = await manager.EnsureVectorSearchIndexAsync();

        Assert.Equal(VectorName, info.Name);
        Assert.Equal(1, injector.CallCount(Create));
        Assert.Contains(await RAGSearchHelpers.ListIndexesAsync(Collection), index => index["name"] == VectorName);
    }

    [Fact]
    public async Task EnsureSearchCreatesOnlyWhenExplicitlyCalled()
    {
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGIndexManager manager = CreateManager(vector: false, search: true, collection: injector.Collection);

        await manager.GetSearchIndexAsync();
        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => manager.ValidateSearchIndexAsync());
        await AssertNoMutationsAsync(injector);

        MongoDBIndexInfo info = await manager.EnsureSearchIndexAsync();

        Assert.Equal(SearchName, info.Name);
        Assert.Equal(1, injector.CallCount(Create));
        Assert.Contains(await RAGSearchHelpers.ListIndexesAsync(Collection), index => index["name"] == SearchName);
    }

    [Fact]
    public async Task EnsureHybridCreatesBothIndexesAndRequiresBothDefinitions()
    {
        MongoDBRAGIndexManager vectorOnly = CreateManager();
        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => vectorOnly.EnsureHybridAsync());
        Assert.Empty(await RAGSearchHelpers.ListIndexesAsync(Collection));

        MongoDBRAGIndexManager manager = CreateManager(search: true);

        await manager.EnsureHybridAsync();

        IReadOnlyList<MongoDBIndexInfo> indexes = await manager.ListIndexesAsync();
        Assert.Equal(2, indexes.Count);
    }

    // R-081: the base class creates the collection, so these drop it to get the first run of a new database.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task EnsureCreatesTheCollectionWhenItDoesNotExist(bool vector, bool search)
    {
        await Db.Database.DropCollectionAsync(CollectionName);
        MongoDBRAGIndexManager manager = CreateManager(vector, search);

        await ((vector, search) switch
        {
            (true, true) => manager.EnsureHybridAsync(),
            (true, false) => manager.EnsureVectorSearchIndexAsync(),
            _ => manager.EnsureSearchIndexAsync(),
        });

        string[] expected = [.. vector ? [VectorName] : Array.Empty<string>(), .. search ? [SearchName] : Array.Empty<string>()];
        IReadOnlyList<MongoDBIndexInfo> indexes = await manager.ListIndexesAsync();
        Assert.Equal(expected.Order(), indexes.Select(index => index.Name).Order());
    }

    [Fact]
    public async Task CreateVectorSucceedsWhenTheIndexIsMissing()
    {
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGIndexManager manager = CreateManager(collection: injector.Collection);

        MongoDBIndexInfo info = await manager.CreateVectorSearchIndexAsync();

        // Real server vs double: the double reported Ready at once; Atlas Local returns Building (not queryable) straight
        // after the create and becomes Ready within about a second, so either is a correct answer here.
        Assert.Equal(VectorName, info.Name);
        Assert.True(
            info.Status is MongoDBIndexStatus.Building or MongoDBIndexStatus.Ready,
            $"Unexpected status {info.Status}.");
        Assert.Equal(1, injector.CallCount(Create));
        Assert.Contains(await RAGSearchHelpers.ListIndexesAsync(Collection), index => index["name"] == VectorName);
    }

    [Fact]
    public async Task CreateVectorFailsImmediatelyWhenTheIndexAlreadyExistsWithoutAttemptingTheDriverCall()
    {
        await CreateRealVectorAsync(waitQueryable: false);
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGIndexManager manager = CreateManager(collection: injector.Collection);

        // Create-only pre-checks existence before ever calling CreateOneAsync: an explicit create-only caller is
        // told something was already there rather than silently proceeding (unlike the idempotent Ensure path).
        await Assert.ThrowsAsync<MongoDBIndexAlreadyExistsException>(() => manager.CreateVectorSearchIndexAsync());

        Assert.Equal(0, injector.CallCount(Create));
    }

    [Fact]
    public async Task CreateHybridCreatesBothIndexesAndRequiresBothDefinitions()
    {
        MongoDBRAGIndexManager vectorOnly = CreateManager();
        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => vectorOnly.CreateHybridAsync());
        Assert.Empty(await RAGSearchHelpers.ListIndexesAsync(Collection));

        MongoDBRAGIndexManager manager = CreateManager(search: true);

        await manager.CreateHybridAsync();

        IReadOnlyList<MongoDBIndexInfo> indexes = await manager.ListIndexesAsync();
        Assert.Equal(2, indexes.Count);
    }

    [Fact]
    public async Task CreateHybridMakesZeroMutationsWhenTheVectorIndexAlreadyExists()
    {
        await CreateRealVectorAsync(waitQueryable: false);
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGIndexManager manager = CreateManager(search: true, collection: injector.Collection);

        // Both indexes must be checked for existence before either is created: since the Vector Search index
        // already exists, this must fail before ever attempting to create the Search index, leaving zero
        // mutations rather than potentially a partially-created Hybrid pair.
        await Assert.ThrowsAsync<MongoDBIndexAlreadyExistsException>(() => manager.CreateHybridAsync());

        await AssertNoMutationsAsync(injector, VectorName);
    }

    [Fact]
    public async Task CreateHybridMakesZeroMutationsWhenTheSearchIndexAlreadyExists()
    {
        await CreateRealSearchAsync(waitQueryable: false);
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGIndexManager manager = CreateManager(search: true, collection: injector.Collection);

        // Preflighting both indexes' existence before creating either must prevent a partially created Hybrid pair:
        // when only the Search index pre-exists, the Vector Search index must not have been created either. The real
        // listing proves it (only the pre-existing Search index is there), not just that the call failed.
        await Assert.ThrowsAsync<MongoDBIndexAlreadyExistsException>(() => manager.CreateHybridAsync());

        await AssertNoMutationsAsync(injector, SearchName);
    }

    [Fact]
    public async Task EnsureSearchUpdatesWhenExistingIndexDoesNotMatchDefinition()
    {
        await CreateRealSearchAsync(FieldMappings(("other_text", "string")));
        var injector = FaultInjector.Over(Collection);
        string? updatedName = null;
        BsonDocument? updatedDefinition = null;
        injector.OnCall(Update, 1, args =>
        {
            updatedName = (string)args[0]!;
            updatedDefinition = (BsonDocument)args[1]!;
            return Task.CompletedTask;
        });
        MongoDBRAGIndexManager manager = CreateManager(vector: false, search: true, collection: injector.Collection);

        MongoDBIndexInfo info = await manager.EnsureSearchIndexAsync();

        Assert.Equal(1, injector.CallCount(Update));
        Assert.Equal(SearchName, updatedName);
        Assert.Equal(SearchIndexEquivalence.BuildDefinition(SearchDef()), updatedDefinition);
        Assert.Equal(0, injector.CallCount(Create));
        // Real server vs double: the double returned Ready; the updated search index is Building (not queryable) again at
        // once. updateSearchIndex on a search index is accepted (the listing's latestVersion is not a reliable signal, so
        // the check below reads the definition).
        Assert.Equal(SearchName, info.Name);
        Assert.True(
            info.Status is MongoDBIndexStatus.Building or MongoDBIndexStatus.Ready,
            $"Unexpected status {info.Status}.");
        // The real server applied the update: the listed definition now maps the configured text field.
        BsonDocument listed = await RAGSearchHelpers.WaitForIndexAsync(Collection, SearchName, queryable: true, IndexDeadline);
        Assert.True(listed["latestDefinition"]["mappings"]["fields"].AsBsonDocument.Contains("text"));
    }

    // The server decides what a vector index update does (R-063): Atlas Local 8.3.2 rejects it, Atlas Local 9.0.9 and real
    // Atlas accept it.
    [Fact]
    public async Task EnsureVectorUpdatesWhenExistingIndexDoesNotMatchDefinition()
    {
        TestServerVersion version = await TestServerVersion.GetAsync();
        await CreateRealVectorAsync(VectorDef(dimensions: 99));
        var injector = FaultInjector.Over(Collection);
        string? updatedName = null;
        BsonDocument? updatedDefinition = null;
        injector.OnCall(Update, 1, args =>
        {
            updatedName = (string)args[0]!;
            updatedDefinition = (BsonDocument)args[1]!;
            return Task.CompletedTask;
        });
        MongoDBRAGIndexManager manager = CreateManager(collection: injector.Collection);

        if (!version.AcceptsVectorSearchIndexUpdate)
        {
            // Observed on Atlas Local 8.3.2: the stale index (dimensions 99) is reconciled by an update, never by a create,
            // and the server rejects the update (MongoCommandException 'Command updateSearchIndex failed: "mappings" is
            // required.', surfaced as MongoDBPersistenceException "MongoDB RAG index update failed for 'facade_vector'.").
            MongoDBPersistenceException exception =
                await Assert.ThrowsAsync<MongoDBPersistenceException>(() => manager.EnsureVectorSearchIndexAsync());

            Assert.IsAssignableFrom<MongoException>(exception.InnerException);
        }
        else
        {
            // Observed on Atlas Local 9.0.9: the update succeeds, and Ensure's re-inspection sees the new definition, so it
            // returns (not Ready yet: the updated index is BUILDING for a few seconds) instead of throwing a mismatch.
            MongoDBIndexInfo info = await manager.EnsureVectorSearchIndexAsync();

            Assert.Equal(VectorName, info.Name);
            Assert.NotEqual(MongoDBIndexStatus.Failed, info.Status);
            BsonDocument listed = await WaitForReadyVectorAsync(VectorName, dimensions: 3);
            Assert.True(listed["queryable"].ToBoolean());
            // Validate (which requires Ready) now accepts the index.
            await manager.ValidateVectorSearchIndexAsync();
        }

        Assert.Equal(1, injector.CallCount(Update));
        Assert.Equal(0, injector.CallCount(Create));
        Assert.Equal(VectorName, updatedName);
        Assert.Equal(VectorSearchIndexEquivalence.BuildDefinition(VectorDef()), updatedDefinition);
    }

    /// <summary>
    /// Holds the first <paramref name="callers"/> calls to <paramref name="method"/> before they are forwarded until all
    /// of them have arrived (bounded wait, so a test whose calls never all come fails on its call count instead of
    /// hanging), so they reach the real server at the same moment: the overlap is forced, not left to scheduling luck.
    /// </summary>
    private static void ForceCallsToOverlap(FaultInjector injector, string method, int callers)
    {
        int arrived = 0;
        var bothArrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<Task> hold = async () =>
        {
            if (Interlocked.Increment(ref arrived) >= callers)
            {
                bothArrived.TrySetResult(true);
            }

            await Task.WhenAny(bothArrived.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        };
        for (int nth = 1; nth <= callers; nth++)
        {
            injector.OnCall(method, nth, hold);
        }
    }

    [Fact]
    public async Task ConcurrentEnsureCallsAllSucceedAndLeaveExactlyOneIndex()
    {
        var injector = FaultInjector.Over(Collection);
        ForceCallsToOverlap(injector, Create, callers: 8);
        MongoDBRAGIndexManager manager = CreateManager(collection: injector.Collection);

        // Eight concurrent Ensure calls race on the real server, and their creates are held until all are in flight. The loser of
        // overlapping creates gets 'duplicate index names for the same collection', not code 68;
        // MongoDBSearchIndexes.IsAlreadyExists recognises it, so every caller still ends up with the one index (the
        // double's code-68 rejection hid that shape).
        MongoDBIndexInfo[] results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => manager.EnsureVectorSearchIndexAsync()));

        Assert.All(results, result => Assert.Equal(VectorName, result.Name));
        Assert.True(injector.CallCount(Create) >= 2, "Creates must have overlapped for this test to prove anything.");
        Assert.Single(await RAGSearchHelpers.ListIndexesAsync(Collection));
    }

    [Fact]
    public async Task ConcurrentDropCallsAllSucceedAsIdempotentNoOps()
    {
        await CreateRealVectorAsync(waitQueryable: false);
        var injector = FaultInjector.Over(Collection);
        ForceCallsToOverlap(injector, Drop, callers: 4);
        MongoDBRAGIndexManager manager = CreateManager(collection: injector.Collection);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => manager.DropVectorSearchIndexAsync()));

        Assert.True(injector.CallCount(Drop) >= 2, "Drops must have overlapped for this test to prove anything.");
        await RAGSearchHelpers.WaitForIndexAbsentAsync(Collection, VectorName, IndexDeadline);
    }

    // The server decides what a vector index update does (R-063): Atlas Local 8.3.2 rejects it, Atlas Local 9.0.9 and real
    // Atlas accept it.
    [Fact]
    public async Task UpdateVectorReplacesDefinitionOfAnExistingIndexOnly()
    {
        TestServerVersion version = await TestServerVersion.GetAsync();
        await CreateRealVectorAsync(VectorDef(dimensions: 99));
        var injector = FaultInjector.Over(Collection);
        string? updatedName = null;
        BsonDocument? updatedDefinition = null;
        injector.OnCall(Update, 1, args =>
        {
            updatedName = (string)args[0]!;
            updatedDefinition = (BsonDocument)args[1]!;
            return Task.CompletedTask;
        });
        MongoDBRAGIndexManager manager = CreateManager(collection: injector.Collection);

        // Negative: nothing that only reads ever updates, even over an index that does not match the definition.
        Assert.NotNull(await manager.GetVectorSearchIndexAsync());
        Assert.Single(await manager.ListIndexesAsync());
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => manager.ValidateVectorSearchIndexAsync());
        Assert.Equal(0, injector.CallCount(Update));

        // Positive: the explicit call updates once, with the manager's name and definition.
        if (!version.AcceptsVectorSearchIndexUpdate)
        {
            // Observed on Atlas Local 8.3.2: the server rejects it ('"mappings" is required.'), and the rejection surfaces
            // as the manager's persistence exception.
            MongoDBPersistenceException exception =
                await Assert.ThrowsAsync<MongoDBPersistenceException>(() => manager.UpdateVectorSearchIndexAsync());

            Assert.IsAssignableFrom<MongoException>(exception.InnerException);
            Assert.Contains("99", (await RAGSearchHelpers.ListIndexesAsync(Collection)).Single()["latestDefinition"].ToJson());
        }
        else
        {
            // Observed on Atlas Local 9.0.9: the update succeeds; the listing's definition is replaced, the index is BUILDING
            // for a few seconds (queryable), then READY, and Validate accepts it.
            await manager.UpdateVectorSearchIndexAsync();

            BsonDocument listed = await WaitForReadyVectorAsync(VectorName, dimensions: 3);
            Assert.True(listed["queryable"].ToBoolean());
            Assert.Single(await RAGSearchHelpers.ListIndexesAsync(Collection));
            await manager.ValidateVectorSearchIndexAsync();
            Assert.Equal(0, injector.CallCount(Create));
            Assert.Equal(0, injector.CallCount(Drop));
        }

        Assert.Equal(1, injector.CallCount(Update));
        Assert.Equal(VectorName, updatedName);
        Assert.Equal(VectorSearchIndexEquivalence.BuildDefinition(VectorDef()), updatedDefinition);
    }

    [Fact]
    public async Task UpdateSearchReplacesTheDefinitionOfAnExistingIndex()
    {
        await CreateRealSearchAsync(FieldMappings(("other_text", "string")));
        var injector = FaultInjector.Over(Collection);
        string? updatedName = null;
        BsonDocument? updatedDefinition = null;
        injector.OnCall(Update, 1, args =>
        {
            updatedName = (string)args[0]!;
            updatedDefinition = (BsonDocument)args[1]!;
            return Task.CompletedTask;
        });
        MongoDBRAGIndexManager manager = CreateManager(vector: false, search: true, collection: injector.Collection);

        // Negative: reading never updates, even over an index that does not match the definition.
        Assert.NotNull(await manager.GetSearchIndexAsync());
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => manager.ValidateSearchIndexAsync());
        Assert.Equal(0, injector.CallCount(Update));

        // Positive: the explicit call updates once with the manager's name and definition (updateSearchIndex is accepted
        // for a search index, unlike a vector index).
        await manager.UpdateSearchIndexAsync();

        Assert.Equal(1, injector.CallCount(Update));
        Assert.Equal(SearchName, updatedName);
        Assert.Equal(SearchIndexEquivalence.BuildDefinition(SearchDef()), updatedDefinition);
        Assert.Equal(0, injector.CallCount(Create));
        Assert.Equal(0, injector.CallCount(Drop));
        // The real server applied the update: the listed definition now maps the configured text field.
        BsonDocument listed = await RAGSearchHelpers.WaitForIndexAsync(Collection, SearchName, queryable: true, IndexDeadline);
        Assert.True(listed["latestDefinition"]["mappings"]["fields"].AsBsonDocument.Contains("text"));
    }

    [Fact]
    public async Task GetSearchIndexReturnsNullAndListIndexesIsEmptyWhenNothingExists()
    {
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGIndexManager manager = CreateManager(vector: false, search: true, collection: injector.Collection);

        Assert.Null(await manager.GetSearchIndexAsync());
        Assert.Empty(await manager.ListIndexesAsync());
        await AssertNoMutationsAsync(injector);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task EnsureHybridWithAMissingDefinitionReportsThatBothAreRequired(bool vector, bool search)
    {
        MongoDBRAGIndexManager manager = CreateManager(vector, search);

        var exception = await Assert.ThrowsAsync<MongoDBConfigurationException>(() => manager.EnsureHybridAsync());

        Assert.Contains("requires both", exception.Message);
        Assert.Empty(await RAGSearchHelpers.ListIndexesAsync(Collection));
    }

    [Fact]
    public async Task CreateSearchSucceedsWhenTheIndexIsMissing()
    {
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGIndexManager manager = CreateManager(vector: false, search: true, collection: injector.Collection);

        MongoDBIndexInfo info = await manager.CreateSearchIndexAsync();

        Assert.Equal(SearchName, info.Name);
        Assert.Equal(1, injector.CallCount(Create));
        Assert.Contains(await RAGSearchHelpers.ListIndexesAsync(Collection), index => index["name"] == SearchName);
    }

    [Fact]
    public async Task ValidateAcceptsAMatchingQueryableIndexOfEachKind()
    {
        await CreateRealVectorAsync();
        await CreateRealSearchAsync();
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGIndexManager manager = CreateManager(search: true, collection: injector.Collection);

        MongoDBIndexComparison vector = await manager.ValidateVectorSearchIndexAsync();
        MongoDBIndexComparison search = await manager.ValidateSearchIndexAsync();

        Assert.True(vector.IsCompatible);
        Assert.True(search.IsCompatible);
        await AssertNoMutationsAsync(injector, VectorName, SearchName);
    }

    [Fact]
    public async Task EnsureHybridWaitsWithTheDefaultTimeoutWhenNoneIsGiven()
    {
        MongoDBRAGIndexManager manager = CreateManager(search: true);

        await manager.EnsureHybridAsync(waitUntilReady: true);

        IReadOnlyList<MongoDBIndexInfo> indexes = await manager.ListIndexesAsync();
        Assert.Equal(2, indexes.Count);
        Assert.All(indexes, index => Assert.Equal(MongoDBIndexStatus.Ready, index.Status));
    }

    [Fact]
    public async Task UpdateSearchThrowsMissingWhenIndexDoesNotExist()
    {
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGIndexManager manager = CreateManager(vector: false, search: true, collection: injector.Collection);

        // Missing is detected by the manager's own pre-check, so the server's IndexNotFound (code 27) is never reached.
        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => manager.UpdateSearchIndexAsync());

        Assert.Equal(0, injector.CallCount(Update));
    }

    [Fact]
    public async Task DropVectorIsIdempotentNoOpWhenAlreadyAbsent()
    {
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGIndexManager manager = CreateManager(collection: injector.Collection);

        // The manager absorbs the server's answer for a missing index (the double answered code 27), so the call is an
        // idempotent no-op.
        await manager.DropVectorSearchIndexAsync();

        Assert.Equal(1, injector.CallCount(Drop));
    }
}
