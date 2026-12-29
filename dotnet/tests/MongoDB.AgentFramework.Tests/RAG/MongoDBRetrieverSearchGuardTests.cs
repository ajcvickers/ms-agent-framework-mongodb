using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using static MongoDB.AgentFramework.Tests.RAG.RAGChunkDocuments;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Full-text search compares as its index says, and excludes nothing for a filter over a field that the index does not map
/// for filtering. So a filter is applied to what the search found as well (R-118, R-119).
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag")]
public sealed class MongoDBRetrieverSearchGuardTests : RAGRealServerTestBase
{
    private const string Query = "blue widgets";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    public static TheoryData<MongoDBSearchMode, bool> Indexes => new()
    {
        { MongoDBSearchMode.FullText, false },
        { MongoDBSearchMode.FullText, true },
        // Hybrid search refuses a mapping that lacks the field, and cannot tell what a dynamic one leaves out.
        { MongoDBSearchMode.HybridRrf, true },
    };

    [Theory(Timeout = 90_000)]
    [MemberData(nameof(Indexes))]
    [FreshDatabase("It creates search indexes of its own.")]
    public async Task AnExclusionHoldsWhateverTheSearchIndexMaps(MongoDBSearchMode mode, bool dynamic)
    {
        if (mode == MongoDBSearchMode.HybridRrf)
        {
            await TestServerVersion.SkipWithoutRankFusionAsync();
        }

        await SeedAsync(
            Chunk("bike").Add("category", "bikes"), Chunk("helmet").Add("category", "helmets"), Chunk("bare"));
        var mappings = new BsonDocument { { "dynamic", dynamic } };
        if (!dynamic)
        {
            mappings.Add("fields", new BsonDocument("text", new BsonDocument("type", "string")));
        }

        await Collection.SearchIndexes.CreateOneAsync(new CreateSearchIndexModel(
            "agent_framework_rag_search", SearchIndexType.Search, new BsonDocument("mappings", mappings)));
        await RAGSearchHelpers.WaitForIndexAsync(Collection, "agent_framework_rag_search", queryable: true, Deadline);
        if (mode == MongoDBSearchMode.HybridRrf)
        {
            await ProvisionAsync(VectorDefinition(filterFieldPaths: "category"), searchDefinition: null);
        }

        await RAGSearchHelpers.SearchUntilCountAsync(Provider(mode, null), Query, 3, Deadline);

        async Task Leaves(MongoDBSearchFilter filter, params string[] ids) =>
            Assert.Equal(
                ids,
                (await Provider(mode, filter).SearchAsync(Query)).Select(static result => result.Id).Order(StringComparer.Ordinal));

        await Leaves(MongoDBSearchFilter.NotEqual("category", "bikes"), "bare", "helmet");
        await Leaves(MongoDBSearchFilter.NotIn("category", ["bikes", "helmets"]), "bare");
        // An exclusion inside a choice would let everything through it.
        if (mode == MongoDBSearchMode.FullText)
        {
            Assert.DoesNotContain(
                "bike",
                (await Provider(mode, MongoDBSearchFilter.Or(
                    MongoDBSearchFilter.NotEqual("category", "bikes"), MongoDBSearchFilter.Equal("category", "bells")))
                    .SearchAsync(Query)).Select(static result => result.Id));
        }
    }

    // An index made by hand can compare a tenant without regard to case, and a number mapping holds numbers as doubles. So can
    // a collection, and then that is how it filters what a search found.
    [Theory(Timeout = 90_000)]
    [InlineData(false)]
    [InlineData(true)]
    [FreshDatabase("It creates a search index of its own.")]
    public async Task AFilterIsExactWhateverTheSearchIndexDoesWithItsValue(bool collated)
    {
        if (collated)
        {
            string name = Collection.CollectionNamespace.CollectionName;
            await Collection.Database.DropCollectionAsync(name);
            await Collection.Database.CreateCollectionAsync(
                name, new CreateCollectionOptions { Collation = new Collation("en", strength: CollationStrength.Secondary) });
        }

        const long Owner = 9_007_199_254_740_992;
        await SeedAsync(Chunk("lower", "acme").Add("owner", Owner), Chunk("upper", "Acme").Add("owner", Owner + 1));
        var fields = new BsonDocument
        {
            { "text", new BsonDocument("type", "string") },
            { "tenant_id", new BsonDocument { { "type", "token" }, { "normalizer", "lowercase" } } },
            { "owner", new BsonDocument { { "type", "number" }, { "representation", "double" } } },
        };
        await Collection.SearchIndexes.CreateOneAsync(new CreateSearchIndexModel(
            "agent_framework_rag_search",
            SearchIndexType.Search,
            new BsonDocument("mappings", new BsonDocument { { "dynamic", false }, { "fields", fields } })));
        await RAGSearchHelpers.WaitForIndexAsync(Collection, "agent_framework_rag_search", queryable: true, Deadline);
        await RAGSearchHelpers.SearchUntilCountAsync(Provider(MongoDBSearchMode.FullText, null), Query, 2, Deadline);

        async Task<string> OnlyAsync(MongoDBSearchFilter filter) =>
            Assert.Single(await Provider(MongoDBSearchMode.FullText, filter).SearchAsync(Query)).Id;

        Assert.Equal("upper", await OnlyAsync(MongoDBSearchFilter.Equal("tenant_id", "Acme")));
        Assert.Equal("lower", await OnlyAsync(MongoDBSearchFilter.In("tenant_id", ["acme"])));
        Assert.Equal("lower", await OnlyAsync(MongoDBSearchFilter.Equal("owner", Owner)));
    }

    private MongoDBRetriever Provider(MongoDBSearchMode mode, MongoDBSearchFilter? mandatory) =>
        CreateProvider(new MongoDBRetrieverOptions { SearchMode = mode, MandatoryFilter = mandatory, MaxResults = 10 });
}
