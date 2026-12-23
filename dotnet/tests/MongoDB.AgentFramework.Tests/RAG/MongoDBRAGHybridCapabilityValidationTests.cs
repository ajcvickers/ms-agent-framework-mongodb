using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Exercises <see cref="MongoDBRAGProvider.ValidateHybridSearchCapabilityAsync"/>, the read-only
/// server-version/index capability seam for <see cref="MongoDBSearchMode.HybridRrf"/>'s <c>$rankFusion</c> stage
/// (rag.md's Hybrid capability matrix row; MongoDB 8.0+ is required for <c>$rankFusion</c>), against a real Atlas Local
/// server. Every definition the server can hold is a real Vector Search or Search index created with exactly that
/// mapping; a <see cref="FaultInjector"/> over the real collection supplies call counts (<c>buildInfo</c> through
/// <c>Database.RunCommandAsync</c>, index listings through <c>SearchIndexes.ListAsync</c>) and replaces only what the
/// server can't produce: another server version, a long BUILDING phase. Each replacement says why.
/// </summary>
/// <remarks>
/// Differences from the hand-written double these tests used before: a real index lists as PENDING at once and is queryable
/// within about 0.1 to 1 s, so tests that expect ready indexes wait for them; the fake clock only ever moves between
/// sequential calls; the server reports its real version (8.x), so only the version-gate tests replace it.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag-hybrid")]
[FreshDatabase("Its tests create and validate the vector and search indexes of hybrid mode, and update the search index.")]
public sealed class MongoDBRAGHybridCapabilityValidationTests : RAGRealServerTestBase
{
    private const string VectorName = "agent_framework_rag_vector";
    private const string SearchName = "agent_framework_rag_search";
    private const string List = "SearchIndexes.ListAsync";
    private const string BuildInfo = "Database.RunCommandAsync";

    private static readonly TimeSpan IndexDeadline = TimeSpan.FromSeconds(30);

    private static readonly string[] NoFilterFields = [];

    // ---- Version gate ----

