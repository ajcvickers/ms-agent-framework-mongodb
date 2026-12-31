using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>What a <see cref="MongoDBRunReport"/> says Memory recalled.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
[FreshDatabase("Its tests create and wait for a vector search index.")]
public sealed class MongoDBMemoryRunReportTests : MemoryRealServerTestBase
{
    private static readonly MongoDBMemoryScope Customer = new() { ApplicationId = "app", UserId = "user" };

    // The stand-in model gives "blue" texts one direction and all others another: cosine scores 1 and 0.5.
    [Fact]
    public async Task ARunsReportListsWhatReachedTheModel()
    {
        MongoDBMemoryProvider provider = await CreateSearchableProviderAsync(
            options => options.MinScore = 0.75, "blue near", "green far");
        var model = new RecordingChatClient("answer");
        ChatClientAgent agent = Agent(model, provider);

        using MongoDBRunReport report = MongoDBRunReport.Start();
        await agent.RunAsync("blue now");

        MongoDBMemoryRecall recall = Assert.Single(report.MemoryRecalls);
        Assert.Equal("blue now", recall.Query);
        MongoDBMemorySearchResult memory = Assert.Single(recall.Results);
        Assert.Equal("blue near", memory.Message.Text);
        Assert.Equal(1.0, memory.Score, 3);
        Assert.Contains("blue near", Assert.Single(model.Requests)[^1].Text, StringComparison.Ordinal);
        Assert.Empty(report.Retrievals);
    }

    [Fact]
    public async Task AStreamingRunIsReportedToo()
    {
        MongoDBMemoryProvider provider = await CreateSearchableProviderAsync(configure: null, "blue near");
        ChatClientAgent agent = Agent(new RecordingChatClient("answer"), provider);

        using MongoDBRunReport report = MongoDBRunReport.Start();
        await foreach (AgentResponseUpdate _ in agent.RunStreamingAsync("blue now"))
        {
        }

        Assert.Equal("blue near", Assert.Single(Assert.Single(report.MemoryRecalls).Results).Message.Text);
    }

    [Fact]
    public async Task ADirectSearchIsListedWithEveryResultItReturned()
    {
        MongoDBMemoryProvider provider = await CreateSearchableProviderAsync(
            options => options.MinScore = 0.75, "blue near", "green far");

        using MongoDBRunReport report = MongoDBRunReport.Start();
        IReadOnlyList<MongoDBMemorySearchResult> results = await provider.SearchAsync("blue", Customer);

        MongoDBMemoryRecall recall = Assert.Single(report.MemoryRecalls);
        Assert.Equal("blue", recall.Query);
        Assert.Equal(results, recall.Results);
        Assert.Equal(2, recall.Results.Count);
    }

    [Fact]
    public async Task ARecallThatFindsNothingIsListed()
    {
        MongoDBMemoryProvider provider = await CreateSearchableProviderAsync(configure: null);

        using MongoDBRunReport report = MongoDBRunReport.Start();
        await Agent(new RecordingChatClient("answer"), provider).RunAsync("blue now");

        MongoDBMemoryRecall recall = Assert.Single(report.MemoryRecalls);
        Assert.Equal("blue now", recall.Query);
        Assert.Empty(recall.Results);
    }

    [Fact]
    public async Task ASearchThatFailsIsNotListed()
    {
        // A connection failure can't be produced on demand against a live server.
        FaultInjector injector = FaultInjector.Over(Collection)
            .FailBefore("AggregateAsync", 1, new MongoException("offline"));
        MongoDBMemoryProvider provider = CreateProvider(injector.Collection);

        using MongoDBRunReport report = MongoDBRunReport.Start();
        await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(() => provider.SearchAsync("blue", Customer));

        Assert.Empty(report.MemoryRecalls);
    }

    // One provider serves every user, as in a web application.
    [Fact]
    public async Task RunsAtTheSameTimeHaveReportsOfTheirOwn()
    {
        MongoDBMemoryProvider provider = await CreateSearchableProviderAsync(configure: null, "blue near");
        ChatClientAgent agent = Agent(new RecordingChatClient("answer"), provider);
        var bothOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int open = 0;

        async Task<string[]> RunAsync(string question)
        {
            using MongoDBRunReport report = MongoDBRunReport.Start();
            if (Interlocked.Increment(ref open) == 2)
            {
                bothOpen.SetResult();
            }

            await bothOpen.Task;
            await agent.RunAsync(question);
            return [.. report.MemoryRecalls.Select(static recall => recall.Query)];
        }

        string[][] queries = await Task.WhenAll(RunAsync("blue one"), RunAsync("blue two"));

        Assert.Equal(["blue one"], queries[0]);
        Assert.Equal(["blue two"], queries[1]);
    }

    [Fact]
    public async Task ASearchIsListedInEveryReportThatIsOpenAroundIt()
    {
        MongoDBMemoryProvider provider = await CreateSearchableProviderAsync(configure: null, "blue near");

        using MongoDBRunReport outer = MongoDBRunReport.Start();
        MongoDBRunReport inner = MongoDBRunReport.Start();
        await provider.SearchAsync("blue inside", Customer);
        inner.Dispose();
        await provider.SearchAsync("blue after", Customer);

        Assert.Equal(["blue inside"], inner.MemoryRecalls.Select(static recall => recall.Query));
        Assert.Equal(["blue inside", "blue after"], outer.MemoryRecalls.Select(static recall => recall.Query));
    }

    // Work started inside a report can outlive it, and reports can be disposed in the wrong order.
    [Fact]
    public async Task ADisposedReportGetsNothingMore()
    {
        MongoDBMemoryProvider provider = await CreateSearchableProviderAsync(configure: null, "blue near");
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        MongoDBRunReport outer = MongoDBRunReport.Start();
        MongoDBRunReport inner = MongoDBRunReport.Start();
        Task<IReadOnlyList<MongoDBMemorySearchResult>> later = Task.Run(async () =>
        {
            await disposed.Task;
            return await provider.SearchAsync("blue later", Customer);
        });
        outer.Dispose();
        await provider.SearchAsync("blue inside", Customer);
        inner.Dispose();
        disposed.SetResult();
        await later;

        Assert.Empty(outer.MemoryRecalls);
        Assert.Equal(["blue inside"], inner.MemoryRecalls.Select(static recall => recall.Query));
    }

    private static ChatClientAgent Agent(IChatClient model, AIContextProvider memory) =>
        new(model, new ChatClientAgentOptions { AIContextProviders = [memory] });

    /// <summary>Stores the texts as the user's and waits until every one is searchable.</summary>
    private async Task<MongoDBMemoryProvider> CreateSearchableProviderAsync(
        Action<MongoDBMemoryProviderOptions>? configure, params string[] texts)
    {
        var options = new MongoDBMemoryProviderOptions { StateFactory = _ => new(Customer.WithSession("now"), Customer) };
        configure?.Invoke(options);
        var provider = new MongoDBMemoryProvider(Collection, new RecordingEmbeddingGenerator(), options);
        await EnsureQueryableIndexAsync(provider);
        if (texts.Length > 0)
        {
            await provider.StoreAsync([.. texts.Select(static text => new ChatMessage(ChatRole.User, text))], Customer);
            Assert.Equal(
                texts.Length, (await SearchUntilAsync(provider, "blue", Customer, expected: texts.Length)).Count);
        }

        return provider;
    }
}
