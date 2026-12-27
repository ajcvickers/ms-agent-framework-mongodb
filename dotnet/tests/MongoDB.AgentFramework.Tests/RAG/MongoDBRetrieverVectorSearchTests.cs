using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using static MongoDB.AgentFramework.Tests.RAG.RAGChunkDocuments;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Vector (ANN and ENN) retrieval through <see cref="MongoDBRetriever"/> against a real Atlas Local vector index.
/// Pipeline shape is read from the <c>aggregate</c> command on the wire; mapping errors come from real stored documents.
/// </summary>
/// <remarks>
/// Differences from the hand-written double these tests used before: the score is the real cosine score (1.0 for a
/// stored vector equal to the query vector), not a canned number; <c>RawDocument</c> is the stored document
/// without the embedding and without the score alias; a missing id or text is a stored document that lacks the field (the
/// id field is pointed at a non-<c>_id</c> field because every stored document has an <c>_id</c>); and the first
/// searches after the index is queryable can be empty, so results are read with
/// <see cref="RAGSearchHelpers.SearchUntilCountAsync"/>.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag")]
[FreshDatabase("Its tests create and wait for a vector search index.")]
public sealed class MongoDBRetrieverVectorSearchTests : RAGRealServerTestBase
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static MongoDBRetrieverOptions Options(
        MongoDBSearchMode mode = MongoDBSearchMode.VectorAnn,
        bool tenantFilter = true) =>
        new()
        {
            SearchMode = mode,
            MandatoryFilter = tenantFilter ? MongoDBSearchFilter.Equal("tenant_id", "tenant-a") : null,
        };

    /// <summary>
    /// Seeds <paramref name="chunks"/>, provisions the vector index, and searches (polled to one settled result) through
    /// a provider over a recording client; returns what the wire saw.
    /// </summary>
    private async Task<(IReadOnlyList<MongoDBSearchResult> Results, IReadOnlyList<BsonDocument> Stages)> SearchRecordedAsync(
        MongoDBRetrieverOptions options,
        params BsonDocument[] chunks)
    {
        await SeedAsync(chunks);
        await ProvisionAsync(vector: true, search: false);
        var recorder = new CommandRecorder();
        IMongoCollection<BsonDocument> recorded = await RecordedCollectionAsync(recorder);
        MongoDBRetriever provider = CreateProvider(options, collection: recorded);

        IReadOnlyList<MongoDBSearchResult> results =
            await RAGSearchHelpers.SearchUntilCountAsync(provider, "blue widgets", chunks.Length, Deadline);

        return (results, RAGSearchHelpers.AggregateStages(recorder));
    }

    [Theory(Timeout = 60_000)]
    [InlineData(false, "numCandidates")]
    [InlineData(true, "exact")]
    public async Task SearchPlacesMandatoryFilterInsideTheVectorSearchStage(bool exact, string option)
    {
        BsonDocument stored = Chunk("chunk-1", "Example chunk.", QueryEmbedding, "tenant-a");
        stored["source"] = new BsonDocument { { "name", "Doc" }, { "url", "https://example.test" } };
        stored["category"] = "docs";
        MongoDBRetrieverOptions options = Options(exact ? MongoDBSearchMode.VectorEnn : MongoDBSearchMode.VectorAnn);
        options.MetadataFieldNames = ["category"];

        (IReadOnlyList<MongoDBSearchResult> results, IReadOnlyList<BsonDocument> stages) =
            await SearchRecordedAsync(options, stored);

        BsonDocument vectorSearch = stages[0]["$vectorSearch"].AsBsonDocument;
        Assert.True(vectorSearch.Contains(option));
        Assert.Equal(
            BsonDocument.Parse("""{"tenant_id":{"$eq":"tenant-a"}}"""),
            vectorSearch["filter"].AsBsonDocument);
        MongoDBSearchResult result = Assert.Single(results);
        Assert.Equal("chunk-1", result.Id);
        Assert.Equal("Example chunk.", result.Text);
        // A real cosine score: the stored vector equals the query vector, and the server maps cosine to (0, 1].
        Assert.InRange(result.Score, 0.99, 1.0);
        Assert.Equal("Doc", result.SourceName);
        Assert.Equal("https://example.test", result.SourceUrl);
        Assert.Equal("docs", result.Metadata["category"].AsString);
        // Every stored field but the vector survives mapping, not just the configured field mappings, and the internal
        // reserved score alias never leaks into it.
        Assert.False(result.RawDocument.Contains("_ragScore"));
        stored.Remove("embedding");
        Assert.Equal(stored, result.RawDocument);
    }

    [Fact(Timeout = 60_000)]
    public async Task PipelineDoesNotIncludeANarrowingProjectStage()
    {
        (_, IReadOnlyList<BsonDocument> stages) = await SearchRecordedAsync(Options(), Chunk("chunk-1"));

        Assert.Equal(3, stages.Count);
        Assert.DoesNotContain(stages, stage => stage.Contains("$project"));
        Assert.Equal(new BsonDocument("$unset", "embedding"), stages[^1]);
    }

    [Fact(Timeout = 60_000)]
    public async Task AnnStageOmitsExactAndUsesNumCandidates()
    {
        MongoDBRetrieverOptions options = Options(MongoDBSearchMode.VectorAnn);
        options.MaxResults = 5;
        options.NumCandidates = 150;

        (_, IReadOnlyList<BsonDocument> stages) = await SearchRecordedAsync(options, Chunk("chunk-1"));

        BsonDocument vectorSearch = stages[0]["$vectorSearch"].AsBsonDocument;
        Assert.Equal(150, vectorSearch["numCandidates"].AsInt32);
        Assert.Equal(5, vectorSearch["limit"].AsInt32);
        Assert.False(vectorSearch.Contains("exact"));
    }

    [Theory(Timeout = 60_000)]
    [InlineData(2, 100)]
    [InlineData(10, 200)]
    public async Task AnnStageDerivesTheCandidatesFromTopK(int topK, int expected)
    {
        MongoDBRetrieverOptions options = Options(MongoDBSearchMode.VectorAnn);
        options.MaxResults = topK;

        (_, IReadOnlyList<BsonDocument> stages) = await SearchRecordedAsync(options, Chunk("chunk-1"));

        Assert.Equal(expected, stages[0]["$vectorSearch"]["numCandidates"].AsInt32);
    }

    [Fact(Timeout = 60_000)]
    public async Task EnnStageOmitsNumCandidatesAndSetsExactTrue()
    {
        (_, IReadOnlyList<BsonDocument> stages) =
            await SearchRecordedAsync(Options(MongoDBSearchMode.VectorEnn), Chunk("chunk-1"));

        BsonDocument vectorSearch = stages[0]["$vectorSearch"].AsBsonDocument;
        Assert.True(vectorSearch["exact"].AsBoolean);
        Assert.False(vectorSearch.Contains("numCandidates"));
    }

    // ---- Mapping: real stored documents that lack a required field. The search finds them (the index has caught up
    // once a search throws), so the error is the provider's mapping, not an empty result.

    [Fact(Timeout = 60_000)]
    public async Task MissingRequiredIdFieldIsAMappingError()
    {
        // Every stored document has an _id, so the id field is pointed at one the stored document lacks.
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: false);
        MongoDBRetrieverOptions options = Options();
        options.IdFieldName = "chunk_id";
        MongoDBRetriever provider = CreateProvider(options);

        await RAGSearchHelpers.SearchUntilThrowsAsync<MongoDBMappingException>(provider, "blue widgets", Deadline);
    }

    [Fact(Timeout = 60_000)]
    public async Task MissingRequiredTextFieldIsAMappingError()
    {
        BsonDocument noText = Chunk("chunk-1");
        noText.Remove("text");
        await SeedAsync(noText);
        await ProvisionAsync(vector: true, search: false);
        MongoDBRetriever provider = CreateProvider(Options());

        await RAGSearchHelpers.SearchUntilThrowsAsync<MongoDBMappingException>(provider, "blue widgets", Deadline);
    }

    [Fact(Timeout = 60_000)]
    public async Task MissingOptionalFieldsProduceNullRatherThanFailing()
    {
        (IReadOnlyList<MongoDBSearchResult> results, _) = await SearchRecordedAsync(Options(), Chunk("chunk-1"));

        MongoDBSearchResult result = Assert.Single(results);
        Assert.Null(result.SourceName);
        Assert.Null(result.SourceUrl);
        Assert.Empty(result.Metadata);
    }

    // ---- Review Focus 2: the mandatory tenant filter, on a real index.

    [Theory(Timeout = 60_000)]
    [InlineData(MongoDBSearchMode.VectorAnn)]
    [InlineData(MongoDBSearchMode.VectorEnn)]
    public async Task ATenantWithNoDocumentsGetsNothingWhileAnotherTenantsDocumentExists(MongoDBSearchMode mode)
    {
        await SeedAsync(Chunk("a-1", "tenant-a"));
        await ProvisionAsync(vector: true, search: false);
        MongoDBRetriever tenantA = CreateProvider(Options(mode));
        MongoDBRetrieverOptions otherOptions = Options(mode);
        otherOptions.MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-b");
        MongoDBRetriever tenantB = CreateProvider(otherOptions);

        // The control: tenant-a finds its document, so the index is queryable and the empty answer below is the filter's.
        await RAGSearchHelpers.EmptyProofAsync(
            tenantB, "blue widgets", "blue widgets", controlExpected: 1, Deadline, controlProvider: tenantA);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(MongoDBSearchMode.VectorAnn)]
    [InlineData(MongoDBSearchMode.VectorEnn)]
    public async Task NeverReturnsTheOtherTenantsChunkEvenWhenItIsTheNearestVector(MongoDBSearchMode mode)
    {
        // tenant-b's chunk equals the query vector (the nearest possible); tenant-a's is farther.
        await SeedAsync(
            Chunk("b-near", "tenant-b"),
            Chunk("a-far", "blue widgets", [0.9f, 0.1f, 0.0f], "tenant-a"));
        await ProvisionAsync(vector: true, search: false);
        MongoDBRetriever unfiltered = CreateProvider(Options(mode, tenantFilter: false));
        MongoDBRetriever tenantA = CreateProvider(Options(mode));

        // Without the filter both chunks are searchable and tenant-b's comes first: the filter alone excludes it.
        IReadOnlyList<MongoDBSearchResult> all =
            await RAGSearchHelpers.SearchUntilCountAsync(unfiltered, "blue widgets", 2, Deadline);
        Assert.Equal(["b-near", "a-far"], all.Select(result => result.Id));

        IReadOnlyList<MongoDBSearchResult> results = await tenantA.SearchAsync("blue widgets");

        Assert.Equal("a-far", Assert.Single(results).Id);
    }
}
