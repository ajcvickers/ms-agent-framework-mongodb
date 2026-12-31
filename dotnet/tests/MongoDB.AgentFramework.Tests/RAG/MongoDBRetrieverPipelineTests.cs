using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Where a retriever puts the filters of a search, in every mode and without a server. That a server then keeps tenants
/// apart is for <see cref="RAGSecurityRealServerTests"/>.
/// </summary>
public sealed class MongoDBRetrieverPipelineTests
{
    private const string Tenant = "tenant-a";

    [Theory]
    [InlineData(MongoDBSearchMode.VectorAnn, false)]
    [InlineData(MongoDBSearchMode.VectorAnn, true)]
    [InlineData(MongoDBSearchMode.VectorEnn, false)]
    [InlineData(MongoDBSearchMode.FullText, false)]
    [InlineData(MongoDBSearchMode.FullText, true)]
    [InlineData(MongoDBSearchMode.HybridRrf, false)]
    [InlineData(MongoDBSearchMode.HybridRrf, true)]
    public void EveryRetrievalStageHasEveryFilter(MongoDBSearchMode mode, bool rerank)
    {
        MongoDBRetriever rag = Retriever(mode, rerank);
        List<MongoDBSearchFilter> filters = rag.FiltersFor(session: null, MongoDBSearchFilter.Equal("category", "manual"));

        BsonDocument[] stages = rag.BuildPipeline(
            "blue widgets", mode == MongoDBSearchMode.FullText ? null : new QueryVector(new float[] { 1, 0, 0 }), filters);

        List<BsonDocument[]> inputs = mode == MongoDBSearchMode.HybridRrf
            ? [.. stages[0]["$rankFusion"]["input"]["pipelines"].AsBsonDocument.Values
                .Select(static input => input.AsBsonArray.Select(static stage => stage.AsBsonDocument).ToArray())]
            : [stages];
        Assert.Equal(mode == MongoDBSearchMode.HybridRrf ? 2 : 1, inputs.Count);
        foreach (BsonDocument[] input in inputs)
        {
            if (input[0].Contains("$vectorSearch"))
            {
                AssertBoth(input[0]["$vectorSearch"]["filter"]);
            }
            else
            {
                AssertBoth(input[0]["$search"]["compound"]["filter"]);
                // $search compares as its index says, so what it finds is compared again, exactly.
                AssertBoth(input[1]["$match"]);
            }
        }

        Assert.Equal(rerank, stages.Any(static stage => stage.Contains("$rerank")));
    }

    [Theory]
    [InlineData(MongoDBSearchMode.VectorAnn)]
    [InlineData(MongoDBSearchMode.HybridRrf)]
    [InlineData(MongoDBSearchMode.FullText)]
    public void RerankingFetchesItsCandidatesAndReturnsTheResultsAskedFor(MongoDBSearchMode mode)
    {
        MongoDBRetriever rag = Retriever(mode, rerank: true);

        BsonDocument[] stages = rag.BuildPipeline("blue widgets", new QueryVector(new float[] { 1, 0, 0 }), []);

        int reranks = Array.FindIndex(stages, static stage => stage.Contains("$rerank"));
        Assert.Equal(40, stages[reranks]["$rerank"]["numDocsToRerank"].ToInt32());
        Assert.Equal(3, stages[reranks + 1]["$limit"].ToInt32());
        if (mode == MongoDBSearchMode.VectorAnn)
        {
            Assert.Equal(40, stages[0]["$vectorSearch"]["limit"].ToInt32());
            Assert.True(stages[0]["$vectorSearch"]["numCandidates"].ToInt32() >= 40);
        }
        else
        {
            Assert.Equal(40, stages[1]["$limit"].ToInt32());
        }
    }

    private static void AssertBoth(BsonValue filter)
    {
        string json = filter.ToJson();
        Assert.Contains("tenant_id", json, StringComparison.Ordinal);
        Assert.Contains(Tenant, json, StringComparison.Ordinal);
        Assert.Contains("category", json, StringComparison.Ordinal);
        Assert.Contains("manual", json, StringComparison.Ordinal);
    }

    private static MongoDBRetriever Retriever(MongoDBSearchMode mode, bool rerank) =>
        new(
            LazyCollection.Create(),
            new RecordingEmbeddingGenerator(),
            new MongoDBRetrieverOptions
            {
                SearchMode = mode,
                MaxResults = 3,
                MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", Tenant),
                FilterFieldNames = ["category"],
                EnableReranking = rerank,
                RerankCandidateCount = rerank ? 40 : null,
            });
}
