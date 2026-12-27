using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using static MongoDB.AgentFramework.Tests.RAG.RAGChunkDocuments;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Hybrid search's pre-check and failure translation, and its read-only guarantee. Every call goes through a
/// <see cref="FaultInjector"/> over the real collection for call counts (<c>aggregate</c>, the <c>buildInfo</c> command
/// through <c>Database.RunCommandAsync</c>, index listings); it fails the <c>aggregate</c> only where the server can't be
/// made to produce the error (an unsupported <c>$rankFusion</c> on a server that supports it, an arbitrary command error).
/// </summary>
/// <remarks>
/// Differences from the hand-written double: its counters are the injector's call counts; the "valid indexes" are real,
/// queryable indexes; a missing search index is a real missing index.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag-hybrid")]
[FreshDatabase("Its tests create and wait for vector and search indexes, or only a vector index.")]
public sealed class MongoDBRetrieverHybridSearchFaultTests : RAGRealServerTestBase
{
    private const string Aggregate = "AggregateAsync";
    private const string BuildInfo = "Database.RunCommandAsync";
    private const string List = "SearchIndexes.ListAsync";
    private const string CreateIndex = "SearchIndexes.CreateOneAsync";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static MongoDBRetrieverOptions Options() =>
        new()
        {
            SearchMode = MongoDBSearchMode.HybridRrf,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        };

    [Fact(Timeout = 90_000)]
    public async Task HybridSearchAsyncValidatesCapabilityBeforeAggregatingAndNeverAggregatesWhenValidationFails()
    {
        // A real vector index and no search index: the pre-check finds the search index missing.
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: false);
        var injector = FaultInjector.Over(Collection);
        MongoDBRetriever provider = CreateProvider(Options(), collection: injector.Collection);

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => provider.SearchAsync("blue widgets"));

        Assert.Equal(0, injector.CallCount(Aggregate));
        Assert.Equal(1, injector.CallCount(BuildInfo));
        Assert.True(injector.CallCount(List) >= 1);
    }

    [Fact(Timeout = 90_000)]
    public async Task HybridSearchAsyncReusesTheCachedCapabilityValidationAcrossCalls()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: true);
        var injector = FaultInjector.Over(Collection);
        MongoDBRetriever provider = CreateProvider(Options(), collection: injector.Collection);

        await provider.SearchAsync("blue widgets");
        Assert.Equal(1, injector.CallCount(BuildInfo));
        Assert.Equal(2, injector.CallCount(List));
        Assert.Equal(1, injector.CallCount(Aggregate));

        await provider.SearchAsync("blue widgets");

        // The second search validated nothing again: it only aggregated.
        Assert.Equal(1, injector.CallCount(BuildInfo));
        Assert.Equal(2, injector.CallCount(List));
        Assert.Equal(2, injector.CallCount(Aggregate));
    }

    [Fact(Timeout = 90_000)]
    public async Task HybridSearchAsyncWrapsARecognizedRankFusionUnsupportedCommandErrorAsACapabilityException()
    {
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: true);
        var injector = FaultInjector.Over(Collection);
        // Atlas Local supports $rankFusion, so the server can't be made to reject it: the aggregate fails before it runs.
        MongoCommandException failure = ServerErrors.CommandFailed(40324, "Unrecognized pipeline stage name: '$rankFusion'");
        injector.FailBefore(Aggregate, 1, failure);
        MongoDBRetriever provider = CreateProvider(Options(), collection: injector.Collection);

        MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.SearchAsync("blue widgets"));

        Assert.Same(failure, exception.InnerException);
        // The pre-check passed against the real indexes first, then the one aggregate failed.
        Assert.Equal(1, injector.CallCount(BuildInfo));
        Assert.Equal(2, injector.CallCount(List));
        Assert.Equal(1, injector.CallCount(Aggregate));
    }

    [Theory(Timeout = 90_000)]
    [InlineData(115, "command not supported")]
    [InlineData(2, "no such stage: $RANKFUSION")]
    public async Task HybridSearchAsyncRecognizesEveryOtherRankFusionUnsupportedShapeAsACapabilityException(
        int code, string message)
    {
        // The code-only shape (115) and the message-only shape (an unrelated code whose text names rankFusion, in any case).
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: true);
        var injector = FaultInjector.Over(Collection);
        // Atlas Local supports $rankFusion, so the server can't be made to reject it: the aggregate fails before it runs.
        MongoCommandException failure = ServerErrors.CommandFailed(code, message);
        injector.FailBefore(Aggregate, 1, failure);
        MongoDBRetriever provider = CreateProvider(Options(), collection: injector.Collection);

        MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.SearchAsync("blue widgets"));

        Assert.Same(failure, exception.InnerException);
        Assert.Equal(1, injector.CallCount(Aggregate));
    }

    [Fact(Timeout = 90_000)]
    public async Task HybridSearchAsyncTranslatesAnUnrecognizedAggregationErrorAsAGenericRetrievalFailure()
    {
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: true);
        var injector = FaultInjector.Over(Collection);
        // A command error the server can't be made to produce on demand.
        MongoCommandException failure = ServerErrors.CommandFailed(11600, "InterruptedAtShutdown");
        injector.FailBefore(Aggregate, 1, failure);
        MongoDBRetriever provider = CreateProvider(Options(), collection: injector.Collection);

        MongoDBRetrievalException exception = await Assert.ThrowsAsync<MongoDBRetrievalException>(
            () => provider.SearchAsync("blue widgets"));

        Assert.Same(failure, exception.InnerException);
        Assert.Equal(2, injector.CallCount(List));
        Assert.Equal(1, injector.CallCount(Aggregate));
    }

    [Fact(Timeout = 90_000)]
    public async Task SearchNeverCreatesAnIndex()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        // Retrieval is read-only with respect to index management: validating the configured indexes must never create
        // one. Only an explicit setup call creates indexes.
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: true);
        List<BsonDocument> before = await RAGSearchHelpers.ListIndexesAsync(Collection);
        var injector = FaultInjector.Over(Collection);
        MongoDBRetriever provider = CreateProvider(Options(), collection: injector.Collection);

        await RAGSearchHelpers.SearchUntilCountAsync(provider, "blue widgets", 1, Deadline);

        Assert.Equal(0, injector.CallCount(CreateIndex));
        // Allow-list: aggregates, the version check and index listings only (no insert, update, delete or index change).
        Assert.NotEmpty(injector.Calls);
        Assert.All(injector.Calls, call => Assert.Contains(call, new[] { Aggregate, BuildInfo, List }));
        Assert.Equal(
            before.Select(index => index["name"].AsString),
            (await RAGSearchHelpers.ListIndexesAsync(Collection)).Select(index => index["name"].AsString));
    }
}
