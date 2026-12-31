using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using static MongoDB.AgentFramework.Tests.RAG.RAGChunkDocuments;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Hybrid (<c>$rankFusion</c> over a vector and a text input) retrieval through <see cref="MongoDBRetriever"/> against
/// real Atlas Local Vector Search and Search indexes. Pipeline shape is read from the <c>aggregate</c> command on the wire.
/// </summary>
/// <remarks>
/// Differences from the hand-written double these tests used before: the fused score is the real reciprocal-rank-fusion
/// score (a small positive number, not a canned 0.031); <c>RawDocument</c> is the stored document without its
/// embedding, minus the score aliases; the server's real <c>scoreDetails</c> document replaces the canned one; and the
/// first searches after the indexes are queryable can be empty, so results are read with
/// <see cref="RAGSearchHelpers.SearchUntilCountAsync"/>.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag-hybrid")]
[FreshDatabase("Its tests create and wait for vector and search indexes.")]
public sealed class MongoDBRetrieverHybridSearchTests : RAGRealServerTestBase
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static MongoDBRetrieverOptions Options(bool tenantFilter = true) =>
        new()
        {
            SearchMode = MongoDBSearchMode.HybridRrf,
            MandatoryFilter = tenantFilter ? MongoDBSearchFilter.Equal("tenant_id", "tenant-a") : null,
        };

    /// <summary>
    /// Seeds <paramref name="chunks"/>, provisions both default indexes, and searches (polled to one settled result per
    /// chunk) through a provider over a recording client; returns what the wire saw.
    /// </summary>
    private async Task<(IReadOnlyList<MongoDBSearchResult> Results, IReadOnlyList<BsonDocument> Stages)> SearchRecordedAsync(
        MongoDBRetrieverOptions options,
        params BsonDocument[] chunks)
    {
        await SeedAsync(chunks);
        await ProvisionAsync(vector: true, search: true);
        var recorder = new CommandRecorder();
        IMongoCollection<BsonDocument> recorded = await RecordedCollectionAsync(recorder);
        MongoDBRetriever provider = CreateProvider(options, collection: recorded);

        IReadOnlyList<MongoDBSearchResult> results =
            await RAGSearchHelpers.SearchUntilCountAsync(provider, "blue widgets", chunks.Length, Deadline);

        return (results, RAGSearchHelpers.AggregateStages(recorder));
    }

    // What an index does differently from the options is for ValidateIndexesAsync to say: a search only needs the indexes
    // to answer, and to index the fields the mandatory filter uses.
    [Fact(Timeout = 90_000)]
    public async Task ASearchIsNotRefusedForAnIndexThatOnlyDiffersFromTheOptions()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: true);
        MongoDBRetrieverOptions options = Options();
        options.SearchAnalyzer = "lucene.english";
        options.Similarity = MongoDBVectorSimilarity.Euclidean;
        MongoDBRetriever provider = CreateProvider(options);

        Assert.Single(await RAGSearchHelpers.SearchUntilCountAsync(provider, "blue widgets", 1, Deadline));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateIndexesAsync(TestContext.Current.CancellationToken));
    }

    // Atlas Local 8.0.40 has $rankFusion switched off, so both refuse there; on 8.3.2 and 9.0.9 both work.
    [Fact(Timeout = 90_000)]
    public async Task ValidateSaysWhatASearchWouldAboutRankFusion()
    {
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: true);
        MongoDBRetriever provider = CreateProvider(Options());

        Exception? searched = await Record.ExceptionAsync(() => provider.SearchAsync("blue widgets"));
        Exception? validated = await Record.ExceptionAsync(
            () => provider.ValidateIndexesAsync(TestContext.Current.CancellationToken));

        Assert.Equal(searched?.GetType(), validated?.GetType());
    }

    // The reply is the one Atlas Local 8.0.40 gives, injected so that a run on a newer server covers it too.
    [Fact(Timeout = 90_000)]
    public async Task ValidateReportsAServerThatRefusesRankFusion()
    {
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: true);
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(
            "AggregateAsync",
            1,
            ServerErrors.CommandFailed(
                224,
                "QueryFeatureNotAllowed",
                "$rankFusion is not allowed with the current configuration."));
        MongoDBRetriever provider = CreateProvider(Options(), collection: injector.Collection);

        MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.ValidateIndexesAsync(TestContext.Current.CancellationToken));

        Assert.Contains("$rankFusion", exception.Message, StringComparison.Ordinal);
    }

    [Fact(Timeout = 90_000)]
    public async Task ASearchIsRefusedForAFilterFieldAnIndexDoesNotHave()
    {
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(VectorDefinition(filterFieldPaths: "source"), SearchDefinition());

        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => CreateProvider(Options()).SearchAsync("blue widgets"));
    }

    // The server keeps answering from the old version of an index while it builds the new one (about 3 s on Atlas Local
    // 9.0.9, longer for real data), so a changed index must not stop every search until it is ready.
    [Theory(Timeout = 90_000)]
    [InlineData("BUILDING")]
    [InlineData("STALE")]
    public async Task ASearchWorksWhileTheIndexesAreBeingRebuilt(string status)
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        MongoDBRetriever provider = (await CreateProviderSeeingAsync(status, vectorQueryable: true, searchQueryable: true)).Provider;

        Assert.Equal("chunk-1", Assert.Single(await provider.SearchAsync("blue widgets")).Id);

        // The explicit check still says that they are not ready: the search's own check does not count as that one.
        await Assert.ThrowsAsync<MongoDBIndexNotReadyException>(() => provider.ValidateHybridSearchCapabilityAsync());
    }

    // A change to an unknown type set makes the server list the index as FAILED and queryable. No listing is replaced here.
    [Theory(Timeout = 90_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterAFailedChangeASearchGoesByTheVersionThatStillAnswers(bool answersTheFilter)
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        CancellationToken token = TestContext.Current.CancellationToken;
        await SeedAsync(Chunk("chunk-1"));
        const string name = "agent_framework_rag_search";
        BsonDocument with = BsonDocument.Parse(
            """{"mappings":{"dynamic":false,"fields":{"text":{"type":"string"},"tenant_id":{"type":"token"}}}}""");
        BsonDocument without = BsonDocument.Parse(
            """{"mappings":{"dynamic":false,"fields":{"text":{"type":"string"}}}}""");
        await ProvisionAsync(vector: true, search: false);
        await Collection.SearchIndexes.CreateOneAsync(
            new CreateSearchIndexModel(name, SearchIndexType.Search, answersTheFilter ? with : without), token);
        await RAGSearchHelpers.WaitForIndexAsync(Collection, name, queryable: true, Deadline);

        // The version that fails has the filter's field when the one that answers has not.
        BsonDocument broken = answersTheFilter ? without : with;
        broken["mappings"]["dynamic"] = new BsonDocument("typeSet", "nope");
        await Collection.SearchIndexes.UpdateAsync(name, broken, token);
        BsonDocument index;
        do
        {
            await Task.Delay(200, token);
            index = (await RAGSearchHelpers.ListIndexesAsync(Collection)).Single(i => i["name"] == name);
        }
        while (index["status"] != "FAILED");

        Assert.True(index["queryable"].ToBoolean());
        MongoDBRetriever provider = CreateProvider(Options());
        if (answersTheFilter)
        {
            Assert.Single(await RAGSearchHelpers.SearchUntilCountAsync(provider, "blue widgets", 1, Deadline));
        }
        else
        {
            MongoDBIndexMismatchException mismatch =
                await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => provider.SearchAsync("blue widgets"));
            Assert.Contains("tenant_id", mismatch.Message, StringComparison.Ordinal);
        }
    }

    // MongoDB documents that a FAILED index may be queryable: a change to it failed, and it answers from the version before.
    [Fact(Timeout = 90_000)]
    public async Task ASearchWorksWithIndexesWhoseChangeFailedWhileTheyStillAnswer()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        MongoDBRetriever provider = (await CreateProviderSeeingAsync("FAILED", vectorQueryable: true, searchQueryable: true)).Provider;

        Assert.Equal("chunk-1", Assert.Single(await provider.SearchAsync("blue widgets")).Id);

        await Assert.ThrowsAsync<MongoDBIndexFailedException>(() => provider.ValidateHybridSearchCapabilityAsync());
    }

    [Theory(Timeout = 90_000)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ASearchFailsAtOnceWhenAFailedIndexCannotAnswer(bool vectorQueryable, bool searchQueryable)
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        (MongoDBRetriever provider, FaultInjector injector) =
            await CreateProviderSeeingAsync("FAILED", vectorQueryable, searchQueryable);

        await Assert.ThrowsAsync<MongoDBIndexFailedException>(() => provider.SearchAsync("blue widgets"));

        Assert.Equal(0, injector.CallCount("AggregateAsync"));
    }

    [Theory(Timeout = 90_000)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ASearchFailsWhenAnIndexCannotAnswer(bool vectorQueryable, bool searchQueryable)
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        (MongoDBRetriever provider, FaultInjector injector) =
            await CreateProviderSeeingAsync("BUILDING", vectorQueryable, searchQueryable);

        await Assert.ThrowsAsync<MongoDBIndexNotReadyException>(() => provider.SearchAsync("blue widgets"));

        Assert.Equal(0, injector.CallCount("AggregateAsync"));
    }

    /// <summary>
    /// A provider over real, settled indexes and one chunk that sees both indexes listed in another state. The server
    /// can't be held in the state, so every listing is replaced by the real one with these values.
    /// </summary>
    private async Task<(MongoDBRetriever Provider, FaultInjector Injector)> CreateProviderSeeingAsync(
        string status, bool vectorQueryable, bool searchQueryable)
    {
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: true);
        MongoDBRetriever settled = CreateProvider(Options());
        await RAGSearchHelpers.SearchUntilCountAsync(settled, "blue widgets", 1, Deadline);
        BsonDocument[] indexes = [.. await RAGSearchHelpers.ListIndexesAsync(Collection)];
        BsonDocument vector = indexes.Single(static index => index["type"] == "vectorSearch");
        BsonDocument search = indexes.Single(static index => index["type"] == "search");
        vector["status"] = search["status"] = status;
        vector["queryable"] = vectorQueryable;
        search["queryable"] = searchQueryable;

        var injector = FaultInjector.Over(Collection);
        for (int call = 1; call <= 4; call++)
        {
            injector.ReplaceResult("SearchIndexes.ListAsync", call, RAGIndexDocuments.Listing(call % 2 == 1 ? vector : search));
        }

        return (CreateProvider(Options(), collection: injector.Collection), injector);
    }

    [Fact(Timeout = 90_000)]
    public async Task HybridSearchLeadsWithRankFusionAndPlacesIndependentFiltersInBothInputs()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        (IReadOnlyList<MongoDBSearchResult> results, IReadOnlyList<BsonDocument> stages) =
            await SearchRecordedAsync(Options(), Chunk("chunk-1"));

        BsonDocument rankFusion = stages[0]["$rankFusion"].AsBsonDocument;
        BsonDocument pipelines = rankFusion["input"]["pipelines"].AsBsonDocument;
        BsonDocument vectorSearch = pipelines["vector"].AsBsonArray[0].AsBsonDocument["$vectorSearch"].AsBsonDocument;
        BsonDocument search = pipelines["text"].AsBsonArray[0].AsBsonDocument["$search"].AsBsonDocument;
        Assert.Equal(
            BsonDocument.Parse("""{"tenant_id":{"$eq":"tenant-a"}}"""),
            vectorSearch["filter"].AsBsonDocument);
        Assert.Equal(
            BsonDocument.Parse("""{"equals":{"path":"tenant_id","value":"tenant-a"}}"""),
            search["compound"]["filter"].AsBsonArray[0].AsBsonDocument);
        // The server accepted the stage and both filters.
        Assert.Equal("chunk-1", Assert.Single(results).Id);
    }

    [Fact(Timeout = 90_000)]
    public async Task HybridSearchUsesConfiguredWeightsAndCandidateLimits()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        var options = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.HybridRrf,
            VectorWeight = 2.0,
            TextWeight = 0.5,
            VectorCandidateLimit = 25,
            TextCandidateLimit = 30,
            MaxResults = 7,
        };

        (_, IReadOnlyList<BsonDocument> stages) = await SearchRecordedAsync(options, Chunk("chunk-1"));

        BsonDocument rankFusion = stages[0]["$rankFusion"].AsBsonDocument;
        BsonDocument weights = rankFusion["combination"]["weights"].AsBsonDocument;
        Assert.Equal(2.0, weights["vector"].ToDouble());
        Assert.Equal(0.5, weights["text"].ToDouble());
        BsonDocument pipelines = rankFusion["input"]["pipelines"].AsBsonDocument;
        Assert.Equal(25, pipelines["vector"].AsBsonArray[0]["$vectorSearch"]["limit"].AsInt32);
        Assert.Equal(30, pipelines["text"].AsBsonArray[1]["$limit"].AsInt32);
        Assert.Equal(new BsonDocument("$limit", 7), stages[1]);
    }

    [Fact(Timeout = 90_000)]
    public async Task HybridSearchUsesAnExplicitNumCandidatesForTheVectorInput()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        // The other Hybrid tests run on the TopK-derived default; this one sets it, with a limit that it must cover.
        var options = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.HybridRrf,
            VectorCandidateLimit = 25,
            NumCandidates = 400,
        };

        (_, IReadOnlyList<BsonDocument> stages) = await SearchRecordedAsync(options, Chunk("chunk-1"));

        BsonDocument vectorSearch = stages[0]["$rankFusion"]["input"]["pipelines"]["vector"].AsBsonArray[0]["$vectorSearch"].AsBsonDocument;
        Assert.Equal(400, vectorSearch["numCandidates"].AsInt32);
        Assert.Equal(25, vectorSearch["limit"].AsInt32);
    }

    // Twenty candidates for each document the vector search hands to fusion, however many that is.
    [Theory(Timeout = 90_000)]
    [InlineData(null, 100, 2000)]
    [InlineData(25, 25, 500)]
    [InlineData(300, 300, 6000)]
    [InlineData(1000, 1000, 10000)]
    public async Task HybridSearchDerivesTheCandidatesFromTheVectorLimit(int? configured, int limit, int candidates)
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        var options = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.HybridRrf,
            VectorCandidateLimit = configured,
        };

        (_, IReadOnlyList<BsonDocument> stages) = await SearchRecordedAsync(options, Chunk("chunk-1"));

        BsonDocument vectorSearch = stages[0]["$rankFusion"]["input"]["pipelines"]["vector"].AsBsonArray[0]["$vectorSearch"].AsBsonDocument;
        Assert.Equal((limit, candidates), (vectorSearch["limit"].AsInt32, vectorSearch["numCandidates"].AsInt32));
    }

    [Fact(Timeout = 90_000)]
    public async Task HybridSearchDoesNotIncludeANarrowingProjectStage()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        (_, IReadOnlyList<BsonDocument> stages) = await SearchRecordedAsync(Options(), Chunk("chunk-1"));

        Assert.Equal(4, stages.Count);
        Assert.DoesNotContain(stages, stage => stage.Contains("$project"));
        Assert.Equal(new BsonDocument("$unset", "embedding"), stages[^1]);
    }

    [Fact(Timeout = 90_000)]
    public async Task HybridSearchCapturesTheFusedScoreAndPreservesTheRawDocument()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        BsonDocument stored = Chunk("chunk-1", "Example chunk with blue widgets.", QueryEmbedding, "tenant-a");
        stored["category"] = "docs";
        MongoDBRetrieverOptions options = Options();
        options.MetadataFieldNames = ["category"];

        (IReadOnlyList<MongoDBSearchResult> results, _) = await SearchRecordedAsync(options, stored);

        MongoDBSearchResult result = Assert.Single(results);
        // A real fused score: positive and finite (a reciprocal-rank-fusion sum, so well below 1 for one document).
        Assert.True(double.IsFinite(result.Score) && result.Score > 0, $"Unexpected score {result.Score}.");
        Assert.Equal("docs", result.RawDocument["category"].AsString);
        Assert.False(result.RawDocument.Contains("_ragScore"));
        stored.Remove("embedding");
        Assert.Equal(stored, result.RawDocument);
        Assert.Null(result.ScoreDetails);
    }

    [Fact(Timeout = 90_000)]
    public async Task HybridSearchIncludesScoreDetailsOnlyWhenRequested()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        MongoDBRetrieverOptions options = Options();
        options.IncludeScoreDetails = true;

        (IReadOnlyList<MongoDBSearchResult> results, IReadOnlyList<BsonDocument> stages) =
            await SearchRecordedAsync(options, Chunk("chunk-1"));

        MongoDBSearchResult result = Assert.Single(results);
        Assert.NotNull(result.ScoreDetails);
        Assert.NotEmpty(result.ScoreDetails!);
        Assert.False(result.RawDocument.Contains("_ragScoreDetails"));
        Assert.True(stages[0]["$rankFusion"]["scoreDetails"].AsBoolean);
    }

    // ---- Review Focus 2: the mandatory tenant filter, on real indexes.

    [Fact(Timeout = 90_000)]
    public async Task ATenantWithNoDocumentsGetsNothingWhileAnotherTenantsDocumentExists()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        await SeedAsync(Chunk("a-1", "tenant-a"));
        await ProvisionAsync(vector: true, search: true);
        MongoDBRetriever tenantA = CreateProvider(Options());
        MongoDBRetrieverOptions otherOptions = Options();
        otherOptions.MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-b");
        MongoDBRetriever tenantB = CreateProvider(otherOptions);

        // The control: tenant-a finds its document, so both indexes are queryable and the empty answer below is the filter's.
        await RAGSearchHelpers.EmptyProofAsync(
            tenantB, "blue widgets", "blue widgets", controlExpected: 1, Deadline, controlProvider: tenantA);
    }

    [Fact(Timeout = 90_000)]
    public async Task NeverReturnsTheOtherTenantsChunk()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        await SeedAsync(Chunk("b-1", "tenant-b"), Chunk("a-1", "tenant-a"));
        await ProvisionAsync(vector: true, search: true);
        MongoDBRetriever unfiltered = CreateProvider(Options(tenantFilter: false));
        MongoDBRetriever tenantA = CreateProvider(Options());

        // Without the filter both chunks match in both inputs: the filter alone excludes tenant-b's.
        IReadOnlyList<MongoDBSearchResult> all =
            await RAGSearchHelpers.SearchUntilCountAsync(unfiltered, "blue widgets", 2, Deadline);
        Assert.Equal(["a-1", "b-1"], all.Select(result => result.Id).Order());

        IReadOnlyList<MongoDBSearchResult> results = await tenantA.SearchAsync("blue widgets");

        Assert.Equal("a-1", Assert.Single(results).Id);
    }
}
