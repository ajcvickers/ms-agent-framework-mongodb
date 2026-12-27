using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using static MongoDB.AgentFramework.Tests.RAG.RAGChunkDocuments;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Full-text retrieval through <see cref="MongoDBRetriever"/> against a real Atlas Local Search index. Pipeline shape is
/// read from the <c>aggregate</c> command on the wire.
/// </summary>
/// <remarks>
/// Differences from the hand-written double these tests used before: the score is the real <c>searchScore</c> (a positive,
/// finite number that depends on the index statistics), not a canned 4.2; <c>RawDocument</c> is the stored document without its vector
/// including its embedding, minus the score alias; the default search index maps <c>tenant_id</c> as a token because the
/// mandatory filter uses it; and the first searches after the index is queryable can be empty, so results are read with
/// <see cref="RAGSearchHelpers.SearchUntilCountAsync"/>.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag-search")]
[FreshDatabase("Its tests create and wait for a search index, or check the search without one.")]
public sealed class MongoDBRetrieverFullTextSearchTests : RAGRealServerTestBase
{
    private const string Aggregate = "AggregateAsync";
    private const string CreateIndex = "SearchIndexes.CreateOneAsync";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static MongoDBRetrieverOptions Options(bool tenantFilter = true) =>
        new()
        {
            SearchMode = MongoDBSearchMode.FullText,
            MandatoryFilter = tenantFilter ? MongoDBSearchFilter.Equal("tenant_id", "tenant-a") : null,
        };

    /// <summary>
    /// Seeds <paramref name="chunks"/>, provisions the search index (<paramref name="definition"/>, or the default one),
    /// and searches (polled to one settled result per chunk) through a provider over a recording client.
    /// </summary>
    private async Task<(IReadOnlyList<MongoDBSearchResult> Results, IReadOnlyList<BsonDocument> Stages)> SearchRecordedAsync(
        MongoDBRetrieverOptions options,
        MongoDBSearchIndexDefinition? definition,
        params BsonDocument[] chunks)
    {
        await SeedAsync(chunks);
        await ProvisionAsync(null, definition ?? SearchDefinition());
        var recorder = new CommandRecorder();
        IMongoCollection<BsonDocument> recorded = await RecordedCollectionAsync(recorder);
        MongoDBRetriever provider = CreateFullTextProvider(options, recorded);

        IReadOnlyList<MongoDBSearchResult> results =
            await RAGSearchHelpers.SearchUntilCountAsync(provider, "blue widgets", chunks.Length, Deadline);

        return (results, RAGSearchHelpers.AggregateStages(recorder));
    }

    [Fact(Timeout = 60_000)]
    public async Task FullTextSearchBuildsASearchStageWithTheConfiguredIndexAndTextFields()
    {
        BsonDocument stored = Chunk("chunk-1");
        stored["title"] = "blue widgets";
        stored["body"] = "widgets in blue";
        var options = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.FullText,
            SearchIndexName = "search_index",
            SearchTextFieldNames = ["title", "body"],
            MaxResults = 4,
        };

        (_, IReadOnlyList<BsonDocument> stages) = await SearchRecordedAsync(
            options, new MongoDBSearchIndexDefinition("search_index", ["title", "body"]), stored);

