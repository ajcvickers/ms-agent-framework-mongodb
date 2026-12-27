using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>The provider's one setup and validation call, whatever it searches with: its options say which indexes.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag")]
[FreshDatabase("Its tests create search indexes.")]
public sealed class MongoDBRetrieverIndexSetupRealServerTests : RAGRealServerTestBase
{
    private const string VectorIndex = "agent_framework_rag_vector";
    private const string SearchIndex = "agent_framework_rag_search";

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(MongoDBSearchMode.VectorAnn, new[] { VectorIndex })]
    [InlineData(MongoDBSearchMode.VectorEnn, new[] { VectorIndex })]
    [InlineData(MongoDBSearchMode.FullText, new[] { SearchIndex })]
    [InlineData(MongoDBSearchMode.HybridRrf, new[] { SearchIndex, VectorIndex })]
    public async Task SetupCreatesWhatTheSearchModeNeedsAndTheFilterWorks(MongoDBSearchMode mode, string[] expected)
    {
        if (mode == MongoDBSearchMode.HybridRrf)
        {
            await TestServerVersion.SkipWithoutRankFusionAsync();
        }

        await SeedAsync(
            RAGChunkDocuments.Chunk("mine", "tenant-a"), RAGChunkDocuments.Chunk("theirs", "tenant-b"));
        MongoDBRetriever provider = Provider(new()
        {
            SearchMode = mode,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        });

        MongoDBIndexMissingException missing =
            await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => provider.ValidateIndexesAsync(Token));
        Assert.Contains("EnsureIndexesAsync", missing.Message, StringComparison.Ordinal);
        await provider.EnsureIndexesAsync(cancellationToken: Token);
        await provider.ValidateIndexesAsync(Token);

        Assert.Equal(expected, await IndexNamesAsync());
        IReadOnlyList<MongoDBSearchResult> results =
            await RAGSearchHelpers.SearchUntilCountAsync(provider, "widgets", 1, Deadline);
        Assert.Equal("mine", Assert.Single(results).Id);
    }

    [Theory]
    [InlineData(MongoDBSearchMode.VectorAnn)]
    [InlineData(MongoDBSearchMode.FullText)]
    [InlineData(MongoDBSearchMode.HybridRrf)]
    public async Task AGuidFilterWorks(MongoDBSearchMode mode)
    {
        if (mode == MongoDBSearchMode.HybridRrf)
        {
            await TestServerVersion.SkipWithoutRankFusionAsync();
        }

        Guid mine = Guid.NewGuid();
        BsonDocument Owned(string id, Guid owner)
        {
            BsonDocument chunk = RAGChunkDocuments.Chunk(id, "tenant-a");
            chunk["owner"] = new BsonBinaryData(owner, GuidRepresentation.Standard);
            return chunk;
        }

        await SeedAsync(Owned("mine", mine), Owned("theirs", Guid.NewGuid()));
        MongoDBRetriever provider = Provider(new() { SearchMode = mode, MandatoryFilter = MongoDBSearchFilter.Equal("owner", mine) });

        await provider.EnsureIndexesAsync(cancellationToken: Token);
        await provider.ValidateIndexesAsync(Token);

        IReadOnlyList<MongoDBSearchResult> results =
            await RAGSearchHelpers.SearchUntilCountAsync(provider, "widgets", 1, Deadline);
        Assert.Equal("mine", Assert.Single(results).Id);
    }

    [Fact]
    public async Task ASimilarityThatIsSetIsCreatedAndRequired()
    {
        await Provider(new() { Similarity = MongoDBVectorSimilarity.DotProduct }).EnsureIndexesAsync(cancellationToken: Token);

        BsonDocument definition = (await IndexAsync(VectorIndex))["latestDefinition"].AsBsonDocument;
        Assert.Equal("dotProduct", definition["fields"].AsBsonArray[0]["similarity"].AsString);
        // Unset, any similarity will do.
        await Provider(new()).ValidateIndexesAsync(Token);
        MongoDBIndexMismatchException mismatch = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => Provider(new() { Similarity = MongoDBVectorSimilarity.Euclidean }).ValidateIndexesAsync(Token));
        Assert.Contains("similarity", mismatch.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(MongoDBSearchMode.FullText)]
    [InlineData(MongoDBSearchMode.HybridRrf)]
    public async Task ASearchAnalyzerFindsOtherFormsOfAWord(MongoDBSearchMode mode)
    {
        if (mode == MongoDBSearchMode.HybridRrf)
        {
            await TestServerVersion.SkipWithoutRankFusionAsync();
        }

        // The other chunk's vector is the query's, so only a full-text match can put the wheel first.
        await SeedAsync(
            RAGChunkDocuments.Chunk("wheel", "A wheel is guaranteed", [0.9f, 0.1f, 0.1f], "tenant-a"),
            RAGChunkDocuments.Chunk("other"));
        MongoDBRetriever provider =
            Provider(new() { SearchMode = mode, SearchAnalyzer = "lucene.english", MaxResults = 1 });

        await provider.EnsureIndexesAsync(cancellationToken: Token);
        await provider.ValidateIndexesAsync(Token);

        IReadOnlyList<MongoDBSearchResult> results =
            await RAGSearchHelpers.SearchUntilCountAsync(provider, "guarantees for wheels", 1, Deadline);
        Assert.Equal("wheel", Assert.Single(results).Id);
    }

    [Fact]
    public async Task AnAnalyzerThatIsSetIsRequiredAndUnsetAnyWillDo()
    {
        MongoDBRetriever english =
            Provider(new() { SearchMode = MongoDBSearchMode.FullText, SearchAnalyzer = "lucene.english" });
        await english.EnsureIndexesAsync(cancellationToken: Token);

        await Provider(new() { SearchMode = MongoDBSearchMode.FullText }).ValidateIndexesAsync(Token);
        MongoDBIndexMismatchException mismatch = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => Provider(new() { SearchMode = MongoDBSearchMode.FullText, SearchAnalyzer = "lucene.german" })
                .ValidateIndexesAsync(Token));
        Assert.Contains("lucene.german", mismatch.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidationWithRerankingAlsoChecksTheServerVersion()
    {
        await Provider(new()).EnsureIndexesAsync(cancellationToken: Token);
        var injector = FaultInjector.Over(Collection);
        // Atlas Local latest reports 9.x, so the below-9 gate needs a replaced version.
        injector.ReplaceResult<BsonDocument>("Database.RunCommandAsync", 1, _ => new BsonDocument("version", "8.3.2"));
        MongoDBRetriever provider = CreateProvider(new() { EnableReranking = true }, collection: injector.Collection);

        MongoDBCapabilityException incapable =
            await Assert.ThrowsAsync<MongoDBCapabilityException>(() => provider.ValidateIndexesAsync(Token));

        Assert.Contains("9.0+", incapable.Message, StringComparison.Ordinal);
    }

    private MongoDBRetriever Provider(MongoDBRetrieverOptions options) => CreateProvider(options);

    private async Task<BsonDocument> IndexAsync(string name) =>
        Assert.Single(await IndexesAsync(), index => index["name"] == name);

    private async Task<List<BsonDocument>> IndexesAsync() =>
        await (await Collection.SearchIndexes.ListAsync(cancellationToken: Token)).ToListAsync(Token);

    private async Task<string[]> IndexNamesAsync() =>
        [.. (await IndexesAsync()).Select(index => index["name"].AsString).Order(StringComparer.Ordinal)];
}
