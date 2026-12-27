using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using static MongoDB.AgentFramework.Tests.RAG.RAGChunkDocuments;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// The reranking behaviour a real Atlas Local server can answer. Atlas Local rejects <c>$rerank</c> (code 40324, on 8.3.2
/// and on 9.0.9), so it can never return reranked output; <see cref="MongoDBRetrieverRerankingTests"/> covers
/// that with the one RAG server double. Here the server is real: a plain search, its real <c>buildInfo</c>, and its
/// real <c>$rerank</c> rejection. Nothing replaces the server's version (L-071).
/// </summary>
/// <remarks>
/// <see cref="MongoDBRetriever"/> checks the version first (<c>buildInfo</c> must report 9 or later), so the outcome
/// depends on the image. On a server of version 9 or later (<c>latest</c>) the gate passes, the aggregate carrying
/// <c>$rerank</c> reaches the server, and the real 40324 rejection is translated to a <see cref="MongoDBCapabilityException"/>.
/// On an older server (8.3.2) the gate throws the same exception type before any aggregate is sent; the tests then assert
/// that path. The pipeline-shape assertions need a 9.x server; the pure <c>RAGPipelineBuilderTests</c> cover them too.
/// The Hybrid tests guard the pipeline shape on the wire, exactly one aggregate, and a <see cref="MongoDBCapabilityException"/>
/// whose inner <c>MongoCommandException</c> is code 40324 naming <c>$rerank</c>. They do not guard that the rerank mapping
/// produced the wrapper: in HybridRrf mode today the <c>$rankFusion</c> mapping does (see the catch order in
/// <c>MongoDBRetriever.SearchCoreAsync</c>); that is filed separately.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag")]
public sealed class MongoDBRetrieverRerankingRealServerTests : RAGRealServerTestBase
{
    private const string Aggregate = "AggregateAsync";
    private const string BuildInfo = "Database.RunCommandAsync";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    [Fact(Timeout = 90_000)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task WithoutRerankingResultsCarryNoRerankScoreOrDetails()
    {
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: false);
        var injector = FaultInjector.Over(Collection);
        MongoDBRetriever provider = CreateProvider(
            new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.VectorAnn },
            collection: injector.Collection);

        MongoDBSearchResult result = Assert.Single(
            await RAGSearchHelpers.SearchUntilCountAsync(provider, "blue widgets", 1, Deadline));

