using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// The version of the server the integration tests run against, read once per test process from <c>buildInfo</c>
/// through a real client. The integration tests run on Atlas Local <c>latest</c> by default and on older images when
/// <c>ATLAS_LOCAL_IMAGE</c> says so, and a few behaviors differ between them; a test that asserts one of those reads the
/// version here to choose its expectation, and says in a comment which behavior it observed on which version.
/// </summary>
public sealed class TestServerVersion
{
    private static readonly Lazy<Task<TestServerVersion>> s_current = new(ReadAsync);

    private static readonly Lazy<Task<bool>> s_rankFusion = new(ProbeRankFusionAsync);

    private TestServerVersion(string text, int major, int minor)
    {
        Text = text;
        Major = major;
        Minor = minor;
    }

    /// <summary>The server's <c>buildInfo</c> version, such as <c>9.0.9</c>.</summary>
    public string Text { get; }

    public int Major { get; }

    public int Minor { get; }

    public static Task<TestServerVersion> GetAsync() => s_current.Value;

    /// <summary>
    /// Whether the server accepts <c>$rankFusion</c>, asked once per test process. Atlas Local 8.0.40 has it switched off
    /// (error 224); 8.3.2 and 9.0.9 accept it.
    /// </summary>
    public static Task<bool> SupportsRankFusionAsync() => s_rankFusion.Value;

    /// <summary>Skips a test that needs Hybrid search on a server without it (R-065).</summary>
    public static async Task SkipWithoutRankFusionAsync()
    {
        if (!await SupportsRankFusionAsync())
        {
            Assert.Skip("The server refuses $rankFusion, which Hybrid search needs (R-065).");
        }
    }

    /// <summary>
    /// Skips a test of automated embedding on a server without it. By version, not by trying: a stand-in that does not work
    /// must fail the tests. Atlas Local 8.0.40 and 8.3.11 accept an <c>autoEmbed</c> index of any model and then have no
    /// model to embed with; 9.0.9 embeds.
    /// </summary>
    public static async Task SkipWithoutAutomatedEmbeddingAsync()
    {
        TestServerVersion version = await GetAsync();
        if (version.Major < 9)
        {
            Assert.Skip($"MongoDB {version} has no automated embedding (R-079).");
        }
    }

    private static async Task<bool> ProbeRankFusionAsync()
    {
        await AtlasLocalFixture.EnsureStartedAsync();
        // Direct on purpose, as ReadAsync is: the collection does not exist and reading it creates nothing.
        using var client = new MongoClient(MongoTestEnvironment.Uri);
        var onlyOne = new BsonDocument("$limit", 1);
        BsonDocument[] stages =
        [
            new("$rankFusion", new BsonDocument("input", new BsonDocument("pipelines", new BsonDocument(
                "probe", new BsonArray { new BsonDocument("$sort", new BsonDocument("_id", 1)), onlyOne })))),
            onlyOne,
        ];
        try
        {
            using IAsyncCursor<BsonDocument> cursor = await client.GetDatabase("aftest_probe")
                .GetCollection<BsonDocument>("nothing")
                .AggregateAsync<BsonDocument>(stages);
            return true;
        }
        catch (MongoCommandException exception) when (exception.Code == 224)
        {
            return false;
        }
    }

    private static async Task<TestServerVersion> ReadAsync()
    {
        await AtlasLocalFixture.EnsureStartedAsync();
        // Direct on purpose: it reads buildInfo from admin and uses no test database, so there is nothing to share or drop.
        using var client = new MongoClient(MongoTestEnvironment.Uri);
        BsonDocument buildInfo = await client.GetDatabase("admin")
            .RunCommandAsync<BsonDocument>(new BsonDocument("buildInfo", 1));
        string text = buildInfo["version"].AsString;
        string[] parts = text.Split('.');
        return new TestServerVersion(text, int.Parse(parts[0]), int.Parse(parts[1]));
    }

    public override string ToString() => Text;
}
