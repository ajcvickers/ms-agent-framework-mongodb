using Microsoft.Extensions.Logging;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Observability;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Result mapping of stored document shapes the real server can hold: every documented <c>_id</c> type, an
/// <c>_id</c> of an unsupported type, a non-string chunk text field, and source fields that are missing or not
/// strings. The odd document is stored for real before the vector index is created and the provider maps what the
/// server returns. The score-mapping tests that need a pipeline-produced score the server cannot be made to return
/// (missing, non-numeric, non-finite, or a numeric BSON type other than double) stay on the rerank double in
/// <see cref="MongoDBRAGScoreMappingTests"/>.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag")]
[FreshDatabase("Its tests create and wait for a vector search index.")]
public sealed class MongoDBRAGMappingRealServerTests : RAGRealServerTestBase
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static BsonDocument Stored(BsonValue id, BsonValue text) =>
        new()
        {
            { "_id", id },
            { "text", text },
            { "embedding", new BsonArray(RAGChunkDocuments.QueryEmbedding.Select(value => (double)value)) },
            { "tenant_id", "tenant-a" },
        };

    private static MongoDBRAGProviderOptions Options() => new() { SearchMode = MongoDBSearchMode.VectorAnn };

    private async Task<IReadOnlyList<MongoDBRAGResult>> SearchStoredAsync(
        MongoDBRAGProviderOptions options, int expected, params BsonDocument[] documents)
    {
        await SeedAsync(documents);
        await ProvisionAsync(vector: true, search: false);
        await using MongoDBRAGProvider provider = CreateProvider(options);
        return await RAGSearchHelpers.SearchUntilCountAsync(provider, "query", expected, Deadline);
    }

    private async Task<MongoDBMappingException> SearchStoredFailingAsync(params BsonDocument[] documents)
    {
        await SeedAsync(documents);
        await ProvisionAsync(vector: true, search: false);
        await using MongoDBRAGProvider provider = CreateProvider(Options());
        return await RAGSearchHelpers.SearchUntilThrowsAsync<MongoDBMappingException>(provider, "query", Deadline);
    }

    [Theory(Timeout = 60_000)]
    [InlineData("objectId", "0123456789abcdef01234567")]
    [InlineData("int32", "42")]
    [InlineData("int64", "42")]
    [InlineData("double", "1.5")]
    public async Task EveryDocumentedIdTypeMapsToItsInvariantStringForm(string kind, string expected)
    {
        BsonValue id = kind switch
        {
            "objectId" => new ObjectId("0123456789abcdef01234567"),
            "int32" => 42,
            "int64" => 42L,
            _ => 1.5,
        };

        IReadOnlyList<MongoDBRAGResult> results = await SearchStoredAsync(Options(), 1, Stored(id, "chunk"));

        Assert.Equal(expected, Assert.Single(results).Id);
    }

    [Fact(Timeout = 60_000)]
    public async Task AnyOtherIdIsReadable()
    {
        Guid guid = Guid.NewGuid();

        IReadOnlyList<MongoDBRAGResult> results = await SearchStoredAsync(
            Options(), 3,
            Stored(new BsonBinaryData(guid, GuidRepresentation.Standard), "guid"),
            Stored(new BsonDocument { { "source", "a" }, { "part", 2 } }, "document"),
            Stored(true, "boolean"));

        Assert.Equal(guid.ToString(), Assert.Single(results, static result => result.Text == "guid").Id);
        Assert.Equal("""{ "source" : "a", "part" : 2 }""", Assert.Single(results, static result => result.Text == "document").Id);
        Assert.Equal("true", Assert.Single(results, static result => result.Text == "boolean").Id);
    }

    // One bad document must not hide the good ones from every question that finds it.
    [Fact(Timeout = 60_000)]
    public async Task ADocumentThatCannotBeReadIsLeftOut()
    {
        BsonDocument noText = Stored("no-text", "x");
        noText.Remove("text");
        var logger = new RecordingLogger<MongoDBRAGProvider>();
        await SeedAsync(noText, Stored("number", 5), Stored(BsonNull.Value, "no id"), Stored("good", "chunk"));
        await ProvisionAsync(vector: true, search: false);
        await using MongoDBRAGProvider provider = CreateProvider(Options(), logger: logger);

        IReadOnlyList<MongoDBRAGResult> results = await RAGSearchHelpers.SearchUntilCountAsync(provider, "query", 1, Deadline);

        Assert.Equal("good", Assert.Single(results).Id);
        RecordedLogEntry warning = logger.Entries.Last(static entry => entry.Message.Contains("left out", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("3", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("no-text", warning.Message, StringComparison.Ordinal);
    }

    // When nothing can be read, the configured field names are probably wrong, and an empty result would hide that.
    [Fact(Timeout = 60_000)]
    public async Task ASearchThatFindsOnlyUnreadableDocumentsFails()
    {
        MongoDBMappingException exception = await SearchStoredFailingAsync(Stored("one", 5), Stored("two", 6));

        Assert.Contains("'text' must be a string", exception.Message);
    }

    [Fact(Timeout = 60_000)]
    public async Task ASourceFieldThatIsMissingOrNotAStringMapsToNull()
    {
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            SourceNameFieldName = "name",
            SourceUrlFieldName = "url",
        };
        BsonDocument notAString = Stored("a", "t");
        notAString["name"] = 5;
        BsonDocument wellFormed = Stored("b", "t");
        wellFormed["name"] = "doc";
        wellFormed["url"] = "https://x";

        IReadOnlyList<MongoDBRAGResult> results = await SearchStoredAsync(options, 2, notAString, wellFormed);

        MongoDBRAGResult first = Assert.Single(results, result => result.Id == "a");
        MongoDBRAGResult second = Assert.Single(results, result => result.Id == "b");
        Assert.Null(first.SourceName);
        Assert.Null(first.SourceUrl);
        Assert.Equal("doc", second.SourceName);
        Assert.Equal("https://x", second.SourceUrl);
    }
}