        Assert.Null(result.RerankScore);
        Assert.Null(result.ScoreDetails);
        // The non-rerank pipeline still skips the buildInfo gate entirely.
        Assert.Equal(0, injector.CallCount(BuildInfo));
    }

    [Fact(Timeout = 60_000)]
    public async Task ValidateRerankCapabilityFailsClearlyBelowMongoDB9()
    {
        var injector = FaultInjector.Over(Collection);
        // Atlas Local latest reports 9.x, so the below-9 gate needs a replaced version (an old server version; Atlas Local
        // 8.3.2 reported 8.3.2 itself).
        const string reportedVersion = "8.3.2";
        injector.ReplaceResult<BsonDocument>(BuildInfo, 1, _ => new BsonDocument("version", reportedVersion));
        MongoDBRetriever provider = CreateProvider(
            new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.VectorAnn, EnableReranking = true },
            collection: injector.Collection);

        MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.SearchAsync("blue widgets"));

        Assert.Contains("9.0+", exception.Message);
        Assert.Contains(reportedVersion, exception.Message);
        // No retrieval stage ever reached the server: the version gate failed first.
        Assert.Equal(0, injector.CallCount(Aggregate));
        Assert.Equal(1, injector.CallCount(BuildInfo));
    }

    [Fact(Timeout = 90_000)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task ARealRerankRejectionFromAtlasLocalIsACapabilityErrorNotAGenericRetrievalFailure()
    {
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: false);
        var injector = FaultInjector.Over(Collection);
        TestServerVersion version = await TestServerVersion.GetAsync();
        MongoDBRetriever provider = CreateProvider(
            new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.VectorAnn, EnableReranking = true },
            collection: injector.Collection);

        MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.SearchAsync("blue widgets"));

        if (version.Major < 9)
        {
            // Atlas Local 8.3.2 reports its real version, below 9: the version gate throws before any aggregate is sent.
            // The pipeline reaching the server and the real 40324 need a 9.x server (ValidateRerankCapabilityFailsClearlyBelowMongoDB9
            // also covers the gate).
            AssertVersionGateFailed(injector, exception, version, expectedVersionChecks: 1);
            return;
        }

        // On 9.x the real version passes the gate and the aggregate carrying $rerank reaches the real server, which rejects it.
        Assert.Equal(1, injector.CallCount(Aggregate));
        var rejection = Assert.IsType<MongoCommandException>(exception.InnerException);
        Assert.Equal(40324, rejection.Code);
        Assert.Contains("$rerank", rejection.ErrorMessage);
        Assert.Contains("$rerank", exception.Message);
    }

    [Fact(Timeout = 90_000)]
    [Trait("Category", "integration-rag-hybrid")]
    [FreshDatabase("It creates and waits for vector and search indexes.")]
    public async Task AHybridRerankRejectionBlamesRerankNotRankFusion()
    {
        TestServerVersion version = await TestServerVersion.GetAsync();
        if (version.Major < 9)
        {
            return; // the version gate answers first, as the vector test above asserts
        }

        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: true);
        MongoDBRetriever provider = CreateProvider(new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.HybridRrf,
            EnableReranking = true,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        });

        // Atlas Local has no $rerank, and says so with the code it uses for any stage it does not know.
        MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.SearchAsync("blue widgets"));

        Assert.Contains("$rerank aggregation stage", exception.Message);
        Assert.DoesNotContain("rankFusion", exception.Message);
    }

    [Fact(Timeout = 90_000)]
    [Trait("Category", "integration-rag-hybrid")]
    [FreshDatabase("It creates and waits for vector and search indexes.")]
    public async Task HybridRerankingAppendsRerankAfterRetrievalAndNarrowsToTopK()
    {
        IReadOnlyList<BsonDocument>? stages = await HybridRerankStagesAsync(new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.HybridRrf,
            MaxResults = 5,
            EnableReranking = true,
            RerankModel = "rerank-3",
            RerankCandidateCount = 40,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        });
        if (stages is null)
        {
            return; // server below 9: the gate was asserted in the helper
        }

        MongoDBRetrieverRerankingTests.AssertRerankAfterRetrieval(
            stages, MongoDBSearchMode.HybridRrf, expectedLimit: 5, expectedCandidates: 40, "rerank-3");
    }

    [Theory(Timeout = 90_000)]
    [InlineData(null, 500)]
    // Not past what the application lets the vector search consider.
    [InlineData(150, 150)]
    [Trait("Category", "integration-rag-hybrid")]
    [FreshDatabase("It creates and waits for vector and search indexes.")]
    public async Task HybridBranchesHandOverAsManyAsTheRerankerIsToSee(int? numCandidates, int expectedVectorLimit)
    {
        IReadOnlyList<BsonDocument>? stages = await HybridRerankStagesAsync(new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.HybridRrf,
            NumCandidates = numCandidates,
            EnableReranking = true,
            RerankCandidateCount = 500,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        });
        if (stages is null)
        {
            return;
        }

        BsonDocument pipelines = stages[0]["$rankFusion"]["input"]["pipelines"].AsBsonDocument;
        Assert.Equal(expectedVectorLimit, pipelines["vector"][0]["$vectorSearch"]["limit"].AsInt32);
        Assert.Equal(500, pipelines["text"].AsBsonArray[^1]["$limit"].AsInt32);
    }

    [Fact(Timeout = 90_000)]
    [Trait("Category", "integration-rag-hybrid")]
    [FreshDatabase("It creates and waits for vector and search indexes.")]
    public async Task HybridRerankingPreservesTheFusedScoreAndRawScoreDetailsBeforeRerank()
    {
        IReadOnlyList<BsonDocument>? stages = await HybridRerankStagesAsync(new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.HybridRrf,
            EnableReranking = true,
            RerankCandidateCount = 40,
            IncludeScoreDetails = true,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        });
        if (stages is null)
        {
            return; // server below 9: the gate was asserted in the helper
        }

        int rerankIndex = stages.ToList().FindIndex(stage => stage.Contains("$rerank"));
        // The preservation $set comes strictly before $rerank and carries both the fused score and the raw
        // $rankFusion scoreDetails, which the rerank stage's metadata would otherwise replace.
        BsonDocument preserve = stages[rerankIndex - 1]["$set"].AsBsonDocument;
        Assert.Equal(new BsonDocument("$meta", "score"), preserve["_ragRetrievalScore"].AsBsonDocument);
        Assert.Equal(new BsonDocument("$meta", "scoreDetails"), preserve["_ragScoreDetails"].AsBsonDocument);
    }

    /// <summary>
    /// Runs a Hybrid reranking search against real indexes and returns the retrieval <c>aggregate</c>'s pipeline as the
    /// server received it. The server accepts the Hybrid stages but rejects <c>$rerank</c>, so the search itself fails
    /// with a <see cref="MongoDBCapabilityException"/>, which this asserts; the stages are what the test is about. On a
    /// server below 9 the version gate fails first and nothing reaches the server: this asserts that and returns null.
    /// </summary>
    private async Task<IReadOnlyList<BsonDocument>?> HybridRerankStagesAsync(MongoDBRetrieverOptions options)
    {
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: true);
        var recorder = new CommandRecorder();
        var injector = FaultInjector.Over(await RecordedCollectionAsync(recorder));
        TestServerVersion version = await TestServerVersion.GetAsync();
        MongoDBRetriever provider = CreateProvider(options, collection: injector.Collection);

        MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.SearchAsync("blue widgets"));

        if (version.Major < 9)
        {
            // Atlas Local 8.3.2 reports its real version, below 9: the version gate throws before any aggregate is sent.
            // The pipeline-shape assertions need a 9.x server; the pure RAGPipelineBuilderTests cover them too, and
            // ValidateRerankCapabilityFailsClearlyBelowMongoDB9 covers the gate.
            AssertVersionGateFailed(injector, exception, version, expectedVersionChecks: 2);
            return null;
        }

        Assert.Equal(1, injector.CallCount(Aggregate));
        // The inner failure is the server's own $rerank rejection (40324 naming $rerank), not a $rankFusion one. This does
        // not prove the rerank mapping built the wrapper: on 9.x the $rankFusion catch does (see the class remarks).
        var rejection = Assert.IsType<MongoCommandException>(exception.InnerException);
        Assert.Equal(40324, rejection.Code);
        Assert.Contains("$rerank", rejection.ErrorMessage);
        return RAGSearchHelpers.AggregateStages(recorder);
    }

    /// <summary>On a server below 9 the version gate fails before any aggregate is sent.</summary>
    private static void AssertVersionGateFailed(FaultInjector injector, MongoDBCapabilityException exception, TestServerVersion version, int expectedVersionChecks)
    {
        Assert.Contains("9.0+", exception.Message);
        Assert.Contains(version.Text, exception.Message);
        Assert.Equal(0, injector.CallCount(Aggregate));
        Assert.Equal(expectedVersionChecks, injector.CallCount(BuildInfo));
    }
}
