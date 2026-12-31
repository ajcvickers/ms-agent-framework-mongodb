using System.Text.Json;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
[FreshDatabase("Its tests create and wait for a vector search index.")]
public sealed class MongoDBMemoryContractTests : MemoryRealServerTestBase
{
    [Fact]
    public async Task LanguageNeutralScopeFiltersAreInsideVectorSearch()
    {
        string fixturePath = Path.GetFullPath(
            Path.Combine(
                AppContext.BaseDirectory,
                "..", "..", "..", "..", "..", "..",
                "tests", "fixtures", "memory", "scope-filters.json"));
        using JsonDocument fixture = JsonDocument.Parse(
            await File.ReadAllTextAsync(fixturePath));

        // One real, queryable index; every case then searches through a recording client, and the filter the server
        // received inside $vectorSearch is compared with the language-neutral expectation.
        await PrepareAsync();
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient client = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        IMongoCollection<BsonDocument> collection =
            client.GetDatabase(Db.Name).GetCollection<BsonDocument>(CollectionName);
        MongoDBMemoryProvider provider = CreateProvider(collection);
        await EnsureQueryableIndexAsync(provider);

        int checkedCases = 0;
        foreach (JsonElement item in fixture.RootElement.GetProperty("cases").EnumerateArray())
        {
            JsonElement providerScope = item.GetProperty("provider_scope");
            string? sessionId = item.GetProperty("session_id").ValueKind == JsonValueKind.Null
                ? null
                : item.GetProperty("session_id").GetString();
            var scope = new MongoDBMemoryScope
            {
                ApplicationId = Property(providerScope, "application_id"),
                AgentId = Property(providerScope, "agent_id"),
                UserId = Property(providerScope, "user_id"),
                SessionId = sessionId,
                // The shared cases restrict only what they name.
                AnyAgent = Property(providerScope, "agent_id") is null,
                AnyTenant = true,
            };
            recorder.Clear();

            await provider.SearchAsync("contract query", scope);

            // An empty result also lists the search indexes, which is an aggregate command too.
            BsonDocument aggregate = Assert.Single(
                recorder.Documents,
                document => document.GetElement(0).Name == "aggregate" && document["pipeline"][0].AsBsonDocument.Contains("$vectorSearch"));
            BsonDocument actual = aggregate["pipeline"][0]["$vectorSearch"]["filter"].AsBsonDocument;
            BsonDocument expected = BsonDocument.Parse(
                item.GetProperty("expected_filter").GetRawText());
            Assert.Equal(expected, actual);
            checkedCases++;
        }

        Assert.True(checkedCases > 0);
    }

    private static string? Property(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value)
            ? value.GetString()
            : null;
}
