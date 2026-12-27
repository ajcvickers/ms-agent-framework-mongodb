using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.AgentFramework.Tests.Infrastructure;
using static MongoDB.AgentFramework.Tests.RAG.RAGChunkDocuments;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>What a <see cref="MongoDBRunReport"/> says RAG retrieved.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag")]
public sealed class MongoDBRetrieverRunReportTests : RAGRealServerTestBase
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    [Fact(Timeout = 90_000)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task ARunsReportListsTheSearchMadeBeforeTheModelCall()
    {
        MongoDBRetriever rag = await SeedAndSettleAsync();
        ChatClientAgent agent = Agent(new RecordingChatClient("answer"), rag.CreateTextSearchProvider());

        using MongoDBRunReport report = MongoDBRunReport.Start();
        await agent.RunAsync("blue widgets");

        MongoDBRetrieval retrieval = Assert.Single(report.Retrievals);
        Assert.Equal(CollectionName, retrieval.CollectionName);
        Assert.Equal(MongoDBSearchMode.VectorAnn, retrieval.SearchMode);
        Assert.Equal("blue widgets", retrieval.Query);
        MongoDBSearchResult passage = Assert.Single(retrieval.Results);
        Assert.Equal("chunk-1", passage.Id);
        Assert.True(passage.Score > 0);
        Assert.Empty(report.MemoryRecalls);
    }

    [Fact(Timeout = 90_000)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task ASearchTheModelAsksForAsAToolIsListed()
    {
        MongoDBRetriever rag = await SeedAndSettleAsync();
        TextSearchProvider search = rag.CreateTextSearchProvider(static options =>
            options.SearchTime = TextSearchProviderOptions.TextSearchBehavior.OnDemandFunctionCalling);
        ChatClientAgent agent = Agent(new ToolCallingChatClient("Search", "answer"), search);

        using MongoDBRunReport report = MongoDBRunReport.Start();
        await agent.RunAsync("what colour are widgets?");

        MongoDBRetrieval retrieval = Assert.Single(report.Retrievals);
        // What the model asked for, not the question.
        Assert.Equal("blue widgets", retrieval.Query);
        Assert.Equal("chunk-1", Assert.Single(retrieval.Results).Id);
    }

    // A hosted workflow runs its agents on the workflow's own tasks. A search without an index finds nothing.
    [Fact(Timeout = 60_000)]
    public async Task ASearchByAnAgentInAHostedWorkflowIsListed()
    {
        MongoDBRetriever rag = CreateFullTextProvider();
        ChatClientAgent helper = Agent(new RecordingChatClient("answer"), rag.CreateTextSearchProvider());
        AIAgent hosted = AgentWorkflowBuilder.BuildSequential(helper).AsAIAgent(includeExceptionDetails: true);
        AgentSession session = await hosted.CreateSessionAsync();

        using (MongoDBRunReport report = MongoDBRunReport.Start())
        {
            await hosted.RunAsync("first", session);
            Assert.Equal(["first"], report.Retrievals.Select(static retrieval => retrieval.Query));
        }

        // A later turn of the same session is reported to the report that is open then.
        using MongoDBRunReport later = MongoDBRunReport.Start();
        await foreach (AgentResponseUpdate _ in hosted.RunStreamingAsync("second", session))
        {
        }

        Assert.EndsWith("second", Assert.Single(later.Retrievals).Query, StringComparison.Ordinal);
    }

    private static ChatClientAgent Agent(IChatClient model, AIContextProvider search) =>
        new(model, new ChatClientAgentOptions { AIContextProviders = [search] });

    private async Task<MongoDBRetriever> SeedAndSettleAsync()
    {
        await SeedAsync(Chunk("chunk-1", "Widgets ship in blue.", QueryEmbedding, "tenant-a"));
        await ProvisionAsync(vector: true, search: false);
        MongoDBRetriever rag = CreateProvider(new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        });
        await RAGSearchHelpers.SearchUntilCountAsync(rag, "blue widgets", 1, Deadline);
        return rag;
    }
}
