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

    /// <summary>
    /// Whether <c>updateSearchIndex</c> replaces the definition of a <c>vectorSearch</c> index. Atlas Local 8.3.2 (mongot
    /// 1.69.0) rejects it every time (code 2, '"mappings" is required': it validates the new definition as a
    /// <c>search</c> index); Atlas Local 9.0.9 (mongot 1.80.0) accepts it; real Atlas accepts it.
    /// </summary>
    public bool AcceptsVectorSearchIndexUpdate => MongoTestEnvironment.IsExternalDeployment || Major >= 9;

    public static Task<TestServerVersion> GetAsync() => s_current.Value;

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