    [Fact]
    public async Task ValidateRejectsAServerOlderThanEight()
    {
        await CreateIndexesAsync();
        var injector = FaultInjector.Over(Collection);
        // Atlas Local cannot report another server version: the real buildInfo runs, and its reply is replaced.
        injector.ReplaceResult<BsonDocument>(BuildInfo, 1, _ => new BsonDocument("version", "7.0.9"));
        MongoDBRAGProvider provider = CreateHybridProvider(injector.Collection);

        MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.ValidateHybridSearchCapabilityAsync());
        Assert.Contains("8.0", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, injector.CallCount(BuildInfo));
    }

    [Fact]
    public async Task ValidateAcceptsAServerAtExactlyEight()
    {
        await CreateIndexesAsync();
        var injector = FaultInjector.Over(Collection);
        // Atlas Local cannot report another server version: the real buildInfo runs, and its reply is replaced.
        injector.ReplaceResult<BsonDocument>(BuildInfo, 1, _ => new BsonDocument("version", "8.0.0"));
        MongoDBRAGProvider provider = CreateHybridProvider(injector.Collection);

        await provider.ValidateHybridSearchCapabilityAsync();

        Assert.Equal(1, injector.CallCount(BuildInfo));
        Assert.Equal(2, injector.CallCount(List));
    }

    [Fact]
    public async Task ValidateRejectsAnUnparsableServerVersionWithAnActionableError()
    {
        await CreateIndexesAsync();
        var injector = FaultInjector.Over(Collection);
        // Atlas Local cannot report another server version: the real buildInfo runs, and its reply is replaced.
        injector.ReplaceResult<BsonDocument>(BuildInfo, 1, _ => new BsonDocument("version", "not-a-version"));
        MongoDBRAGProvider provider = CreateHybridProvider(injector.Collection);

        MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.ValidateHybridSearchCapabilityAsync());
        Assert.Contains("8.0", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, injector.CallCount(BuildInfo));
    }

    [Fact]
    public async Task ValidateWrapsABuildInfoFailureAsACapabilityError()
    {
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(
            BuildInfo,
            1,
            new MongoConnectionException(
                new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
                "offline"));
        MongoDBRAGProvider provider = CreateHybridProvider(injector.Collection);

        await Assert.ThrowsAsync<MongoDBCapabilityException>(() => provider.ValidateHybridSearchCapabilityAsync());

        Assert.Equal(1, injector.CallCount(BuildInfo));
        Assert.Equal(0, injector.CallCount(List));
    }

    [Fact]
    public async Task ASearchThatLosesItsConnectionWhileListingIndexesIsARetrievalFailure()
    {
        // The search runs the same check, but an outage says nothing about what the deployment can do.
        var offline = new MongoConnectionException(
            new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            "offline");
        FaultInjector injector = FaultInjector.Over(Collection).FailBefore(List, 1, offline);
        MongoDBRAGProvider provider = CreateHybridProvider(injector.Collection);

        MongoDBRetrievalException failure = await Assert.ThrowsAsync<MongoDBRetrievalException>(() => provider.SearchAsync("query"));

        Assert.Same(offline, failure.InnerException?.InnerException);
        Assert.Equal(1, injector.CallCount(BuildInfo));
    }

    [Fact(Timeout = 30_000)]
    public async Task ValidatePropagatesCancellationFromBuildInfoRatherThanWrappingIt()
    {
        var injector = FaultInjector.Over(Collection);
        injector.Hang(BuildInfo, 1);
        MongoDBRAGProvider provider = CreateHybridProvider(injector.Collection);
        using var cancellation = new CancellationTokenSource();

        // The real buildInfo call is in flight (hung) when the caller cancels.
        Task validate = provider.ValidateHybridSearchCapabilityAsync(cancellationToken: cancellation.Token);
        await injector.WaitUntilReachedAsync(BuildInfo, 1, validate);
        cancellation.Cancel();

        Exception exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => validate);
        ExceptionChain.AssertNoTimeout(exception);
        Assert.Equal(0, injector.CallCount(List));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(2, false)]
    public async Task ValidateMapsAFailedIndexListingToAPrivilegeErrorOrACapabilityError(int failingListing, bool unauthorized)
    {
        // Listing 1 inspects the Vector Search index, listing 2 the Search index; each maps its own failure. An
        // authorization failure is a privilege error, anything else a capability error. A failing listing is a state the
        // server can't be made to produce for a test identity, so the call fails before it runs.
        await CreateIndexesAsync();
        var injector = FaultInjector.Over(Collection);
        MongoCommandException failure = unauthorized
            ? ServerErrors.CommandFailed(13, "Unauthorized", "not authorized on admin to execute command listSearchIndexes")
            : ServerErrors.CommandFailed(999, "InternalError", "server exploded");
        injector.FailBefore(List, failingListing, failure);
        MongoDBRAGProvider provider = CreateHybridProvider(injector.Collection);

        Exception exception = unauthorized
            ? await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => provider.ValidateHybridSearchCapabilityAsync())
            : await Assert.ThrowsAsync<MongoDBCapabilityException>(() => provider.ValidateHybridSearchCapabilityAsync());

        Assert.Same(failure, exception.InnerException);
        Assert.Contains(failingListing == 1 ? VectorName : SearchName, exception.Message, StringComparison.Ordinal);
        Assert.Equal(failingListing, injector.CallCount(List));
    }

    [Fact]
    public async Task ValidateAcceptsBothValidIndexesOnAServerAtLeastEight()
    {
        await CreateIndexesAsync();
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGProvider provider = CreateHybridProvider(injector.Collection);

        // No replacement: the real server (8.x) reports its real version and holds both real indexes.
        await provider.ValidateHybridSearchCapabilityAsync();

        Assert.Equal(1, injector.CallCount(BuildInfo));
        Assert.Equal(2, injector.CallCount(List));
    }

    [Fact]
    public async Task ValidateOnlyAppliesToHybridMode()
    {
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGProvider provider = CreateProvider(
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn },
            collection: injector.Collection);

        await Assert.ThrowsAsync<MongoDBCapabilityException>(() => provider.ValidateHybridSearchCapabilityAsync());

        Assert.Equal(0, injector.CallCount(BuildInfo));
        Assert.Equal(0, injector.CallCount(List));
    }

    // ---- Index presence and shape ----

    [Fact]
    public async Task ValidateRejectsAMissingVectorSearchIndex()
    {
        await CreateIndexesAsync(createVector: false);
        MongoDBRAGProvider provider = CreateHybridProvider();

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => provider.ValidateHybridSearchCapabilityAsync());
    }

    [Fact]
    public async Task ValidateRejectsAMissingSearchIndex()
    {
        await CreateIndexesAsync(createSearch: false);
        MongoDBRAGProvider provider = CreateHybridProvider();

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => provider.ValidateHybridSearchCapabilityAsync());
    }

    [Fact]
    public async Task ValidateRejectsAVectorIndexWithTheWrongType()
    {
        // A real search index under the vector index's name (Atlas Local lets a name be held by either type).
        await CreateIndexesAsync(createVector: false);
        await Collection.SearchIndexes.CreateOneAsync(new CreateSearchIndexModel(
            VectorName, SearchIndexType.Search, new BsonDocument("mappings", new BsonDocument("dynamic", true))));
        await RAGSearchHelpers.WaitForIndexAsync(Collection, VectorName, queryable: true, IndexDeadline);
        MongoDBRAGProvider provider = CreateHybridProvider();

        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => provider.ValidateHybridSearchCapabilityAsync());
    }

    [Fact]
    public async Task ValidateRejectsAVectorIndexWithAMismatchedDimension()
    {
        await CreateIndexesAsync(vectorDimensions: 99);
        MongoDBRAGProvider provider = CreateHybridProvider();

        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => provider.ValidateHybridSearchCapabilityAsync());
    }

    [Fact]
    public async Task ValidateRejectsAVectorIndexMissingTheConfiguredField()
    {
        await CreateIndexesAsync(vectorFieldPath: "other_field");
        MongoDBRAGProvider provider = CreateHybridProvider();

        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => provider.ValidateHybridSearchCapabilityAsync());
    }

    // ---- Readiness ----

    [Fact]
    public async Task ValidateRejectsANotReadyVectorIndexWhenReadyIsRequired()
    {
        await CreateIndexesAsync();
        var injector = FaultInjector.Over(Collection);
        // Simulates a BUILDING vector index: a long BUILDING phase cannot be produced on demand (a real index is
        // queryable within about a second).
        injector.ReplaceResult(List, 1, RAGIndexDocuments.Listing(Building(RAGIndexDocuments.ValidVectorIndex())));
        MongoDBRAGProvider provider = CreateHybridProvider(injector.Collection);

        await Assert.ThrowsAsync<MongoDBIndexNotReadyException>(() => provider.ValidateHybridSearchCapabilityAsync());

        Assert.Equal(1, injector.CallCount(List));
    }

    [Fact]
    public async Task ValidateRejectsANotReadySearchIndexWhenReadyIsRequired()
    {
        await CreateIndexesAsync();
        var injector = FaultInjector.Over(Collection);
        // Simulates a BUILDING search index (call 2: the vector listing, call 1, is the real ready index): a long
        // BUILDING phase cannot be produced on demand.
        injector.ReplaceResult(List, 2, RAGIndexDocuments.Listing(Building(RAGIndexDocuments.ValidSearchIndex())));
        MongoDBRAGProvider provider = CreateHybridProvider(injector.Collection);

        await Assert.ThrowsAsync<MongoDBIndexNotReadyException>(() => provider.ValidateHybridSearchCapabilityAsync());

        Assert.Equal(2, injector.CallCount(List));
    }

    [Fact]
    public async Task ValidateAllowsNotReadyIndexesWhenReadyIsNotRequired()
    {
        await CreateIndexesAsync();
        var injector = FaultInjector.Over(Collection);
        // Simulates BUILDING vector and search indexes: a long BUILDING phase cannot be produced on demand.
        injector.ReplaceResult(List, 1, RAGIndexDocuments.Listing(Building(RAGIndexDocuments.ValidVectorIndex())));
        injector.ReplaceResult(List, 2, RAGIndexDocuments.Listing(Building(RAGIndexDocuments.ValidSearchIndex())));
        MongoDBRAGProvider provider = CreateHybridProvider(injector.Collection);

        await provider.ValidateHybridSearchCapabilityAsync(requireReady: false);

        Assert.Equal(2, injector.CallCount(List));
    }

    [Fact]
    public async Task ValidateDoesNotServeAStaleNotReadyCacheWhenReadinessIsLaterRequired()
    {
        await CreateIndexesAsync();
        var injector = FaultInjector.Over(Collection);
        // Call 1 simulates a BUILDING vector index (a long BUILDING phase cannot be produced on demand); every later
        // listing is the real, queryable index.
        injector.ReplaceResult(List, 1, RAGIndexDocuments.Listing(Building(RAGIndexDocuments.ValidVectorIndex())));
        MongoDBRAGProvider provider = CreateHybridProvider(injector.Collection, clock: new FakeTimeProvider());

        await provider.ValidateHybridSearchCapabilityAsync(requireReady: false);
        Assert.Equal(1, injector.CallCount(BuildInfo));
        Assert.Equal(2, injector.CallCount(List));

        // The cached "not required to be ready" result must not satisfy a call that requires readiness.
        await provider.ValidateHybridSearchCapabilityAsync(requireReady: true);

        Assert.Equal(2, injector.CallCount(BuildInfo));
        Assert.Equal(4, injector.CallCount(List));
    }

    // ---- Cache ----

    [Fact]
    public async Task ValidateReusesACachedResultWithinTheBoundedInterval()
    {
        await CreateIndexesAsync();
        var injector = FaultInjector.Over(Collection);
        var clock = new FakeTimeProvider();
        MongoDBRAGProvider provider = CreateHybridProvider(injector.Collection, clock: clock);

        await provider.ValidateHybridSearchCapabilityAsync();
        Assert.Equal(1, injector.CallCount(BuildInfo));
        Assert.Equal(2, injector.CallCount(List));

        // The clock moves only here, between two sequential calls, never over an in-flight one.
        clock.Advance(TimeSpan.FromSeconds(1));
        await provider.ValidateHybridSearchCapabilityAsync();

        Assert.Equal(1, injector.CallCount(BuildInfo));
        Assert.Equal(2, injector.CallCount(List));
    }

    [Fact]
    public async Task ValidateRefreshBypassesTheCache()
    {
        await CreateIndexesAsync();
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGProvider provider = CreateHybridProvider(injector.Collection, clock: new FakeTimeProvider());

        await provider.ValidateHybridSearchCapabilityAsync();
        Assert.Equal(1, injector.CallCount(BuildInfo));
        await provider.ValidateHybridSearchCapabilityAsync(refresh: true);

        Assert.Equal(2, injector.CallCount(BuildInfo));
        Assert.Equal(4, injector.CallCount(List));
    }

    [Fact]
    public async Task ValidateExpiresTheCacheAfterTheBoundedInterval()
    {
        await CreateIndexesAsync();
        var injector = FaultInjector.Over(Collection);
        var clock = new FakeTimeProvider();
        MongoDBRAGProvider provider = CreateHybridProvider(injector.Collection, clock: clock);

        await provider.ValidateHybridSearchCapabilityAsync();
        // Still cached at 29 s (the clock only moves between sequential calls, never over an in-flight real call).
        clock.Advance(TimeSpan.FromSeconds(29));
        await provider.ValidateHybridSearchCapabilityAsync();
        Assert.Equal(1, injector.CallCount(BuildInfo));
        Assert.Equal(2, injector.CallCount(List));

        // Expired at 31 s: the bound is 30 s, so a longer cache constant fails here.
        clock.Advance(TimeSpan.FromSeconds(2));
        await provider.ValidateHybridSearchCapabilityAsync();

        Assert.Equal(2, injector.CallCount(BuildInfo));
        Assert.Equal(4, injector.CallCount(List));
    }

    [Fact]
    public async Task ValidateClearsAPriorCachedSuccessWhenRefreshFindsAnUnverifiableDynamicMapping()
    {
        await CreateIndexesAsync(
            vectorFilterFields: ["tenant_id"], searchFields: [("tenant_id", new BsonDocument("type", "token"))]);
        var injector = FaultInjector.Over(Collection);
        var clock = new FakeTimeProvider();
        MongoDBRAGProvider provider = CreateHybridProvider(
            injector.Collection, MongoDBRAGFilter.Equal("tenant_id", "acme"), clock);

        // First call: the mapping is statically verified, so the result is cached.
        await provider.ValidateHybridSearchCapabilityAsync();
        Assert.Equal(1, injector.CallCount(BuildInfo));
        await provider.ValidateHybridSearchCapabilityAsync();
        Assert.Equal(1, injector.CallCount(BuildInfo));

        // The Search index's mapping later becomes dynamic (unverifiable), for real: the search index is updated and
        // the listing is polled until it reports the new definition and the index is READY again.
        await Collection.SearchIndexes.UpdateAsync(SearchName, new BsonDocument("mappings", new BsonDocument("dynamic", true)));
        await WaitForDynamicSearchIndexAsync();
        await provider.ValidateHybridSearchCapabilityAsync(refresh: true);
        Assert.Equal(2, injector.CallCount(BuildInfo));

        // The stale cached success from before the mapping became dynamic must have been explicitly cleared: the
        // very next plain (non-refresh) call must re-validate rather than short-circuiting on it.
        await provider.ValidateHybridSearchCapabilityAsync();
        Assert.Equal(3, injector.CallCount(BuildInfo));
    }

    [Fact]
    public async Task ValidateDoesNotCacheSuccessWhenTheSearchMappingIsDynamicAndFilterFieldsAreUnverified()
    {
        await CreateIndexesAsync(vectorFilterFields: ["tenant_id"], searchMappings: new BsonDocument("dynamic", true));
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGProvider provider = CreateHybridProvider(
            injector.Collection, MongoDBRAGFilter.Equal("tenant_id", "acme"), new FakeTimeProvider());

        await provider.ValidateHybridSearchCapabilityAsync();
        Assert.Equal(1, injector.CallCount(BuildInfo));

        await provider.ValidateHybridSearchCapabilityAsync();

        Assert.Equal(2, injector.CallCount(BuildInfo));
    }

    [Fact]
    public async Task ValidateStillCachesWhenTheSearchMappingIsDynamicAndThereIsNoMandatoryFilter()
    {
        await CreateIndexesAsync(searchMappings: new BsonDocument("dynamic", true));
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGProvider provider = CreateHybridProvider(injector.Collection, clock: new FakeTimeProvider());

        await provider.ValidateHybridSearchCapabilityAsync();
        Assert.Equal(1, injector.CallCount(BuildInfo));

        await provider.ValidateHybridSearchCapabilityAsync();

        Assert.Equal(1, injector.CallCount(BuildInfo));
    }

    // ---- Mandatory filter ----

    [Fact]
    public async Task ValidateRejectsAMandatoryFilterFieldNotIndexedAsAVectorSearchFilterField()
    {
        await CreateIndexesAsync(searchFields: [("tenant_id", new BsonDocument("type", "token"))]);
        MongoDBRAGProvider provider = CreateHybridProvider(mandatoryFilter: MongoDBRAGFilter.Equal("tenant_id", "acme"));

        MongoDBIndexMismatchException exception = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateHybridSearchCapabilityAsync());
        Assert.Contains("tenant_id", exception.Message, StringComparison.Ordinal);
        Assert.Contains("filter", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateRejectsAMandatoryFilterFieldIndexedAsTheWrongVectorSearchFieldType()
    {
        // The Vector Search index lists tenant_id with the wrong field type ("token" instead of "filter"). The real
        // server rejects such a definition at create (createSearchIndexes: field type "must be one of [autoEmbed,
        // embeddedDocuments, filter, text, vector]"), so the listing is replaced.
        await CreateIndexesAsync(searchFields: [("tenant_id", new BsonDocument("type", "token"))]);
        BsonDocument vectorIndex = RAGIndexDocuments.ValidVectorIndex();
        vectorIndex["latestDefinition"].AsBsonDocument["fields"].AsBsonArray.Add(
            new BsonDocument { { "type", "token" }, { "path", "tenant_id" } });
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult(List, 1, RAGIndexDocuments.Listing(vectorIndex));
        MongoDBRAGProvider provider = CreateHybridProvider(
            injector.Collection, MongoDBRAGFilter.Equal("tenant_id", "acme"));

        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => provider.ValidateHybridSearchCapabilityAsync());

        Assert.Equal(1, injector.CallCount(List));
    }

    /// <summary>
    /// Each case is a mandatory filter, the vector filter fields, and the real search mapping, ending in a rejection
    /// naming the offending field. The cases differ only by mapping and filter.
    /// </summary>
    [Theory]
    [InlineData("NotMappedInANonDynamicSearchIndex")]
    [InlineData("RangeFieldMappedToAnIncompatibleSearchType")]
    [InlineData("StringEqualityValueMappedAsSearchStringRatherThanToken")]
    [InlineData("NumericEqualityValueMappedOnlyAsSearchToken")]
    [InlineData("HeterogeneousMembershipFilterAgainstASingleTypeSearchMapping")]
    [InlineData("MismatchedValueCategoriesAcrossNestedAndOrOperands")]
    [InlineData("EveryFieldReferencedAcrossNestedAndOrOperandsIsChecked")]
    public async Task ValidateRejectsAMandatoryFilterTheSearchMappingCannotServe(string scenario)
    {
        FilterCase filterCase = Rejected(scenario);
        await CreateIndexesAsync(vectorFilterFields: filterCase.VectorFilterFields, searchFields: filterCase.SearchFields);
        MongoDBRAGProvider provider = CreateHybridProvider(mandatoryFilter: filterCase.Filter);

        MongoDBIndexMismatchException exception = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateHybridSearchCapabilityAsync());
        Assert.Contains(filterCase.OffendingField, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("IndexedAsAVectorSearchFilterField")]
    [InlineData("RangeFieldMappedToANumberSearchType")]
    [InlineData("StringEqualityValueMappedAsSearchToken")]
    [InlineData("HeterogeneousMembershipFilterAgainstAMultiTypeSearchMappingArray")]
    public async Task ValidateAcceptsAMandatoryFilterTheIndexesCanServe(string scenario)
    {
        FilterCase filterCase = Accepted(scenario);
        await CreateIndexesAsync(vectorFilterFields: filterCase.VectorFilterFields, searchFields: filterCase.SearchFields);
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGProvider provider = CreateHybridProvider(injector.Collection, filterCase.Filter);

        await provider.ValidateHybridSearchCapabilityAsync();

        // Both real indexes were inspected and passed.
        Assert.Equal(2, injector.CallCount(List));
    }

    private sealed record FilterCase(
        MongoDBRAGFilter Filter,
        string[] VectorFilterFields,
        (string Path, BsonValue Mapping)[] SearchFields,
        string OffendingField = "");

    private static (string, BsonValue) Field(string path, string type) => (path, new BsonDocument("type", type));

    private static FilterCase Rejected(string scenario) => scenario switch
    {
        "NotMappedInANonDynamicSearchIndex" =>
            new(MongoDBRAGFilter.Equal("tenant_id", "acme"), ["tenant_id"], [], "tenant_id"),
        "RangeFieldMappedToAnIncompatibleSearchType" =>
            new(MongoDBRAGFilter.Range("published_at", minimum: 0, maximum: null), ["published_at"], [Field("published_at", "token")], "published_at"),
        // Atlas Search "string" fields are full-text analyzed, not exact-match compatible; only "token" supports
        // equality/membership filtering.
        "StringEqualityValueMappedAsSearchStringRatherThanToken" =>
            new(MongoDBRAGFilter.Equal("tenant_id", "acme"), ["tenant_id"], [Field("tenant_id", "string")], "tenant_id"),
        "NumericEqualityValueMappedOnlyAsSearchToken" =>
            new(MongoDBRAGFilter.Equal("priority", 1), ["priority"], [Field("priority", "token")], "priority"),
        // The "in" list mixes a string and a numeric value; a field mapped only to "token" satisfies the string
        // category but not the numeric one, so this must be rejected rather than accepted because at least one value
        // category matched.
        "HeterogeneousMembershipFilterAgainstASingleTypeSearchMapping" =>
            new(MongoDBRAGFilter.In("mixed_id", ["acme", 42]), ["mixed_id"], [Field("mixed_id", "token")], "mixed_id"),
        // "priority" is mapped only as "token", which is not compatible with its numeric equality value even though
        // the field itself is mapped: only reachable through the nested Or operand, exercising nested recursion and
        // value-category checking together.
        "MismatchedValueCategoriesAcrossNestedAndOrOperands" =>
            new(
                MongoDBRAGFilter.And(
                    MongoDBRAGFilter.Equal("tenant_id", "acme"),
                    MongoDBRAGFilter.Or(
                        MongoDBRAGFilter.Equal("priority", 1),
                        MongoDBRAGFilter.Range("published_at", minimum: 0, maximum: null))),
                ["tenant_id", "priority", "published_at"],
                [Field("tenant_id", "token"), Field("priority", "token"), Field("published_at", "number")],
                "priority"),
        // "published_at" is not indexed as a Vector Search filter field, so this must still be rejected even though it
        // is only reachable through the nested Or operand.
        "EveryFieldReferencedAcrossNestedAndOrOperandsIsChecked" =>
            new(
                MongoDBRAGFilter.And(
                    MongoDBRAGFilter.Equal("tenant_id", "acme"),
                    MongoDBRAGFilter.Or(
                        MongoDBRAGFilter.In("category", ["docs", "faq"]),
                        MongoDBRAGFilter.Range("published_at", minimum: 0, maximum: null))),
                ["tenant_id", "category"],
                [Field("tenant_id", "token"), Field("category", "token"), Field("published_at", "number")],
                "published_at"),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null),
    };

    private static FilterCase Accepted(string scenario) => scenario switch
    {
        "IndexedAsAVectorSearchFilterField" =>
            new(MongoDBRAGFilter.Equal("tenant_id", "acme"), ["tenant_id"], [Field("tenant_id", "token")]),
        "RangeFieldMappedToANumberSearchType" =>
            new(MongoDBRAGFilter.Range("published_at", minimum: 0, maximum: null), ["published_at"], [Field("published_at", "number")]),
        "StringEqualityValueMappedAsSearchToken" =>
            new(MongoDBRAGFilter.Equal("tenant_id", "acme"), ["tenant_id"], [Field("tenant_id", "token")]),
        // A single field path may have multiple Atlas Search mapping definitions (one per type); the union of
        // definitions must cover every referenced value category, even though no single definition covers both.
        "HeterogeneousMembershipFilterAgainstAMultiTypeSearchMappingArray" =>
            new(
                MongoDBRAGFilter.In("mixed_id", ["acme", 42]),
                ["mixed_id"],
                [("mixed_id", new BsonArray { new BsonDocument("type", "token"), new BsonDocument("type", "number") })]),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null),
    };

    // ---- Helpers ----

    private MongoDBRAGProvider CreateHybridProvider(
        IMongoCollection<BsonDocument>? collection = null,
        MongoDBRAGFilter? mandatoryFilter = null,
        TimeProvider? clock = null) =>
        CreateProvider(
            new MongoDBRAGProviderOptions
            {
                SearchMode = MongoDBSearchMode.HybridRrf,
                VectorIndexName = VectorName,
                VectorFieldName = "embedding",
                SearchIndexName = SearchName,
                SearchTextFieldNames = ["text"],
                MandatoryFilter = mandatoryFilter,
            },
            collection: collection,
            clock: clock);

    /// <summary>
    /// Creates the real Vector Search index (the vector field plus <paramref name="vectorFilterFields"/> as filter
    /// fields) and the real Search index (<c>text</c> as <c>string</c> plus <paramref name="searchFields"/>, or exactly
    /// <paramref name="searchMappings"/> when given), then waits for both to be listed and queryable (a validation that
    /// requires readiness would otherwise see PENDING). These tests never search.
    /// </summary>
    private async Task CreateIndexesAsync(
        string[]? vectorFilterFields = null,
        (string Path, BsonValue Mapping)[]? searchFields = null,
        BsonDocument? searchMappings = null,
        bool createVector = true,
        bool createSearch = true,
        int vectorDimensions = Dimensions,
        string vectorFieldPath = "embedding")
    {
        var created = new List<string>();
        if (createVector)
        {
            var fields = new BsonArray
            {
                new BsonDocument
                {
                    { "type", "vector" },
                    { "path", vectorFieldPath },
                    { "numDimensions", vectorDimensions },
                    { "similarity", "cosine" },
                },
            };
            fields.AddRange((vectorFilterFields ?? NoFilterFields).Select(
                path => new BsonDocument { { "type", "filter" }, { "path", path } }));
            await Collection.SearchIndexes.CreateOneAsync(new CreateSearchIndexModel(
                VectorName, SearchIndexType.VectorSearch, new BsonDocument("fields", fields)));
            created.Add(VectorName);
        }

        if (createSearch)
        {
            if (searchMappings is null)
            {
                var fieldDocument = new BsonDocument("text", new BsonDocument("type", "string"));
                foreach ((string path, BsonValue mapping) in searchFields ?? [])
                {
                    fieldDocument[path] = mapping;
                }

                searchMappings = new BsonDocument { { "dynamic", false }, { "fields", fieldDocument } };
            }

            await Collection.SearchIndexes.CreateOneAsync(new CreateSearchIndexModel(
                SearchName, SearchIndexType.Search, new BsonDocument("mappings", searchMappings)));
            created.Add(SearchName);
        }

        foreach (string name in created)
        {
            await RAGSearchHelpers.WaitForIndexAsync(Collection, name, queryable: true, IndexDeadline);
        }
    }

    /// <summary>Polls the real listing until the search index reports a dynamic mapping and is queryable.</summary>
    private async Task WaitForDynamicSearchIndexAsync()
    {
        DateTime stop = DateTime.UtcNow + IndexDeadline;
        while (true)
        {
            BsonDocument index = await RAGSearchHelpers.WaitForIndexAsync(Collection, SearchName, queryable: true, IndexDeadline);
            // Observed on Atlas Local 9.0.9 (mongot 1.80.0): an updated index is BUILDING with queryable: true for about 3 s,
            // and the provider requires READY, so the wait is for READY too (8.3.2 went straight to READY).
            if (index.TryGetValue("latestDefinition", out BsonValue definition) &&
                definition["mappings"]["dynamic"] == BsonBoolean.True &&
                index.GetValue("status", BsonNull.Value) == "READY")
            {
                return;
            }

            if (DateTime.UtcNow >= stop)
            {
                throw new TimeoutException("The search index did not report the updated dynamic mapping in time.");
            }

            await Task.Delay(250);
        }
    }

    private static BsonDocument Building(BsonDocument index)
    {
        index["status"] = "BUILDING";
        index["queryable"] = false;
        return index;
    }
}
