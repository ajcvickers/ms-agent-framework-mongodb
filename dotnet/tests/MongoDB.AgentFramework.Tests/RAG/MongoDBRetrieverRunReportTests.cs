using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.AgentFramework.Tests.Infrastructure;
using System.Runtime.CompilerServices;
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

    // A search without an index finds nothing, and is listed.
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReportInAnIteratorListsToolSearchesWhenItFollowsTheRun(bool follow)
    {
        ChatClientAgent agent = ToolAgent();
        var reports = new List<MongoDBRunReport>();

        await foreach (string _ in AnswerAsync())
        {
        }

        // Without it .NET drops the report at the first yield. If that ever changes, Follow is not needed any more.
        Assert.Equal(follow ? ["blue widgets"] : [], Assert.Single(reports).Retrievals.Select(static r => r.Query));

        async IAsyncEnumerable<string> AnswerAsync()
        {
            using MongoDBRunReport report = MongoDBRunReport.Start();
            reports.Add(report);
            IAsyncEnumerable<AgentResponseUpdate> run = agent.RunStreamingAsync("what colour are widgets?");
            await foreach (AgentResponseUpdate update in follow ? report.Follow(run) : run)
            {
                yield return update.Text;
            }
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task FollowingARunWhereItsReportIsOpenListsEachSearchOnceInEveryReportAroundIt()
    {
        using MongoDBRunReport outer = MongoDBRunReport.Start();
        using MongoDBRunReport inner = MongoDBRunReport.Start();

        await foreach (AgentResponseUpdate _ in outer.Follow(ToolAgent().RunStreamingAsync("what colour are widgets?")))
        {
        }

        Assert.Single(inner.Retrievals);
        Assert.Single(outer.Retrievals);
    }

    [Fact(Timeout = 60_000)]
    public async Task AReportThatIsNotOpenHereFollowsOnlyWhatItIsGiven()
    {
        MongoDBRunReport report = await StartElsewhereAsync();
        MongoDBRetriever rag = CreateFullTextProvider();

        await foreach (AgentResponseUpdate _ in report.Follow(ToolAgent().RunStreamingAsync("what colour are widgets?")))
        {
            await rag.SearchAsync("by the reader");
        }

        await rag.SearchAsync("afterwards");
        Assert.Equal(["blue widgets"], report.Retrievals.Select(static r => r.Query));
    }

    [Fact(Timeout = 60_000)]
    public async Task FollowingTakesNoSearchFromAReportThatWasStartedApart()
    {
        MongoDBRunReport followed = await StartElsewhereAsync();
        using MongoDBRunReport here = MongoDBRunReport.Start();

        await foreach (AgentResponseUpdate _ in followed.Follow(ToolAgent().RunStreamingAsync("what colour are widgets?")))
        {
        }

        Assert.Single(followed.Retrievals);
        Assert.Single(here.Retrievals);
    }

    [Fact(Timeout = 60_000)]
    public async Task AReportAroundTheFollowedOneInAnIteratorListsItsSearchesToo()
    {
        ChatClientAgent agent = ToolAgent();
        MongoDBRunReport? outer = null;

        await foreach (string _ in AnswerAsync())
        {
        }

        Assert.Single(outer!.Retrievals);

        async IAsyncEnumerable<string> AnswerAsync()
        {
            using MongoDBRunReport around = outer = MongoDBRunReport.Start();
            using MongoDBRunReport report = MongoDBRunReport.Start();
            await foreach (AgentResponseUpdate update in report.Follow(agent.RunStreamingAsync("what colour are widgets?")))
            {
                yield return update.Text;
            }
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task AStreamThatWorksBeforeItIsReadIsFollowedAndOneLeftEarlyIsDisposed()
    {
        MongoDBRetriever rag = CreateFullTextProvider();
        MongoDBRunReport report = await StartElsewhereAsync();
        var stream = new EagerStream(() => rag.SearchAsync("early"));

        await foreach (int _ in report.Follow(stream))
        {
            break;
        }

        await rag.SearchAsync("afterwards");
        Assert.True(stream.Disposed);
        Assert.Equal(["early"], report.Retrievals.Select(static r => r.Query));
    }

    // Its work starts when it is asked for an enumerator, as a producer behind a channel would.
    private sealed class EagerStream(Func<Task> work) : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        private Task? _work;

        public bool Disposed { get; private set; }

        public int Current => 1;

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            _work = work();
            return this;
        }

        public async ValueTask<bool> MoveNextAsync()
        {
            await _work!;
            return true;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return default;
        }
    }

    // An async helper keeps what it changes to itself, so the report is not open for its caller.
    private static async Task<MongoDBRunReport> StartElsewhereAsync()
    {
        await Task.Yield();
        return MongoDBRunReport.Start();
    }

    [Fact(Timeout = 60_000)]
    public async Task FollowingPassesCancellationOn()
    {
        using MongoDBRunReport report = MongoDBRunReport.Start();
        using var cancellation = new CancellationTokenSource();
        CancellationToken seen = default;

        await foreach (int _ in report.Follow(NumbersAsync(), cancellation.Token))
        {
        }

        cancellation.Cancel();
        Assert.True(seen.IsCancellationRequested);

        async IAsyncEnumerable<int> NumbersAsync([EnumeratorCancellation] CancellationToken token = default)
        {
            seen = token;
            await Task.Yield();
            yield return 1;
        }
    }

    private ChatClientAgent ToolAgent() =>
        Agent(new ToolCallingChatClient("Search", "answer"), CreateFullTextProvider().CreateTextSearchProvider(static options =>
            options.SearchTime = TextSearchProviderOptions.TextSearchBehavior.OnDemandFunctionCalling));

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
