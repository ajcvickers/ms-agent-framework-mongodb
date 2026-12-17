using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Exercises <see cref="MongoDBRAGProvider.ValidateSearchIndexAsync"/>, the read-only Search-index
/// capability/validation seam for <see cref="MongoDBSearchMode.FullText"/> (rag.md 291-314), against a real Atlas Local
/// server. Every definition the server can hold is a real search index created with exactly that mapping; a
/// <see cref="FaultInjector"/> over the real collection supplies call counts, and replaces only an index listing the
/// server can't produce (a malformed definition it rejects at create, a long BUILDING phase). Each replacement says why.
/// </summary>
/// <remarks>
/// Differences from the hand-written double these tests used before: a real index lists as PENDING at once and is
/// queryable within about 0.1 to 1 s, so tests that expect a ready index wait for it; the fake clock only ever moves
/// between sequential calls.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag-search")]
[FreshDatabase("Its tests create search indexes and validate them, or validate a missing one.")]
public sealed class MongoDBRAGSearchIndexValidationTests : RAGRealServerTestBase
{
    private const string IndexName = "agent_framework_rag_search";
    private const string List = "SearchIndexes.ListAsync";

    private static readonly TimeSpan IndexDeadline = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task ValidateRejectsMissingIndex()
    {
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGProvider provider = CreateSearchProvider(injector.Collection);

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => provider.ValidateSearchIndexAsync());

