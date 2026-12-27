using Microsoft.Agents.AI;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>Adding chunks to a retriever's collection and deleting a source's chunks.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag")]
public sealed class MongoDBRetrieverChunkTests : RAGRealServerTestBase
{
    private const int Timeout = 90_000;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    public static TheoryData<MongoDBSearchMode> Modes =>
    [
        MongoDBSearchMode.VectorAnn, MongoDBSearchMode.VectorEnn, MongoDBSearchMode.FullText, MongoDBSearchMode.HybridRrf,
    ];

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(Modes))]
    [FreshDatabase("It creates and waits for search indexes.")]
    public async Task AnAddedChunkIsFoundWithItsSourceAndMetadata(MongoDBSearchMode mode)
    {
        if (mode == MongoDBSearchMode.HybridRrf)
        {
            await TestServerVersion.SkipWithoutRankFusionAsync();
        }

        MongoDBRetriever rag = Retriever(mode, static options =>
        {
            options.MetadataFieldNames = ["section", "page.number"];
            options.FilterFieldNames = ["section"];
        });
        await rag.EnsureIndexesAsync();

        await rag.AddChunksAsync(
        [
            new MongoDBChunk
            {
                Id = "manual#1",
                SourceId = "manual",
                Text = "blue widgets ship flat",
                SourceName = "Widget manual",
                SourceUrl = "https://example.com/manual",
                Metadata = new Dictionary<string, BsonValue> { ["section"] = "shipping", ["page.number"] = 4 },
            },
            new MongoDBChunk { Id = "notes#1", SourceId = "notes", Text = "blue widgets come with a key" },
        ]);

        IReadOnlyList<MongoDBSearchResult> results = await RAGSearchHelpers.SearchUntilCountAsync(rag, "blue widgets", 2, Deadline);
        MongoDBSearchResult manual = Assert.Single(results, static result => result.Id == "manual#1");
        Assert.Equal("blue widgets ship flat", manual.Text);
        Assert.Equal("Widget manual", manual.SourceName);
        Assert.Equal("https://example.com/manual", manual.SourceUrl);
        Assert.Equal("shipping", manual.Metadata["section"]);
        Assert.Equal(4, manual.Metadata["page.number"]);
        Assert.Equal(
            "manual#1",
            Assert.Single(await rag.SearchAsync("blue widgets", session: null, MongoDBSearchFilter.Equal("section", "shipping"))).Id);

        BsonDocument stored = await StoredAsync("manual#1");
        Assert.Equal("manual", stored["source"]["id"]);
        Assert.Equal(mode != MongoDBSearchMode.FullText, stored.Contains("embedding"));
        BsonDocument bare = await StoredAsync("notes#1");
        Assert.Equal(new BsonDocument("id", "notes"), bare["source"]);
    }

    [Fact(Timeout = Timeout)]
    public async Task AddingAChunkAgainReplacesIt()
    {
        MongoDBRetriever rag = Retriever(MongoDBSearchMode.VectorEnn);

        await rag.AddChunksAsync([Chunk("a", "old", name: "Manual")]);
        await rag.AddChunksAsync([Chunk("a", "new")]);

        BsonDocument stored = Assert.Single(await Collection.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync());
        Assert.Equal("new", stored["text"]);
        Assert.Equal(new BsonDocument("id", "manual"), stored["source"]);
    }

    [Fact(Timeout = Timeout)]
    public async Task DeletingASourceDeletesItsChunksAndNoOthers()
    {
        MongoDBRetriever rag = Retriever(MongoDBSearchMode.VectorEnn);
        await rag.AddChunksAsync(
            [Chunk("a"), Chunk("b"), new MongoDBChunk { Id = "c", SourceId = "other", Text = "kept" }]);

        Assert.Equal(2, await rag.DeleteSourceAsync("manual"));
        Assert.Equal(0, await rag.DeleteSourceAsync("manual"));

        AssertIds(await StoredIdsAsync(), "c");
    }

    [Fact(Timeout = Timeout)]
    public async Task ARetrieverThatIsLimitedToATenantWritesAndDeletesForTheTenantItIsGiven()
    {
        MongoDBRetriever rag = Retriever(MongoDBSearchMode.VectorEnn, static options => options.TenantFieldName = "tenant_id");

        await rag.AddChunksAsync([Chunk("a1")], tenantId: "tenant-a");
        await rag.AddChunksAsync([Chunk("b1")], tenantId: "tenant-b");

        Assert.Equal("tenant-a", (await StoredAsync("a1"))["tenant_id"]);
        // An id that another tenant has cannot be taken over.
        await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(
            () => rag.AddChunksAsync([Chunk("a1", "taken over")], tenantId: "tenant-b"));
        Assert.Equal("tenant-a", (await StoredAsync("a1"))["tenant_id"]);
        Assert.Equal("text of a1", (await StoredAsync("a1"))["text"]);

        Assert.Equal(1, await rag.DeleteSourceAsync("manual", tenantId: "tenant-b"));
        AssertIds(await StoredIdsAsync(), "a1");
    }

    [Fact(Timeout = Timeout)]
    public async Task WritesAndDeletesStayWithinTheMandatoryFilter()
    {
        MongoDBRetriever published = Retriever(
            MongoDBSearchMode.VectorEnn,
            static options => options.MandatoryFilter = MongoDBSearchFilter.Equal("status", "published"));
        MongoDBRetriever everything = Retriever(MongoDBSearchMode.VectorEnn);
        await everything.AddChunksAsync([Chunk("draft", metadata: new() { ["status"] = "draft" })]);
        await published.AddChunksAsync([Chunk("live", metadata: new() { ["status"] = "published" })]);

        await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(
            () => published.AddChunksAsync([Chunk("draft", "overwritten", metadata: new() { ["status"] = "published" })]));
        Assert.Equal("text of draft", (await StoredAsync("draft"))["text"]);

        Assert.Equal(1, await published.DeleteSourceAsync("manual"));
        AssertIds(await StoredIdsAsync(), "draft");
    }

    // Embedding models take only so many texts at once, and a failure part way must not leave half a source behind.
    [Fact(Timeout = Timeout)]
    public async Task ManyChunksAreEmbeddedInBatchesAndAllBeforeAnyIsWritten()
    {
        var embeddings = new RecordingEmbeddingGenerator();
        MongoDBRetriever rag = Retriever(MongoDBSearchMode.VectorEnn, embeddings: embeddings);
        MongoDBChunk[] chunks = [.. Enumerable.Range(0, 250).Select(static index => Chunk($"c{index}"))];

        await rag.AddChunksAsync(chunks);

        Assert.Equal([100, 100, 50], embeddings.Calls.Select(static call => call.Length));
        Assert.Equal(250, await Collection.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));

        await Collection.DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);
        embeddings.EmbeddingFactory = static text =>
            text == "text of c200" ? throw new InvalidOperationException("model down") : [0.1f, 0.1f, 0.1f];
        await Assert.ThrowsAsync<MongoDBEmbeddingException>(() => rag.AddChunksAsync(chunks));

        Assert.Empty(await StoredIdsAsync());
    }

    // The README's quickstart, on a database that has nothing in it.
    [Fact(Timeout = Timeout)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task AnAgentAnswersFromChunksAddedToACollectionTheRetrieverSetUp()
    {
        MongoDBRetriever rag = Retriever(MongoDBSearchMode.VectorAnn);
        await rag.EnsureIndexesAsync();
        await rag.AddChunksAsync(
        [
            new MongoDBChunk
            {
                Id = "returns#1",
                SourceId = "returns",
                SourceName = "Returns policy",
                SourceUrl = "https://example.com/returns",
                Text = "You can return anything within 30 days.",
            },
        ]);
        await RAGSearchHelpers.SearchUntilCountAsync(rag, "returns", 1, Deadline);
        var model = new RecordingChatClient("30 days");
        ChatClientAgent agent = new(
            model, new ChatClientAgentOptions { AIContextProviders = [rag.CreateTextSearchProvider()] });

        await agent.RunAsync("How long do I have to return something?");

        Assert.Contains(
            Assert.Single(model.Requests),
            static message => message.Text.Contains("within 30 days", StringComparison.Ordinal) &&
                message.Text.Contains("https://example.com/returns", StringComparison.Ordinal));
    }

    private static void AssertIds(string[] actual, params string[] expected) => Assert.Equal(expected, actual);

    private static MongoDBChunk Chunk(
        string id, string? text = null, string? name = null, Dictionary<string, BsonValue>? metadata = null) =>
        new() { Id = id, SourceId = "manual", Text = text ?? $"text of {id}", SourceName = name, Metadata = metadata };

    private MongoDBRetriever Retriever(
        MongoDBSearchMode mode,
        Action<MongoDBRetrieverOptions>? configure = null,
        RecordingEmbeddingGenerator? embeddings = null)
    {
        var options = new MongoDBRetrieverOptions { SearchMode = mode, MaxResults = 10 };
        configure?.Invoke(options);
        return CreateProvider(options, embeddings);
    }

    private async Task<BsonDocument> StoredAsync(string id) =>
        await Collection.Find(new BsonDocument("_id", id)).SingleAsync();

    private async Task<string[]> StoredIdsAsync() =>
        [.. (await Collection.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync())
            .Select(static document => document["_id"].AsString)
            .Order(StringComparer.Ordinal)];
}
