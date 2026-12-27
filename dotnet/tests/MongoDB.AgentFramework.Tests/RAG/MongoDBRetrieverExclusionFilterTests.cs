using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using static MongoDB.AgentFramework.Tests.RAG.RAGChunkDocuments;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Full-text search excludes nothing for a filter over a field that its index does not map for filtering, so an exclusion
/// is applied to what the search found as well (R-118).
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag")]
public sealed class MongoDBRetrieverExclusionFilterTests : RAGRealServerTestBase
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

    private MongoDBRetriever Provider(MongoDBSearchMode mode, MongoDBSearchFilter? mandatory) =>
        CreateProvider(new MongoDBRetrieverOptions { SearchMode = mode, MandatoryFilter = mandatory, MaxResults = 10 });
}