        Assert.Equal(1, injector.CallCount(List));
    }

    [Fact]
    public async Task ValidateRejectsNonSearchIndexType()
    {
        // A real vector index under the search index's name (Atlas Local lets a name be held by either type).
        await Collection.SearchIndexes.CreateOneAsync(new CreateSearchIndexModel(
            IndexName,
            SearchIndexType.VectorSearch,
            VectorSearchIndexEquivalence.BuildDefinition(new MongoDBVectorSearchIndexDefinition(IndexName, "embedding", Dimensions))));
        await RAGSearchHelpers.WaitForIndexAsync(Collection, IndexName, queryable: true, IndexDeadline);
        MongoDBRAGProvider provider = CreateSearchProvider();

        MongoDBIndexMismatchException exception = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateSearchIndexAsync());
        Assert.Contains(IndexName, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateRejectsIndexMissingAConfiguredTextField()
    {
        await CreateRealSearchAsync(FieldMappings(("other", new BsonDocument("type", "string"))));
        MongoDBRAGProvider provider = CreateSearchProvider();

        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => provider.ValidateSearchIndexAsync());
    }

    [Fact]
    public async Task ValidateRejectsAConfiguredFieldMappedToANonTextType()
    {
        await CreateRealSearchAsync(FieldMappings(("text", new BsonDocument("type", "number"))));
        MongoDBRAGProvider provider = CreateSearchProvider();

        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => provider.ValidateSearchIndexAsync());
    }

    [Fact]
    public async Task ValidateAcceptsANestedConfiguredTextFieldPath()
    {
        await CreateRealSearchAsync(FieldMappings((
            "chunk",
            new BsonDocument
            {
                { "type", "document" },
                { "fields", new BsonDocument("text", new BsonDocument("type", "string")) },
            })));
        MongoDBRAGProvider provider = CreateSearchProvider(textField: "chunk.text");

        await provider.ValidateSearchIndexAsync();
    }

    [Fact]
    public async Task ValidateSkipsFieldEnumerationForADynamicMapping()
    {
        await CreateRealSearchAsync(new BsonDocument("dynamic", true));
        MongoDBRAGProvider provider = CreateSearchProvider();

        // A dynamic mapping indexes every field automatically, so listSearchIndexes provides no per-field
        // enumeration to check against; this is a documented limitation, not a failure to validate.
        await provider.ValidateSearchIndexAsync();
    }

    [Fact]
    public async Task ValidateSkipsFieldEnumerationForADynamicMappingExpressedAsAnObject()
    {
        // The named type set must be defined: Atlas Local 9.0.9 (mongot 1.80.0) marks an index FAILED ("Invalid typeSets
        // defined in index definition") when `dynamic.typeSet` names one that is not in `typeSets`; 8.3.2 did not check.
        // Defined, the index is valid on both.
        await CreateRealSearchAsync(
            new BsonDocument("dynamic", new BsonDocument("typeSet", "custom")),
            typeSets: new BsonArray
            {
                new BsonDocument
                {
                    { "name", "custom" },
                    { "types", new BsonArray { new BsonDocument("type", "string") } },
                },
            });
        MongoDBRAGProvider provider = CreateSearchProvider();

        // Atlas Search accepts an object form of "dynamic" (e.g. selecting a named type set), not only a plain
        // boolean; ToBoolean() on a BsonDocument throws, so this must be recognized without crashing, and treated
        // the same as a boolean "true" -- every field is indexed automatically, so there is nothing to enumerate.
        await provider.ValidateSearchIndexAsync();
    }

    [Fact]
    public async Task ValidateRejectsAMalformedDynamicMappingShapeWithAnActionableError()
    {
        MongoDBRAGProvider provider = await CreateProviderOverListingAsync(new BsonDocument("dynamic", 1));

        // Neither a boolean nor an object -- must fail with an actionable MongoDBIndexMismatchException rather
        // than an unhandled BsonException from ToBoolean().
        MongoDBIndexMismatchException exception = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateSearchIndexAsync());
        Assert.Contains("dynamic", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ValidateAcceptsAMultiTypeFieldMappingWhenAnyDefinitionIsTextCompatible()
    {
        await CreateRealSearchAsync(FieldMappings((
            "text",
            new BsonArray { new BsonDocument("type", "number"), new BsonDocument("type", "string") })));
        MongoDBRAGProvider provider = CreateSearchProvider();

        // Atlas Search supports mapping a single field to multiple type definitions simultaneously (e.g. both
        // "number" and "string"); this is text-compatible because at least one applicable definition is.
        await provider.ValidateSearchIndexAsync();
    }

    [Fact]
    public async Task ValidateRejectsAMultiTypeFieldMappingWhenNoDefinitionIsTextCompatible()
    {
        await CreateRealSearchAsync(FieldMappings((
            "text",
            new BsonArray { new BsonDocument("type", "number"), new BsonDocument("type", "date") })));
        MongoDBRAGProvider provider = CreateSearchProvider();

        // Every definition in the multi-type array is confirmed non-text-compatible -- this must be rejected.
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => provider.ValidateSearchIndexAsync());
    }

    [Fact]
    public async Task ValidateRejectsAMalformedMultiTypeFieldMappingEntryWithAnActionableError()
    {
        MongoDBRAGProvider provider = await CreateProviderOverListingAsync(
            FieldMappings(("text", new BsonArray { "not-a-mapping-object" })));

        MongoDBIndexMismatchException exception = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateSearchIndexAsync());
        Assert.Contains("text", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateRejectsAFieldMappingWithAnUnrecognizedShapeWithAnActionableError()
    {
        MongoDBRAGProvider provider = await CreateProviderOverListingAsync(
            FieldMappings(("text", "not-an-object-or-array")));

        // Neither a mapping document nor an array of mapping documents -- must fail actionably rather than crash.
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => provider.ValidateSearchIndexAsync());
    }

    [Fact]
    public async Task ValidateRejectsANotReadyIndexWhenReadyIsRequired()
    {
        await CreateRealSearchAsync(DefaultMappings(), waitQueryable: false);
        var injector = FaultInjector.Over(Collection);
        // Simulates a BUILDING index: a long BUILDING phase cannot be produced on demand (a real index is queryable
        // within about a second).
        injector.ReplaceResult(List, 1, Listing(Building()));
        MongoDBRAGProvider provider = CreateSearchProvider(injector.Collection);

        await Assert.ThrowsAsync<MongoDBIndexNotReadyException>(() => provider.ValidateSearchIndexAsync());

        Assert.Equal(1, injector.CallCount(List));
    }

    [Fact]
    public async Task ValidateAllowsANotReadyIndexWhenReadyIsNotRequired()
    {
        await CreateRealSearchAsync(DefaultMappings(), waitQueryable: false);
        var injector = FaultInjector.Over(Collection);
        // Simulates a BUILDING index: a long BUILDING phase cannot be produced on demand (a real index is queryable
        // within about a second).
        injector.ReplaceResult(List, 1, Listing(Building()));
        MongoDBRAGProvider provider = CreateSearchProvider(injector.Collection);

        await provider.ValidateSearchIndexAsync(requireReady: false);

        Assert.Equal(1, injector.CallCount(List));
    }

    [Fact]
    public async Task ValidateOnlyAppliesToFullTextMode()
    {
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGProvider provider = CreateProvider(
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn },
            collection: injector.Collection);

        await Assert.ThrowsAsync<MongoDBCapabilityException>(() => provider.ValidateSearchIndexAsync());

        Assert.Equal(0, injector.CallCount(List));
    }

    [Fact(Timeout = 30_000)]
    public async Task ValidatePropagatesCancellationRatherThanWrappingIt()
    {
        var injector = FaultInjector.Over(Collection);
        injector.Hang(List, 1);
        MongoDBRAGProvider provider = CreateSearchProvider(injector.Collection);
        using var cancellation = new CancellationTokenSource();

        // The real listing is in flight (hung) when the caller cancels.
        Task validate = provider.ValidateSearchIndexAsync(cancellationToken: cancellation.Token);
        await injector.WaitUntilReachedAsync(List, 1, validate);
        cancellation.Cancel();

        Exception exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => validate);
        ExceptionChain.AssertNoTimeout(exception);
    }

    [Fact]
    public async Task ValidateWrapsAListingFailureAsACapabilityError()
    {
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(
            List,
            1,
            new MongoConnectionException(
                new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
                "offline"));
        MongoDBRAGProvider provider = CreateSearchProvider(injector.Collection);

        await Assert.ThrowsAsync<MongoDBCapabilityException>(() => provider.ValidateSearchIndexAsync());

        Assert.Equal(1, injector.CallCount(List));
    }

    [Fact]
    public async Task ValidateReusesACachedResultWithinTheBoundedInterval()
    {
        await CreateRealSearchAsync(DefaultMappings());
        var injector = FaultInjector.Over(Collection);
        var clock = new FakeTimeProvider();
        MongoDBRAGProvider provider = CreateSearchProvider(injector.Collection, clock: clock);

        await provider.ValidateSearchIndexAsync();
        Assert.Equal(1, injector.CallCount(List));

        // The clock moves only here, between two sequential calls, never over an in-flight one.
        clock.Advance(TimeSpan.FromSeconds(1));
        await provider.ValidateSearchIndexAsync();

        Assert.Equal(1, injector.CallCount(List));
    }

    [Fact]
    public async Task ValidateRefreshBypassesTheCache()
    {
        await CreateRealSearchAsync(DefaultMappings());
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGProvider provider = CreateSearchProvider(injector.Collection, clock: new FakeTimeProvider());

        await provider.ValidateSearchIndexAsync();
        Assert.Equal(1, injector.CallCount(List));
        await provider.ValidateSearchIndexAsync(refresh: true);

        Assert.Equal(2, injector.CallCount(List));
    }

    [Fact]
    public async Task ValidateExpiresTheCacheAfterTheBoundedInterval()
    {
        await CreateRealSearchAsync(DefaultMappings());
        var injector = FaultInjector.Over(Collection);
        var clock = new FakeTimeProvider();
        MongoDBRAGProvider provider = CreateSearchProvider(injector.Collection, clock: clock);

        await provider.ValidateSearchIndexAsync();
        // Still cached at 29 s (the clock only moves between sequential calls, never over an in-flight real call).
        clock.Advance(TimeSpan.FromSeconds(29));
        await provider.ValidateSearchIndexAsync();
        Assert.Equal(1, injector.CallCount(List));

        // Expired at 31 s: the bound is 30 s, so a longer cache constant fails here.
        clock.Advance(TimeSpan.FromSeconds(2));
        await provider.ValidateSearchIndexAsync();

        Assert.Equal(2, injector.CallCount(List));
    }

    [Fact]
    public async Task ValidateDoesNotServeAStaleNotReadyCacheWhenReadinessIsLaterRequired()
    {
        await CreateRealSearchAsync(DefaultMappings());
        var injector = FaultInjector.Over(Collection);
        // Call 1 simulates a BUILDING index (a long BUILDING phase cannot be produced on demand); call 2 is the real,
        // queryable index.
        injector.ReplaceResult(List, 1, Listing(Building()));
        MongoDBRAGProvider provider = CreateSearchProvider(injector.Collection, clock: new FakeTimeProvider());

        // A cached "not required to be ready" validation must not silently satisfy a later call that does require
        // readiness -- otherwise a caller could observe a stale non-ready index as validated.
        await provider.ValidateSearchIndexAsync(requireReady: false);
        Assert.Equal(1, injector.CallCount(List));

        await provider.ValidateSearchIndexAsync(requireReady: true);

        Assert.Equal(2, injector.CallCount(List));
    }

    private MongoDBRAGProvider CreateSearchProvider(
        IMongoCollection<BsonDocument>? collection = null,
        string textField = "text",
        TimeProvider? clock = null)
    {
        var provider = new MongoDBRAGProvider(
            collection ?? Collection,
            new MongoDBRAGProviderOptions
            {
                SearchMode = MongoDBSearchMode.FullText,
                SearchIndexName = IndexName,
                SearchTextFieldNames = [textField],
            });
        if (clock is not null)
        {
            provider.TimeProvider = clock;
        }

        return provider;
    }

    /// <summary>
    /// A provider whose first index listing shows a READY search index with <paramref name="malformedMappings"/>. The
    /// listing is replaced because createSearchIndex rejects this definition (code 8), so the server cannot hold it. A
    /// valid real index sits behind it, so the listing call still goes to the real server.
    /// </summary>
    private async Task<MongoDBRAGProvider> CreateProviderOverListingAsync(BsonDocument malformedMappings)
    {
        await CreateRealSearchAsync(DefaultMappings());
        BsonDocument index = RAGIndexDocuments.ValidSearchIndex(IndexName);
        index["latestDefinition"] = new BsonDocument("mappings", malformedMappings);
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult(List, 1, Listing(index));
        return CreateSearchProvider(injector.Collection);
    }

    /// <summary>Creates a real <c>search</c> index with exactly <paramref name="mappings"/> and waits for it to be listed.</summary>
    private async Task CreateRealSearchAsync(BsonDocument mappings, bool waitQueryable = true, BsonArray? typeSets = null)
    {
        var definition = new BsonDocument("mappings", mappings);
        if (typeSets is not null)
        {
            definition["typeSets"] = typeSets;
        }

        await Collection.SearchIndexes.CreateOneAsync(new CreateSearchIndexModel(
            IndexName, SearchIndexType.Search, definition));
        await RAGSearchHelpers.WaitForIndexAsync(Collection, IndexName, waitQueryable, IndexDeadline);
    }

    private static BsonDocument DefaultMappings() => FieldMappings(("text", new BsonDocument("type", "string")));

    private static BsonDocument FieldMappings(params (string Path, BsonValue Mapping)[] fields)
    {
        var fieldDocument = new BsonDocument();
        foreach ((string path, BsonValue mapping) in fields)
        {
            fieldDocument[path] = mapping;
        }

        return new BsonDocument { { "dynamic", false }, { "fields", fieldDocument } };
    }

    private static BsonDocument Building()
    {
        BsonDocument index = RAGIndexDocuments.ValidSearchIndex(IndexName);
        index["status"] = "BUILDING";
        index["queryable"] = false;
        return index;
    }

    /// <summary>A listing replacement: the real reply is read and discarded, and the provider sees these documents.</summary>
    private static Func<IAsyncCursor<BsonDocument>, IAsyncCursor<BsonDocument>> Listing(params BsonDocument[] indexes) =>
        RAGIndexDocuments.Listing(indexes);
}
