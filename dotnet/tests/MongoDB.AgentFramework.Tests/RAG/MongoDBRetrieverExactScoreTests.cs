using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using static MongoDB.AgentFramework.Tests.RAG.RAGChunkDocuments;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// The provider's <c>Score</c> is the server's <c>_ragScore</c>, unchanged. Each test records the pipeline the provider
/// sent, replays exactly that pipeline against the same collection, and asserts every result's score equals the replayed
/// document's score bit for bit, in the same order. A rounded, scaled or otherwise altered score cannot pass, which a
/// range assertion would let through.
/// </summary>
[FreshDatabase("Its tests each create and wait for a vector index, a search index or both.")]
public sealed class MongoDBRetrieverExactScoreTests : RAGRealServerTestBase
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static BsonDocument[] TwoChunks()
    {
        // Two chunks that differ from the query vector (and, for text, in their text) so the scores differ and are not 1.
        BsonDocument first = Chunk("chunk-1", "blue widgets ship fast", [0.1f, 0.3f, 0.2f], "tenant-a");
        BsonDocument second = Chunk("chunk-2", "blue gadgets", [0.9f, 0.1f, 0.4f], "tenant-a");
        return [first, second];
    }

    private async Task AssertScoresEqualAReplayOfTheWirePipelineAsync(
        MongoDBRetriever provider,
        CommandRecorder recorder,
        IMongoCollection<BsonDocument> unrecorded,
        string query,
        int expectedCount)
    {
        IReadOnlyList<MongoDBSearchResult> results =
            await RAGSearchHelpers.SearchUntilCountAsync(provider, query, expectedCount, Deadline);
        IReadOnlyList<BsonDocument> stages = RAGSearchHelpers.AggregateStages(recorder);

        List<BsonDocument> replay = await unrecorded
            .Aggregate(PipelineDefinition<BsonDocument, BsonDocument>.Create(stages))
            .ToListAsync();

        Assert.Equal(expectedCount, replay.Count);
        Assert.Equal(replay.Select(document => document["_id"].AsString), results.Select(result => result.Id));
        for (int index = 0; index < results.Count; index++)
        {
            double expected = replay[index]["_ragScore"].ToDouble();
            Assert.True(expected > 0);
            Assert.Equal(expected, results[index].Score);
        }
    }

    [Theory(Timeout = 90_000)]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-rag")]
    [InlineData(MongoDBSearchMode.VectorAnn)]
    [InlineData(MongoDBSearchMode.VectorEnn)]
    public async Task VectorScoresAreTheServersScoreUnchanged(MongoDBSearchMode mode)
    {
        await SeedAsync(TwoChunks());
        await ProvisionAsync(vector: true, search: false);
        var recorder = new CommandRecorder();
        IMongoCollection<BsonDocument> recorded = await RecordedCollectionAsync(recorder);
        var options = new MongoDBRetrieverOptions
        {
            SearchMode = mode,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        };
        MongoDBRetriever provider = CreateProvider(options, collection: recorded);

        await AssertScoresEqualAReplayOfTheWirePipelineAsync(provider, recorder, Collection, "blue widgets", 2);
    }

    [Fact(Timeout = 90_000)]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-rag-search")]
    public async Task FullTextScoresAreTheServersScoreUnchanged()
    {
        await SeedAsync(TwoChunks());
        await ProvisionAsync(vector: false, search: true);
        var recorder = new CommandRecorder();
        IMongoCollection<BsonDocument> recorded = await RecordedCollectionAsync(recorder);
        var options = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.FullText,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        };
        MongoDBRetriever provider = CreateFullTextProvider(options, recorded);

        await AssertScoresEqualAReplayOfTheWirePipelineAsync(provider, recorder, Collection, "blue widgets", 2);
    }

    [Fact(Timeout = 90_000)]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-rag-hybrid")]
    public async Task HybridScoresAreTheServersScoreUnchanged()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        await SeedAsync(TwoChunks());
        await ProvisionAsync(vector: true, search: true);
        var recorder = new CommandRecorder();
        IMongoCollection<BsonDocument> recorded = await RecordedCollectionAsync(recorder);
        var options = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.HybridRrf,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        };
        MongoDBRetriever provider = CreateProvider(options, collection: recorded);

        await AssertScoresEqualAReplayOfTheWirePipelineAsync(provider, recorder, Collection, "blue widgets", 2);
    }
}
