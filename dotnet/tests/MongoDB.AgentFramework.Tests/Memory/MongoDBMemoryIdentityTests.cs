using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// Whose memories the framework hook reads and writes when the application gives no scopes of its own: those of the
/// session's <see cref="MongoDBSessionIdentity"/>.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
[FreshDatabase("Its tests create and wait for a vector search index.")]
public sealed class MongoDBMemoryIdentityTests : MemoryRealServerTestBase
{
    [Fact]
    public async Task OneProviderRecallsAUsersOtherConversationsAndNobodyElses()
    {
        await using MongoDBMemoryProvider provider = await CreateIndexedProviderAsync();
        await RememberAsync(provider, new("first", "user-a", "tenant"), "blue mine earlier");
        await RememberAsync(provider, new("now", "user-a", "tenant"), "blue mine now");
        await RememberAsync(provider, new("first", "user-b", "tenant"), "blue other user");
        await RememberAsync(provider, new("first", "user-a", "tenant-2"), "blue other tenant");
        await RememberAsync(provider, new("first", "user-a"), "blue no tenant");
        await WaitUntilSearchableAsync(provider, 5);

        // The current conversation is left out: chat history replays it.
        Assert.Equal(["blue mine earlier"], await RecallAsync(provider, new("now", "user-a", "tenant")));
        Assert.Equal(["blue other user"], await RecallAsync(provider, new("now", "user-b", "tenant")));
        Assert.Equal(["blue other tenant"], await RecallAsync(provider, new("now", "user-a", "tenant-2")));
        // An application that forgets the tenant must not get every tenant's user of that name.
        Assert.Equal(["blue no tenant"], await RecallAsync(provider, new("now", "user-a")));

        BsonDocument stored = Assert.Single(await AllDocumentsAsync(), d => d["content"] == "blue mine earlier");
        Assert.Equal(
            ("tenant", "app", "user-a", "first"),
            (stored["tenant_id"].AsString, stored["application_id"].AsString, stored["user_id"].AsString,
                stored["session_id"].AsString));
        Assert.False(stored.Contains("agent_id"));
        Assert.False(Assert.Single(await AllDocumentsAsync(), d => d["content"] == "blue no tenant").Contains("tenant_id"));
    }

    [Fact]
    public async Task AnAgentIdKeepsOneAgentsMemoriesFromAnother()
    {
        await using MongoDBMemoryProvider sales = await CreateIndexedProviderAsync("sales");
        await using MongoDBMemoryProvider support = CreateProvider(options: Options("support"));
        await using MongoDBMemoryProvider shared = CreateProvider(options: Options(agentId: null));
        await RememberAsync(sales, new("first", "user"), "blue sales");
        await RememberAsync(support, new("first", "user"), "blue support");
        await RememberAsync(shared, new("first", "user"), "blue shared");
        await WaitUntilSearchableAsync(sales, 3);

        Assert.Equal(["blue sales"], await RecallAsync(sales, new("now", "user")));
        Assert.Equal(["blue support"], await RecallAsync(support, new("now", "user")));
        Assert.Equal(["blue shared"], await RecallAsync(shared, new("now", "user")));
    }

    private static MongoDBMemoryProviderOptions Options(string? agentId) =>
        new() { ApplicationId = "app", AgentId = agentId, MaxResults = 10 };

    private async Task<MongoDBMemoryProvider> CreateIndexedProviderAsync(string? agentId = null)
    {
        MongoDBMemoryProvider provider = CreateProvider(options: Options(agentId));
        await EnsureQueryableIndexAsync(provider);
        return provider;
    }

    private static async Task WaitUntilSearchableAsync(MongoDBMemoryProvider provider, int count) =>
        Assert.Equal(
            count,
            (await SearchUntilAsync(
                provider,
                "blue",
                new MongoDBMemoryScope("app") { AnyUser = true, AnyAgent = true, AnyTenant = true },
                expected: count,
                maxResults: 10)).Count);

    private static TestSession Session(MongoDBSessionIdentity identity)
    {
        var session = new TestSession();
        session.SetMongoDBIdentity(identity);
        return session;
    }

    private static async Task RememberAsync(MongoDBMemoryProvider provider, MongoDBSessionIdentity identity, string text) =>
        await provider.InvokedAsync(
            new AIContextProvider.InvokedContext(
                new StubAgent(), Session(identity), [new ChatMessage(ChatRole.User, text)], []),
            default);

    private static async Task<IEnumerable<string>> RecallAsync(MongoDBMemoryProvider provider, MongoDBSessionIdentity identity)
    {
        AIContext context = await provider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                Session(identity),
                new AIContext { Messages = [new ChatMessage(ChatRole.User, "blue?")] }),
            default);
        return context.Messages!.Last().Contents
            .Where(static content => content.AdditionalProperties?.ContainsKey("_memory_id") is true)
            .Select(static content => ((TextContent)content).Text)
            .Select(static text => text[(text.IndexOf(": ", StringComparison.Ordinal) + 2)..])
            .Order(StringComparer.Ordinal);
    }
}
