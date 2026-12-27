using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Asserts the language-neutral contract that a configured <see cref="MongoDBRetrieverOptions.MandatoryFilter"/>
/// is completely translated and placed inside the active <c>$vectorSearch</c> stage for both ANN and ENN modes, and
/// inside the active <c>$search</c> <c>compound.filter</c> array for <see cref="MongoDBSearchMode.FullText"/>.
/// There is no Python RAG implementation yet to share a cross-language JSON fixture with (unlike Memory's
/// <c>scope-filters.json</c>); this test instead exercises the full filter AST end-to-end through the real
/// retrieval pipeline, complementing the unit-level <c>RAGFilterTranslator</c> tests from the contracts slice.
/// </summary>
/// <remarks>
/// Runs against real Atlas Local indexes that map every filter field (so the server executes the filter, not just
/// accepts it); the filter is read from the <c>aggregate</c> command on the wire. Differences from the hand-written double:
/// a stored document that matches the filter is seeded, and each test waits for the server to return it, so a filter the
/// server could not run would fail the test rather than only look right.
/// </remarks>
[Trait("Category", "Integration")]
[FreshDatabase("Its tests create and wait for the indexes that map every filter field.")]
public sealed class MongoDBRetrieverContractTests : RAGRealServerTestBase
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static MongoDBSearchFilter ContractFilter() =>
        MongoDBSearchFilter.And(
            MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
            MongoDBSearchFilter.Or(
                MongoDBSearchFilter.In("category", ["docs", "faq"]),
                MongoDBSearchFilter.Range("published_at", minimum: 0, maximum: null)));

    private static BsonDocument MatchingChunk()
    {
        BsonDocument chunk = RAGChunkDocuments.Chunk("chunk-1");
        chunk["category"] = "docs";
        chunk["published_at"] = 5;
        return chunk;
    }

    /// <summary>
    /// Seeds one chunk matching <see cref="ContractFilter"/>, provisions the requested real indexes (each mapping the
    /// filter's fields), and searches until the chunk comes back; returns the aggregate stages the wire saw.
    /// </summary>
    private async Task<IReadOnlyList<BsonDocument>> SearchRecordedAsync(MongoDBSearchMode mode)
    {
        MongoDBSearchFilter filter = ContractFilter();
        await SeedAsync(MatchingChunk());
        bool vector = mode != MongoDBSearchMode.FullText;
        bool search = mode is MongoDBSearchMode.FullText or MongoDBSearchMode.HybridRrf;
        await ProvisionAsync(
            vector
                ? new MongoDBVectorSearchIndexDefinition(
                    "agent_framework_rag_vector",
                    "embedding",
                    vectorDimensions: Dimensions,
                    similarity: "cosine",
                    filterFieldPaths: ["tenant_id", "category", "published_at"])
                : null,
            search ? new MongoDBSearchIndexDefinition("agent_framework_rag_search", ["text"], filter) : null);
        var recorder = new CommandRecorder();
        IMongoCollection<BsonDocument> recorded = await RecordedCollectionAsync(recorder);
        var options = new MongoDBRetrieverOptions { SearchMode = mode, MandatoryFilter = filter };
        MongoDBRetriever provider = mode == MongoDBSearchMode.FullText
            ? CreateFullTextProvider(options, recorded)
            : CreateProvider(options, collection: recorded);

        IReadOnlyList<MongoDBSearchResult> results =
            await RAGSearchHelpers.SearchUntilCountAsync(provider, "contract query blue widgets", 1, Deadline);

        Assert.Equal("chunk-1", Assert.Single(results).Id);
        return RAGSearchHelpers.AggregateStages(recorder);
    }

    private static BsonDocument ExpectedVectorFilter() => BsonDocument.Parse("""
        {
            "$and": [
                { "tenant_id": { "$eq": "tenant-a" } },
                {
                    "$or": [
                        { "category": { "$in": ["docs", "faq"] } },
                        { "published_at": { "$gte": 0.0 } }
                    ]
                }
            ]
        }
        """);

    private static BsonArray ExpectedSearchFilter() => BsonDocument.Parse("""
        {
            "filter": [
                { "equals": { "path": "tenant_id", "value": "tenant-a" } },
                {
                    "compound": {
                        "should": [
                            { "in": { "path": "category", "value": ["docs", "faq"] } },
                            { "range": { "path": "published_at", "gte": 0.0 } }
                        ],
                        "minimumShouldMatch": 1
                    }
                }
            ]
        }
        """)["filter"].AsBsonArray;

    [Theory(Timeout = 90_000)]
    [InlineData(MongoDBSearchMode.VectorAnn)]
    [InlineData(MongoDBSearchMode.VectorEnn)]
    [Trait("Category", "integration-rag")]
    public async Task MandatoryFilterIsCompletelyTranslatedInsideTheVectorSearchStage(MongoDBSearchMode mode)
    {
        IReadOnlyList<BsonDocument> stages = await SearchRecordedAsync(mode);

        BsonDocument actual = stages[0]["$vectorSearch"]["filter"].AsBsonDocument;
        Assert.Equal(ExpectedVectorFilter(), actual);
    }

    [Fact(Timeout = 90_000)]
    [Trait("Category", "integration-rag-search")]
    public async Task MandatoryFilterIsCompletelyTranslatedInsideTheSearchCompoundFilter()
    {
        IReadOnlyList<BsonDocument> stages = await SearchRecordedAsync(MongoDBSearchMode.FullText);

        BsonArray actual = stages[0]["$search"]["compound"]["filter"].AsBsonArray;
        Assert.Equal(ExpectedSearchFilter(), actual);
    }

    [Fact(Timeout = 90_000)]
    [Trait("Category", "integration-rag-hybrid")]
    public async Task MandatoryFilterIsCompletelyAndIndependentlyTranslatedIntoBothHybridInputBranches()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        IReadOnlyList<BsonDocument> stages = await SearchRecordedAsync(MongoDBSearchMode.HybridRrf);

        BsonDocument rankFusion = stages[0]["$rankFusion"].AsBsonDocument;
        BsonDocument pipelines = rankFusion["input"]["pipelines"].AsBsonDocument;
        BsonDocument vectorFilterActual =
            pipelines["vector"].AsBsonArray[0]["$vectorSearch"]["filter"].AsBsonDocument;
        BsonArray searchFilterActual =
            pipelines["text"].AsBsonArray[0]["$search"]["compound"]["filter"].AsBsonArray;

        Assert.Equal(ExpectedVectorFilter(), vectorFilterActual);
        Assert.Equal(ExpectedSearchFilter(), searchFilterActual);
    }
}
