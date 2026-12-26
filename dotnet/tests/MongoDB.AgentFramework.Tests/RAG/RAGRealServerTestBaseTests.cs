using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

[Trait("Category", "Integration")]
[Trait("Category", "integration-rag")]
[FreshDatabase("Its tests create and wait for a vector search index.")]
public sealed class RAGRealServerTestBaseTests : RAGRealServerTestBase
{
    private static BsonDocument Chunk(string id, string text, float[] embedding, string tenant) =>
        new()
        {
            { "_id", id },
            { "text", text },
            { "embedding", new BsonArray(embedding.Select(value => (double)value)) },
            { "tenant_id", tenant },
        };

    [Fact]
    public async Task ProviderSearchesARealVectorIndexSeededBeforeItWasCreated()
    {
        await SeedAsync(Chunk("c1", "blue is preferred", [0.1f, 0.2f, 0.3f], "tenant-a"));
        await ProvisionAsync(vector: true, search: false);
        MongoDBRetriever provider = CreateProvider(new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.VectorEnn,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        });

        IReadOnlyList<MongoDBSearchResult> results = await provider.SearchAsync("blue");

        Assert.Equal("c1", Assert.Single(results).Id);
    }

    [Fact]
    public async Task EmptyProofFindsTheControlThenAssertsTheOtherTenantIsEmptyAndTheRecorderSeesTheAggregate()
    {
        await SeedAsync(Chunk("c1", "blue is preferred", [0.1f, 0.2f, 0.3f], "tenant-a"));
        await ProvisionAsync(vector: true, search: false);
        var recorder = new CommandRecorder();
        IMongoCollection<BsonDocument> recorded = await RecordedCollectionAsync(recorder);
        MongoDBRetriever control = CreateProvider(
            new MongoDBRetrieverOptions
            {
                SearchMode = MongoDBSearchMode.VectorEnn,
                MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
            },
            collection: recorded);
        MongoDBRetriever otherTenant = CreateProvider(new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.VectorEnn,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-b"),
        });

        await RAGSearchHelpers.EmptyProofAsync(
            otherTenant, "blue", "blue", controlExpected: 1, TimeSpan.FromSeconds(30), controlProvider: control);

        Assert.Contains(RAGSearchHelpers.AggregateStages(recorder), stage => stage.Contains("$vectorSearch"));
    }
}
