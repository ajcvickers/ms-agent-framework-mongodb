using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
[FreshDatabase("Its tests create and wait for a vector search index.")]
public sealed class MongoDBMemoryIntegrationTests : MemoryRealServerTestBase
{
    [Fact]
    public async Task StoreSearchAndScopedCleanupOnConfiguredDeployment()
    {
        var provider = new MongoDBMemoryProvider(
            Db.Client,
            Db.Name,
            CollectionName,
            new RecordingEmbeddingGenerator(),
            Dimensions,
            _ => new MongoDBMemoryProvider.State(
                new MongoDBMemoryScope("integration-memory", userId: "user-a")),
            new MongoDBMemoryProviderOptions { NumCandidates = 10 });
        var other = new MongoDBMemoryProvider(
            Db.Client,
            Db.Name,
            CollectionName,
            new RecordingEmbeddingGenerator(),
            Dimensions,
            _ => new MongoDBMemoryProvider.State(
                new MongoDBMemoryScope("integration-memory", userId: "user-b")),
            new MongoDBMemoryProviderOptions { NumCandidates = 10 });
        try
        {
            await provider.StoreAsync(
                [new ChatMessage(ChatRole.User, "Remember that blue is preferred.")],
                new MongoDBMemoryScope(
                    "integration-memory",
                    userId: "user-a",
                    sessionId: "session-a"));
            await other.StoreAsync(
                [new ChatMessage(ChatRole.User, "Cross-tenant blue must not be returned.")],
                new MongoDBMemoryScope(
                    "integration-memory",
                    userId: "user-b",
                    sessionId: "session-b"));
            await EnsureQueryableIndexAsync(provider);

            // The index catches up asynchronously: wait until BOTH users' memories are searchable, then search as
            // user-a again (exact, as the original did) so a leak of user-b's document could show.
            var scopeA = new MongoDBMemoryScope("integration-memory", userId: "user-a");
            var scopeB = new MongoDBMemoryScope("integration-memory", userId: "user-b");
            Assert.NotEmpty(await SearchUntilAsync(provider, "blue", scopeA, maxResults: 10));
            Assert.NotEmpty(await SearchUntilAsync(other, "blue", scopeB, maxResults: 10));
            IReadOnlyList<MongoDBMemorySearchResult> results =
                await provider.SearchAsync("blue", scopeA, maxResults: 10, exact: true);

            Assert.Single(results);
            Assert.Equal(
                "Remember that blue is preferred.",
                results[0].Message.Text);
            Assert.Equal(
                1,
                await provider.ClearSessionAsync(
                    "session-a",
                    new MongoDBMemoryScope("integration-memory", userId: "user-a")));
            Assert.Equal("user-b", Assert.Single(await AllDocumentsAsync())["user_id"]);
        }
        finally
        {
            await provider.DisposeAsync();
            await other.DisposeAsync();
        }
    }
}
