using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.StoredFormat;

/// <summary>What Memory writes is what <c>Fixtures/stored</c> holds, and what it holds is found and not stored again.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
public sealed class StoredMemoryFormatTests : MemoryRealServerTestBase
{
    private static readonly MongoDBMemoryScope Scope =
        new("app", agentId: "agent", userId: "user", sessionId: "session", tenantId: "tenant");

    [Fact]
    public async Task MemoryWritesTheStoredFormat()
    {
        await using MongoDBMemoryProvider provider = Provider();

        Assert.Equal(2, await provider.StoreAsync(Messages(), Scope));

        List<BsonDocument> stored = await AllDocumentsAsync();
        StoredFixture.AssertStoredAs(
            "memory", stored.Single(static d => d.Contains("message_id")), "created_at", "expires_at");
        StoredFixture.AssertStoredAs(
            "memory-without-id", stored.Single(static d => !d.Contains("message_id")), "created_at", "expires_at");
    }

    [Fact]
    [FreshDatabase("It creates a search index.")]
    public async Task MemoryFindsStoredMemoriesAndDoesNotStoreThemAgain()
    {
        await PrepareAsync();
        await using MongoDBMemoryProvider provider = Provider();
        await EnsureQueryableIndexAsync(provider);
        await Collection.InsertManyAsync([StoredFixture.Read("memory"), StoredFixture.Read("memory-without-id")]);

        IReadOnlyList<MongoDBMemorySearchResult> found = await SearchUntilAsync(provider, "bike", Scope, expected: 2);

        Assert.Equal(
            ["I ride a gravel bike", "Noted: a gravel bike"],
            found.Select(static result => result.Message.Text).OrderBy(static text => text, StringComparer.Ordinal));
        Assert.Equal(0, await provider.StoreAsync(Messages(), Scope));
        Assert.Equal(2, (await AllDocumentsAsync()).Count);
    }

    private MongoDBMemoryProvider Provider() =>
        CreateProvider(options: new() { NumCandidates = 10, Retention = TimeSpan.FromDays(1) });

    private static ChatMessage[] Messages() =>
    [
        new(ChatRole.User, "I ride a gravel bike") { MessageId = "message-1", AuthorName = "Ada" },
        new(ChatRole.Assistant, "Noted: a gravel bike"),
    ];
}
