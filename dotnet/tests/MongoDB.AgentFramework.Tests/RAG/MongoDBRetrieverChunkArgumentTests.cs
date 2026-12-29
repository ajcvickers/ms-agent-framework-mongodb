using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// What <see cref="MongoDBRetriever.AddChunksAsync"/> and <see cref="MongoDBRetriever.DeleteSourceAsync"/> refuse before
/// anything is sent. These run over a collection with no server behind it: a call that got that far would fail with
/// <see cref="MongoDBUnavailableException"/>.
/// </summary>
public sealed class MongoDBRetrieverChunkArgumentTests
{
    public static TheoryData<string, object[]> Refused => new()
    {
        { "no chunk", [null!] },
        { "no id", [Chunk(id: " ")] },
        { "no source", [Chunk(source: " ")] },
        { "no text", [Chunk(text: " ")] },
        { "the same id twice", [Chunk(), Chunk(text: "other")] },
        { "metadata over the text", [Chunk(metadata: "text")] },
        { "metadata over the vector", [Chunk(metadata: "embedding")] },
        { "metadata over the source", [Chunk(metadata: "source")] },
        { "metadata over the source id", [Chunk(metadata: "source.id")] },
        { "metadata inside the text", [Chunk(metadata: "text.first")] },
        { "metadata over the tenant", [Chunk(metadata: "tenant_id")] },
        { "metadata that is no field path", [Chunk(metadata: "$set")] },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task ChunksThatCannotBeStoredAsDescribedAreRefused(string what, object[] chunks)
    {
        _ = what;
        var embeddings = new RecordingEmbeddingGenerator();
        MongoDBRetriever rag = Retriever(embeddings, tenantField: "tenant_id");

        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => rag.AddChunksAsync(chunks.Cast<MongoDBChunk>(), tenantId: "tenant-a"));
        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => rag.ReplaceSourceAsync("manual", chunks.Cast<MongoDBChunk>(), tenantId: "tenant-a"));

