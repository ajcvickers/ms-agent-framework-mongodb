using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>A retriever over an index that embeds the text itself, with <see cref="VoyageStandIn"/> for the paid service.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-auto-embed")]
[FreshDatabase("Its tests create and wait for search indexes.")]
public sealed class MongoDBRetrieverAutomatedEmbeddingTests : IAsyncLifetime
{
    private const int Timeout = 180_000;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    private RealDatabase Db { get; set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await TestServerVersion.SkipWithoutAutomatedEmbeddingAsync();
        Db = await RealDatabase.ForSharedTestAsync(GetType());
    }

    public async ValueTask DisposeAsync()
    {
        if (Db is not null)
        {
            await Db.DisposeAsync();
        }
    }

    [Theory(Timeout = Timeout)]
    [InlineData(MongoDBSearchMode.VectorAnn)]
    [InlineData(MongoDBSearchMode.VectorEnn)]
    [InlineData(MongoDBSearchMode.HybridRrf)]
    public async Task AChunkIsFoundWithoutAnEmbeddingGenerator(MongoDBSearchMode mode)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var rag = new MongoDBRetriever(Db.Database, embeddingGenerator: null, new MongoDBRetrieverOptions
        {
            CollectionName = "articles",
            SearchMode = mode,
            AutoEmbedModel = "voyage-4",
            VectorDimensions = 256,
            Similarity = MongoDBVectorSimilarity.Cosine,
            ChunkTextFieldName = "body.text",
            FilterFieldNames = ["product"],
        });
        await rag.EnsureIndexesAsync(cancellationToken: token);
        await rag.ValidateIndexesAsync(token);

        await rag.AddChunksAsync(
            [
                Chunk("helmet", "You can return a helmet within 30 days", "helmet"),
                Chunk("lamp", "You can return a lamp within 10 days", "lamp"),
            ],
            cancellationToken: token);

        IReadOnlyList<MongoDBSearchResult> found = await RAGSearchHelpers.SearchUntilCountAsync(rag, "return helmet", 2, Deadline);
        Assert.Equal(["helmet", "lamp"], found.Select(static result => result.Id));
        Assert.Equal(
            "lamp",
            Assert.Single(await rag.SearchAsync(
                "return helmet", session: null, MongoDBSearchFilter.Equal("product", "lamp"), token)).Id);
        Assert.All(
            await Db.DocumentsAsync("articles"), static document => Assert.False(document.Contains("embedding")));
    }

    private static MongoDBChunk Chunk(string id, string text, string product) => new()
    {
        Id = id,
        SourceId = "returns",
        Text = text,
        Metadata = new Dictionary<string, BsonValue> { ["product"] = product },
    };
}
