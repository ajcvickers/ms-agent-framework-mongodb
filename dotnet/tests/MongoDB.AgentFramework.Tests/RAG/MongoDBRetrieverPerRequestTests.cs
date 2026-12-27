using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Observability;
using MongoDB.Bson;
using MongoDB.Driver;
using static MongoDB.AgentFramework.Tests.RAG.RAGChunkDocuments;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>Filters that change with each request: the tenant, the filter factory, the argument, and the minimum score.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag")]
public sealed class MongoDBRetrieverPerRequestTests : RAGRealServerTestBase
{
    private const string Query = "blue widgets";
    private const int Timeout = 90_000;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private static readonly Guid Batch = new("5f0c1f0e-5b7c-4a0a-9d43-0a9b4a8b2b11");
    private static readonly ObjectId Owner = new("65a1b2c3d4e5f60718293a4b");

    public static TheoryData<MongoDBSearchMode> Modes =>
    [
        MongoDBSearchMode.VectorAnn, MongoDBSearchMode.VectorEnn, MongoDBSearchMode.FullText, MongoDBSearchMode.HybridRrf,
    ];

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(Modes))]
    [FreshDatabase("It creates and waits for search indexes.")]
    public async Task ASearchReadsOnlyTheTenantOfTheSessionsIdentity(MongoDBSearchMode mode)
    {
        MongoDBRetriever rag = await SeedAndSetUpAsync(mode, options => options.TenantFieldName = "tenant_id");

        AssertIds(await IdsAsync(rag, await SessionAsync("tenant-a")), "a1", "a2");
        AssertIds(await IdsAsync(rag, await SessionAsync("tenant-b")), "b1");
        Assert.Empty(await IdsAsync(rag, await SessionAsync("tenant-c")));
    }

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(Modes))]
    [FreshDatabase("It creates and waits for search indexes.")]
    public async Task TheFactorysFilterAndTheArgumentBothNarrowTheSearch(MongoDBSearchMode mode)
    {
        MongoDBRetriever rag = await SeedAndSetUpAsync(mode, static options =>
        {
            options.FilterFieldNames = ["category", "price"];
            options.FilterFactory = static session =>
                session is not null && session.StateBag.TryGetValue("category", out string? category)
                    ? MongoDBSearchFilter.Equal("category", category!)
                    : null;
        });
        AgentSession bikes = await SessionAsync(tenant: null);
        bikes.StateBag.SetValue("category", "bikes");
        MongoDBSearchFilter cheap = MongoDBSearchFilter.Range("price", null, 50.0);

        AssertIds(await IdsAsync(rag, bikes), "a1", "b1");
        AssertIds(await IdsAsync(rag, await SessionAsync(tenant: null)), "a1", "a2", "b1");
        AssertIds(await IdsAsync(rag, session: null, cheap), "a1", "b1");
        AssertIds(await IdsAsync(rag, session: null, MongoDBSearchFilter.Range("price", 50.0, null)), "a2");
        Assert.Empty(await IdsAsync(rag, bikes, MongoDBSearchFilter.Range("price", 50.0, null)));
    }

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(Modes))]
    [FreshDatabase("It creates and waits for search indexes.")]
    public async Task APerRequestFilterNeverReplacesTheTenantOrTheMandatoryFilter(MongoDBSearchMode mode)
    {
        MongoDBRetriever rag = await SeedAndSetUpAsync(mode, static options =>
        {
            options.TenantFieldName = "tenant_id";
            options.MandatoryFilter = MongoDBSearchFilter.Equal("category", "bikes");
            options.FilterFactory = static _ => MongoDBSearchFilter.Or(
                MongoDBSearchFilter.Equal("tenant_id", "tenant-b"), MongoDBSearchFilter.Equal("category", "helmets"));
        });
        AgentSession tenantA = await SessionAsync("tenant-a");

        // Of tenant a's bikes there is none that is tenant b's or a helmet.
        Assert.Empty(await IdsAsync(rag, tenantA));
        AssertIds(await IdsAsync(rag, await SessionAsync("tenant-b")), "b1");
        Assert.Empty(await IdsAsync(rag, tenantA, MongoDBSearchFilter.Equal("category", "helmets")));
    }

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(Modes))]
    [FreshDatabase("It creates and waits for search indexes.")]
    public async Task SetupIndexesADeclaredFieldForAFilterValueOfAnyKind(MongoDBSearchMode mode)
    {
        MongoDBRetriever rag = await SeedAndSetUpAsync(mode, static options =>
            options.FilterFieldNames = ["category", "price", "released", "inStock", "owner", "batch"]);

        async Task Finds(MongoDBSearchFilter filter, params string[] ids) =>
            Assert.Equal(ids, await IdsAsync(rag, session: null, filter));

        await Finds(MongoDBSearchFilter.Equal("category", "helmets"), "a2");
        await Finds(MongoDBSearchFilter.NotEqual("category", "helmets"), "a1", "b1");
        await Finds(MongoDBSearchFilter.In("category", ["helmets", "bells"]), "a2");
        await Finds(MongoDBSearchFilter.NotIn("category", ["helmets"]), "a1", "b1");
        await Finds(MongoDBSearchFilter.Equal("price", 100), "a2");
        await Finds(MongoDBSearchFilter.Range("price", 50.0, null), "a2");
        await Finds(MongoDBSearchFilter.Range("released", new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero), null), "a2");
        await Finds(MongoDBSearchFilter.Equal("inStock", false), "a2");
        await Finds(MongoDBSearchFilter.Equal("owner", Owner), "a2");
        await Finds(MongoDBSearchFilter.Equal("batch", Batch), "a2");
    }

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(Modes))]
    [FreshDatabase("It creates and waits for search indexes.")]
    public async Task ValidationFindsAnIndexWithoutADeclaredFieldOrTheTenant(MongoDBSearchMode mode)
    {
        await SeedAndSetUpAsync(mode, static _ => { });

        foreach (Action<MongoDBRetrieverOptions> configure in new Action<MongoDBRetrieverOptions>[]
        {
            static options => options.FilterFieldNames = ["category"],
            static options => options.TenantFieldName = "tenant_id",
        })
        {
            MongoDBRetriever needsMore = CreateProvider(Options(mode, configure));
            await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => needsMore.ValidateIndexesAsync());
        }
    }

    [Fact(Timeout = Timeout)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task TheAgentsSearchUsesTheSessionOfItsRun()
    {
        MongoDBRetriever rag = await SeedAndSetUpAsync(
            MongoDBSearchMode.VectorAnn, static options => options.TenantFieldName = "tenant_id");
        ChatClientAgent agent = Agent(new RecordingChatClient("answer"), rag.CreateTextSearchProvider());
        AgentSession tenantA = await agent.CreateSessionAsync();
        tenantA.SetMongoDBIdentity(new("a", userId: "u", tenantId: "tenant-a"));
        AgentSession tenantB = await agent.CreateSessionAsync();
        tenantB.SetMongoDBIdentity(new("b", userId: "u", tenantId: "tenant-b"));

        // At the same time, through one retriever.
        async Task<string[]> RunAsync(AgentSession session, bool streaming)
        {
            using MongoDBRunReport report = MongoDBRunReport.Start();
            if (streaming)
            {
                await foreach (AgentResponseUpdate _ in agent.RunStreamingAsync(Query, session))
                {
                }
            }
            else
            {
                await agent.RunAsync(Query, session);
            }

            return Ids(Assert.Single(report.Retrievals).Results);
        }

        string[][] found = await Task.WhenAll(RunAsync(tenantA, streaming: false), RunAsync(tenantB, streaming: true));

        Assert.Equal(["a1", "a2"], found[0]);
        Assert.Equal(["b1"], found[1]);

        // A run that has no tenant gets no passages: the framework logs the failed search and goes on without.
        var model = new RecordingChatClient("answer");
        using MongoDBRunReport none = MongoDBRunReport.Start();
        await Agent(model, rag.CreateTextSearchProvider()).RunAsync(Query);
        Assert.Empty(none.Retrievals);
        Assert.Equal(Query, Assert.Single(Assert.Single(model.Requests)).Text);
    }

    [Fact(Timeout = Timeout)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task AToolSearchAndASearchInsideARunUseTheRunsSession()
    {
        MongoDBRetriever rag = await SeedAndSetUpAsync(
            MongoDBSearchMode.VectorAnn, static options => options.TenantFieldName = "tenant_id");
        TextSearchProvider search = rag.CreateTextSearchProvider(static options =>
            options.SearchTime = TextSearchProviderOptions.TextSearchBehavior.OnDemandFunctionCalling);
        ChatClientAgent agent = Agent(new ToolCallingChatClient("Search", "answer"), search);
        AgentSession session = await agent.CreateSessionAsync();
        session.SetMongoDBIdentity(new("b", tenantId: "tenant-b"));

        using MongoDBRunReport report = MongoDBRunReport.Start();
        await agent.RunAsync("what colour are widgets?", session);

        Assert.Equal(["b1"], Ids(Assert.Single(report.Retrievals).Results));
    }

    [Fact(Timeout = Timeout)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task ARestoredSessionsTenantIsUsedWhenTheApplicationTrustsItsStore()
    {
        MongoDBRetriever rag = await SeedAndSetUpAsync(MongoDBSearchMode.VectorAnn, static options =>
        {
            options.TenantFieldName = "tenant_id";
            options.TrustStoredIdentity = true;
        });
        ChatClientAgent agent = Agent(new RecordingChatClient("answer"), rag.CreateTextSearchProvider());
        AgentSession session = await agent.CreateSessionAsync();
        session.SetMongoDBIdentity(new("b", tenantId: "tenant-b"));
        AgentSession restored = await agent.DeserializeSessionAsync(await agent.SerializeSessionAsync(session));

        AssertIds(await IdsAsync(rag, restored), "b1");
    }

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(Modes))]
    [FreshDatabase("It creates and waits for search indexes.")]
    public async Task MinScoreLeavesOutWhatScoresLess(MongoDBSearchMode mode)
    {
        if (mode == MongoDBSearchMode.HybridRrf)
        {
            Assert.Skip("A fused rank is no score to have a minimum of.");
        }

        // One chunk that matches the query and one that barely does, by words and by vector.
        await SeedAsync(
            Chunk("near", "blue widgets", QueryEmbedding, "tenant-a"),
            Chunk("far", "widgets and many other things that are sold in shops", [0.1f, -0.1f, 0f], "tenant-a"));
        MongoDBRetriever all = await SetUpAsync(mode, static _ => { });
        IReadOnlyList<MongoDBSearchResult> both = await RAGSearchHelpers.SearchUntilCountAsync(all, Query, 2, Deadline);
        Assert.Equal(["near", "far"], both.Select(static result => result.Id));
        double near = both[0].Score, far = both[1].Score;
        Assert.True(near > far);

        async Task<string[]> WithMinimumAsync(double minimum)
        {
            MongoDBRetriever rag = CreateProvider(Options(mode, options => options.MinScore = minimum));
            using MongoDBRunReport report = MongoDBRunReport.Start();
            IReadOnlyList<MongoDBSearchResult> results = await rag.SearchAsync(Query);
            // The report has what the caller got.
            Assert.Equal(Ids(results), Ids(Assert.Single(report.Retrievals).Results));
            return Ids(results);
        }

        AssertIds(await WithMinimumAsync((near + far) / 2), "near");
        // A result that scores the minimum is in.
        AssertIds(await WithMinimumAsync(near), "near");
        AssertIds(await WithMinimumAsync(far), "far", "near");
        Assert.Empty(await WithMinimumAsync(near * 2));
    }

    // The index is fine when the minimum score leaves nothing, so there is nothing to diagnose.
    [Fact(Timeout = Timeout)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task NothingAboveTheMinimumScoreIsNotAnIndexProblem()
    {
        await SeedAndSetUpAsync(MongoDBSearchMode.VectorAnn, static _ => { });
        var listings = new CommandRecorder();
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever rag = CreateProvider(
            Options(MongoDBSearchMode.VectorAnn, static options => options.MinScore = 2.0),
            collection: await RecordedCollectionAsync(listings),
            logger: logger);

        Assert.Empty(await rag.SearchAsync(Query));

        Assert.Equal(["aggregate"], listings.Commands);
        Assert.DoesNotContain(logger.Entries, static entry => entry.Level >= LogLevel.Warning);
    }

    private static void AssertIds(string[] actual, params string[] expected) => Assert.Equal(expected, actual);

    private static MongoDBRetrieverOptions Options(MongoDBSearchMode mode, Action<MongoDBRetrieverOptions> configure)
    {
        var options = new MongoDBRetrieverOptions { SearchMode = mode, CollectionName = CollectionName, MaxResults = 10 };
        configure(options);
        return options;
    }

    private async Task<MongoDBRetriever> SeedAndSetUpAsync(MongoDBSearchMode mode, Action<MongoDBRetrieverOptions> configure)
    {
        await SeedAsync(
            Product("a1", "tenant-a", "bikes", price: 10, month: 1, inStock: true),
            Product("a2", "tenant-a", "helmets", price: 100, month: 7, inStock: false)
                .Add("owner", Owner)
                .Add("batch", new BsonBinaryData(Batch, GuidRepresentation.Standard)),
            Product("b1", "tenant-b", "bikes", price: 10, month: 1, inStock: true));
        MongoDBRetriever rag = await SetUpAsync(mode, configure);

        // Until the index has caught up, a search finds less. A search without the tenant or the filters finds all three.
        MongoDBRetriever all = CreateProvider(Options(mode, static _ => { }));
        await RAGSearchHelpers.SearchUntilCountAsync(all, Query, 3, Deadline);
        return rag;
    }

    // Sets up the indexes as an application does, from the options.
    private async Task<MongoDBRetriever> SetUpAsync(MongoDBSearchMode mode, Action<MongoDBRetrieverOptions> configure)
    {
        if (mode == MongoDBSearchMode.HybridRrf)
        {
            await TestServerVersion.SkipWithoutRankFusionAsync();
        }

        MongoDBRetriever rag = CreateProvider(Options(mode, configure));
        await rag.EnsureIndexesAsync();
        return rag;
    }

    private static BsonDocument Product(string id, string tenant, string category, int price, int month, bool inStock) =>
        Chunk(id, Query, QueryEmbedding, tenant)
            .Add("category", category)
            .Add("price", price)
            .Add("released", new DateTime(2026, month, 1, 0, 0, 0, DateTimeKind.Utc))
            .Add("inStock", inStock);

    private static async Task<AgentSession> SessionAsync(string? tenant)
    {
        ChatClientAgent agent = new(new RecordingChatClient("unused"));
        AgentSession session = await agent.CreateSessionAsync();
        if (tenant is not null)
        {
            session.SetMongoDBIdentity(new("session", userId: "user", tenantId: tenant));
        }

        return session;
    }

    private static string[] Ids(IEnumerable<MongoDBSearchResult> results) =>
        [.. results.Select(static result => result.Id).Order(StringComparer.Ordinal)];

    private static async Task<string[]> IdsAsync(
        MongoDBRetriever rag, AgentSession? session, MongoDBSearchFilter? filter = null) =>
        Ids(await rag.SearchAsync(Query, session, filter));

    private static ChatClientAgent Agent(IChatClient model, AIContextProvider search) =>
        new(model, new ChatClientAgentOptions { AIContextProviders = [search] });
}