        Assert.Equal(0, embeddings.Started);
    }

    public static TheoryData<string, MongoDBSearchFilter, bool> Mandatory()
    {
        var published = MongoDBSearchFilter.Equal("status", "published");
        var hidden = MongoDBSearchFilter.NotEqual("status", "hidden");
        return new TheoryData<string, MongoDBSearchFilter, bool>
        {
            { "status=published", published, true },
            { "status=draft", published, false },
            { "other=published", published, false },
            { "status=published", hidden, true },
            { "status=hidden", hidden, false },
            { "other=hidden", hidden, true },
            { "status=draft", MongoDBSearchFilter.In("status", ["draft", "published"]), true },
            { "status=draft", MongoDBSearchFilter.NotIn("status", ["draft"]), false },
            { "status=draft", MongoDBSearchFilter.Or(published, hidden), true },
            { "status=hidden", MongoDBSearchFilter.Or(published, hidden), false },
            { "status=published", MongoDBSearchFilter.And(published, MongoDBSearchFilter.Equal("lang", "en")), false },
        };
    }

    [Theory]
    [MemberData(nameof(Mandatory))]
    public async Task OnlyAChunkThatTheMandatoryFilterWouldFindCanBeAdded(
        string metadata, MongoDBSearchFilter mandatory, bool accepted)
    {
        var embeddings = new RecordingEmbeddingGenerator();
        var rag = new MongoDBRetriever(
            LazyCollection.Create(), embeddings, new MongoDBRetrieverOptions { MandatoryFilter = mandatory });
        string[] pair = metadata.Split('=');
        var chunk = new MongoDBChunk
        {
            Id = "a",
            SourceId = "manual",
            Text = "text",
            Metadata = new Dictionary<string, BsonValue> { [pair[0]] = pair[1] },
        };

        if (accepted)
        {
            await Assert.ThrowsAsync<MongoDBUnavailableException>(() => rag.AddChunksAsync([chunk]));
        }
        else
        {
            ArgumentException refused = await Assert.ThrowsAsync<ArgumentException>(() => rag.AddChunksAsync([chunk]));
            Assert.Contains("MandatoryFilter", refused.Message, StringComparison.Ordinal);
            Assert.Equal(0, embeddings.Started);
        }
    }

    [Fact]
    public async Task ATenantIsGivenExactlyWhenTheRetrieverIsLimitedToOne()
    {
        MongoDBRetriever limited = Retriever(tenantField: "tenant_id");
        MongoDBRetriever open = Retriever();

        await Assert.ThrowsAsync<ArgumentException>(() => limited.AddChunksAsync([Chunk()]));
        await Assert.ThrowsAsync<ArgumentException>(() => limited.DeleteSourceAsync("manual"));
        await Assert.ThrowsAsync<ArgumentException>(() => limited.DeleteSourceAsync("manual", tenantId: " "));
        await Assert.ThrowsAsync<ArgumentException>(() => open.AddChunksAsync([Chunk()], tenantId: "tenant-a"));
        await Assert.ThrowsAsync<ArgumentException>(() => open.DeleteSourceAsync("manual", tenantId: "tenant-a"));
        await Assert.ThrowsAsync<ArgumentException>(() => open.DeleteSourceAsync(" "));
        await Assert.ThrowsAsync<ArgumentException>(() => limited.ReplaceSourceAsync("manual", [Chunk()]));
        await Assert.ThrowsAsync<ArgumentException>(() => open.ReplaceSourceAsync("manual", [Chunk()], tenantId: "tenant-a"));
        await Assert.ThrowsAsync<ArgumentException>(() => open.ReplaceSourceAsync(" ", [Chunk()]));
    }

    [Fact]
    public async Task ASourceNameIsRefusedWhenThereIsNoFieldForIt()
    {
        var rag = new MongoDBRetriever(
            LazyCollection.Create(),
            new RecordingEmbeddingGenerator(),
            new MongoDBRetrieverOptions { SourceNameFieldName = null });

        await Assert.ThrowsAsync<ArgumentException>(
            () => rag.AddChunksAsync([new MongoDBChunk { Id = "a", SourceId = "manual", Text = "text", SourceName = "Manual" }]));
    }

    [Fact]
    public async Task NothingIsDoneForNoChunks()
    {
        var embeddings = new RecordingEmbeddingGenerator();

        await Retriever(embeddings).AddChunksAsync([]);

        Assert.Equal(0, embeddings.Started);
    }

    // Nothing to replace it with is more likely a file that could not be read than an empty document.
    [Fact]
    public async Task ASourceIsReplacedOnlyWithChunksOfItsOwn()
    {
        var embeddings = new RecordingEmbeddingGenerator();
        MongoDBRetriever rag = Retriever(embeddings);

        ArgumentException none = await Assert.ThrowsAsync<ArgumentException>(() => rag.ReplaceSourceAsync("manual", []));
        Assert.Contains("DeleteSourceAsync", none.Message, StringComparison.Ordinal);
        ArgumentException other = await Assert.ThrowsAsync<ArgumentException>(
            () => rag.ReplaceSourceAsync("manual", [Chunk(), Chunk(id: "b", source: "Manual")]));
        Assert.Contains("'b'", other.Message, StringComparison.Ordinal);
        Assert.Equal(0, embeddings.Started);
    }

    [Fact]
    public async Task AnUnreachableServerIsReportedAsUnavailable()
    {
        await Assert.ThrowsAsync<MongoDBUnavailableException>(() => Retriever().ReplaceSourceAsync("manual", [Chunk()]));
        await Assert.ThrowsAsync<MongoDBUnavailableException>(() => Retriever().AddChunksAsync([Chunk()]));
        await Assert.ThrowsAsync<MongoDBUnavailableException>(() => Retriever().DeleteSourceAsync("manual"));
    }

    private static MongoDBChunk Chunk(
        string id = "a", string source = "manual", string text = "text", string? metadata = null) =>
        new()
        {
            Id = id,
            SourceId = source,
            Text = text,
            Metadata = metadata is null ? null : new Dictionary<string, BsonValue> { [metadata] = "value" },
        };

    private static MongoDBRetriever Retriever(RecordingEmbeddingGenerator? embeddings = null, string? tenantField = null) =>
        new(
            LazyCollection.Create(),
            embeddings ?? new RecordingEmbeddingGenerator(),
            new MongoDBRetrieverOptions { TenantFieldName = tenantField });
}