        BsonDocument search = stages[0]["$search"].AsBsonDocument;
        Assert.Equal("search_index", search["index"].AsString);
        BsonDocument textClause = search["compound"]["must"].AsBsonArray[0].AsBsonDocument["text"].AsBsonDocument;
        Assert.Equal("blue widgets", textClause["query"].AsString);
        Assert.Equal(new BsonArray(["title", "body"]), textClause["path"].AsBsonArray);
        Assert.Equal(new BsonDocument("$limit", 4), stages[1]);
    }

    [Fact(Timeout = 60_000)]
    public async Task FullTextSearchPlacesTheMandatoryFilterInsideCompoundFilter()
    {
        (IReadOnlyList<MongoDBSearchResult> results, IReadOnlyList<BsonDocument> stages) =
            await SearchRecordedAsync(Options(), null, Chunk("chunk-1"));

        BsonArray filter = stages[0]["$search"]["compound"]["filter"].AsBsonArray;
        Assert.Equal(
            BsonDocument.Parse("""{"equals":{"path":"tenant_id","value":"tenant-a"}}"""),
            filter[0].AsBsonDocument);
        // The server accepted the filter and applied it.
        Assert.Equal("chunk-1", Assert.Single(results).Id);
    }

    [Fact(Timeout = 60_000)]
    public async Task FullTextSearchDoesNotIncludeANarrowingProjectStage()
    {
        (_, IReadOnlyList<BsonDocument> stages) = await SearchRecordedAsync(Options(), null, Chunk("chunk-1"));

        // $search, the $match of the mandatory filter, $limit, the score and the vector's $unset.
        Assert.Equal(5, stages.Count);
        Assert.Equal(BsonDocument.Parse("""{"$match":{"tenant_id":{"$eq":"tenant-a"}}}"""), stages[1]);
        Assert.DoesNotContain(stages, stage => stage.Contains("$project"));
        Assert.Equal(new BsonDocument("$unset", "embedding"), stages[^1]);
    }

    [Fact(Timeout = 60_000)]
    public async Task FullTextSearchDoesNotRequireOrInvokeAnEmbeddingGeneratorEvenWhenOneIsConfigured()
    {
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(null, SearchDefinition());
        var embeddings = new RecordingEmbeddingGenerator();
        // Uses the vector-family constructor (which still accepts an embedding generator) with FullText mode, to
        // prove EmbedAsync is never invoked for this mode regardless of which constructor family was used.
        MongoDBRetriever provider = CreateProvider(Options(), embeddings);

        IReadOnlyList<MongoDBSearchResult> results =
            await RAGSearchHelpers.SearchUntilCountAsync(provider, "blue widgets", 1, Deadline);

        // The search really ran against the real index, and the generator was never called.
        Assert.Equal("chunk-1", Assert.Single(results).Id);
        Assert.Empty(embeddings.Calls);
    }

    [Fact(Timeout = 60_000)]
    public async Task FullTextSearchUsesTheNativeSearchScoreAndPreservesTheRawDocument()
    {
        BsonDocument stored = Chunk("chunk-1", "Example chunk with blue widgets.", QueryEmbedding, "tenant-a");
        stored["category"] = "docs";
        MongoDBRetrieverOptions options = Options();
        options.MetadataFieldNames = ["category"];

        (IReadOnlyList<MongoDBSearchResult> results, _) = await SearchRecordedAsync(options, null, stored);

        MongoDBSearchResult result = Assert.Single(results);
        // A real searchScore: positive and finite, and not a canned number.
        Assert.True(double.IsFinite(result.Score) && result.Score > 0, $"Unexpected score {result.Score}.");
        Assert.Equal("docs", result.RawDocument["category"].AsString);
        Assert.False(result.RawDocument.Contains("_ragScore"));
        stored.Remove("embedding");
        Assert.Equal(stored, result.RawDocument);
    }

    [Fact(Timeout = 60_000)]
    public async Task ANestedVectorFieldIsLeftOutAndItsNeighboursStay()
    {
        BsonDocument stored = Chunk("chunk-1", "Example chunk with blue widgets.", QueryEmbedding, "tenant-a");
        stored.Remove("embedding");
        stored["chunk"] = new BsonDocument { { "vector", new BsonArray { 1.0, 0.0 } }, { "page", 4 } };
        MongoDBRetrieverOptions options = Options();
        options.VectorFieldName = "chunk.vector";
        options.MetadataFieldNames = ["chunk"];

        (IReadOnlyList<MongoDBSearchResult> results, _) = await SearchRecordedAsync(options, null, stored);

        MongoDBSearchResult result = Assert.Single(results);
        var expected = new BsonDocument("page", 4);
        Assert.Equal(expected, result.RawDocument["chunk"].AsBsonDocument);
        Assert.Equal(expected, result.Metadata["chunk"].AsBsonDocument);
    }

    [Fact(Timeout = 60_000)]
    public async Task AVectorFieldTheResultIsAskedForIsKept()
    {
        BsonDocument stored = Chunk("chunk-1", "Example chunk with blue widgets.", QueryEmbedding, "tenant-a");
        MongoDBRetrieverOptions options = Options();
        options.MetadataFieldNames = ["embedding"];

        (IReadOnlyList<MongoDBSearchResult> results, _) = await SearchRecordedAsync(options, null, stored);

        Assert.Equal(stored, Assert.Single(results).RawDocument);
    }

    // ---- Read-only with respect to index management (Review Focus 1).

    [Fact(Timeout = 60_000)]
    public async Task SearchNeverCreatesAnIndex()
    {
        // Retrieval is read-only with respect to index management: only an explicit setup call
        // creates indexes.
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(null, SearchDefinition());
        List<BsonDocument> before = await RAGSearchHelpers.ListIndexesAsync(Collection);
        var injector = FaultInjector.Over(Collection);
        MongoDBRetriever provider = CreateFullTextProvider(Options(), injector.Collection);

        await RAGSearchHelpers.SearchUntilCountAsync(provider, "blue widgets", 1, Deadline);

        Assert.NotEmpty(injector.Calls);
        Assert.All(injector.Calls, call => Assert.Equal(Aggregate, call));
        Assert.Equal(0, injector.CallCount(CreateIndex));
        Assert.Equal(
            before.Select(index => index["name"].AsString),
            (await RAGSearchHelpers.ListIndexesAsync(Collection)).Select(index => index["name"].AsString));
    }

    [Fact(Timeout = 60_000)]
    public async Task SearchWithNoIndexReturnsAnEmptyListAndDoesNotCreateTheIndex()
    {
        // Review Focus 1. A real server answers a search on a missing index with no documents and no error, and the
        // provider must not "helpfully" create the index. The collection holds a matching document.
        await SeedAsync(Chunk("chunk-1"));
        var injector = FaultInjector.Over(Collection);
        MongoDBRetriever provider = CreateFullTextProvider(Options(), injector.Collection);

        IReadOnlyList<MongoDBSearchResult> results = await provider.SearchAsync("blue widgets");

        Assert.Empty(results);
        Assert.Equal(1, injector.CallCount(Aggregate));
        Assert.Equal(0, injector.CallCount(CreateIndex));
        Assert.Empty(await RAGSearchHelpers.ListIndexesAsync(Collection));
    }

    // ---- Review Focus 2: the mandatory tenant filter, on a real index.

    [Fact(Timeout = 60_000)]
    public async Task ATenantWithNoDocumentsGetsNothingWhileAnotherTenantsDocumentExists()
    {
        await SeedAsync(Chunk("a-1", "tenant-a"));
        await ProvisionAsync(null, SearchDefinition());
        MongoDBRetriever tenantA = CreateFullTextProvider(Options());
        MongoDBRetrieverOptions otherOptions = Options();
        otherOptions.MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-b");
        MongoDBRetriever tenantB = CreateFullTextProvider(otherOptions);

        // The control: tenant-a finds its document, so the index is queryable and the empty answer below is the filter's.
        await RAGSearchHelpers.EmptyProofAsync(
            tenantB, "blue widgets", "blue widgets", controlExpected: 1, Deadline, controlProvider: tenantA);
    }

    [Fact(Timeout = 60_000)]
    public async Task NeverReturnsTheOtherTenantsChunk()
    {
        await SeedAsync(Chunk("b-1", "tenant-b"), Chunk("a-1", "tenant-a"));
        await ProvisionAsync(null, SearchDefinition());
        MongoDBRetriever unfiltered = CreateFullTextProvider(Options(tenantFilter: false));
        MongoDBRetriever tenantA = CreateFullTextProvider(Options());

        // Without the filter both chunks match: the filter alone excludes tenant-b's.
        IReadOnlyList<MongoDBSearchResult> all =
            await RAGSearchHelpers.SearchUntilCountAsync(unfiltered, "blue widgets", 2, Deadline);
        Assert.Equal(["a-1", "b-1"], all.Select(result => result.Id).Order());

        IReadOnlyList<MongoDBSearchResult> results = await tenantA.SearchAsync("blue widgets");

        Assert.Equal("a-1", Assert.Single(results).Id);
    }
}
