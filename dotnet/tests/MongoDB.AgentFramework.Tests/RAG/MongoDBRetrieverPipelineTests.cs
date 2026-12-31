using Microsoft.Agents.AI;
using MongoDB.AgentFramework.Tests.EndToEnd;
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
    [Theory]
    [InlineData(MongoDBSearchMode.VectorAnn, false)]
    [InlineData(MongoDBSearchMode.VectorAnn, true)]
    [InlineData(MongoDBSearchMode.VectorEnn, false)]
    [InlineData(MongoDBSearchMode.FullText, false)]
    [InlineData(MongoDBSearchMode.FullText, true)]
    [InlineData(MongoDBSearchMode.HybridRrf, false)]
    [InlineData(MongoDBSearchMode.HybridRrf, true)]
    public async Task EveryRetrievalStageHasEveryFilter(MongoDBSearchMode mode, bool rerank)
    {
        MongoDBRetriever rag = Retriever(mode, rerank);
        AgentSession session = await new ChatClientAgent(new RecordingChatClient("unused")).CreateSessionAsync();
        session.SetMongoDBIdentity(new MongoDBSessionIdentity("session", tenantId: "tenant-of-session"));
        List<MongoDBSearchFilter> filters = rag.FiltersFor(session, MongoDBSearchFilter.Equal("category", "manual"));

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
                AssertEvery(input[0]["$vectorSearch"]["filter"]);
            }
            else
            {
                AssertEvery(input[0]["$search"]["compound"]["filter"]);
                // $search compares as its index says, so what it finds is compared again, exactly.
                AssertEvery(input[1]["$match"]);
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

    private static void AssertEvery(BsonValue filter)
    {
        string json = filter.ToJson();
        Assert.All(
            // The mandatory filter, the session's tenant, the filter factory's and the call's own.
            ["region", "north", "tenant_id", "tenant-of-session", "audience", "staff", "category", "manual"],
            expected => Assert.Contains($"\"{expected}\"", json, StringComparison.Ordinal));
    }

    private static MongoDBRetriever Retriever(MongoDBSearchMode mode, bool rerank) =>
        new(
            LazyCollection.Create(),
            new RecordingEmbeddingGenerator(),
            new MongoDBRetrieverOptions
            {
                SearchMode = mode,
                MaxResults = 3,
                MandatoryFilter = MongoDBSearchFilter.Equal("region", "north"),
                TenantFieldName = "tenant_id",
                FilterFactory = static _ => MongoDBSearchFilter.Equal("audience", "staff"),
                FilterFieldNames = ["category", "audience"],
                EnableReranking = rerank,
                RerankCandidateCount = rerank ? 40 : null,
            });
}
