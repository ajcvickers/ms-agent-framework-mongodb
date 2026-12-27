using MongoDB.AgentFramework.Tests.Infrastructure;
using static MongoDB.AgentFramework.Tests.RAG.RAGChunkDocuments;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// The one <see cref="RAGSecurityTests"/> assertion that needs a server: a caller cannot amplify the number of round
/// trips a single search makes. It lives here, not in <see cref="RAGSecurityTests"/>, because that class holds only pure
/// pipeline-builder and validation tests that must stay Docker-free, and a base class with a per-test database would
/// start the server for each of them.
/// </summary>
/// <remarks>
/// Differences from the hand-written double: it counted pipelines that began with a retrieval stage in a fake; here the
/// injector counts real <c>AggregateAsync</c> calls, over real indexes for all four modes.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag")]
[Trait("Category", "integration-rag-search")]
[Trait("Category", "integration-rag-hybrid")]
[FreshDatabase("It creates and waits for vector and search indexes.")]
public sealed class RAGSecurityRealServerTests : RAGRealServerTestBase
{
    [Fact(Timeout = 90_000)]
    public async Task SearchAsync_never_issues_more_than_one_aggregate_call_per_retrieval_regardless_of_mode()
    {
        // A caller cannot amplify the number of round trips a single SearchAsync call makes to MongoDB: each
        // mode (including Hybrid, which combines two logical retrieval branches) must still issue exactly one
        // aggregate command, never one per branch.
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: true);

        // Hybrid is left out on a server that refuses $rankFusion; the other modes are still checked there.
        var modes = new List<MongoDBSearchMode>
        {
            MongoDBSearchMode.VectorAnn,
            MongoDBSearchMode.VectorEnn,
            MongoDBSearchMode.FullText,
        };
        if (await TestServerVersion.SupportsRankFusionAsync())
        {
            modes.Add(MongoDBSearchMode.HybridRrf);
        }

        foreach (MongoDBSearchMode mode in modes)
        {
            var injector = FaultInjector.Over(Collection);
            var options = new MongoDBRetrieverOptions { SearchMode = mode };
            MongoDBRetriever provider = mode == MongoDBSearchMode.FullText
                ? CreateFullTextProvider(options, injector.Collection)
                : CreateProvider(options, collection: injector.Collection);

            await provider.SearchAsync("blue widgets");

            Assert.True(
                injector.CallCount("AggregateAsync") == 1,
                $"{mode} issued {injector.CallCount("AggregateAsync")} aggregate calls.");
        }
    }
}
