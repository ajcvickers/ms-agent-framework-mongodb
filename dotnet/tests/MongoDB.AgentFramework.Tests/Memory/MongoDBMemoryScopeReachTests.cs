using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// Whose memories a scope reaches, in the list, delete and search calls an application makes itself (ABX-110). A value the
/// scope leaves out matches only memories stored without one, so forgetting the user does not return everyone's.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
public sealed class MongoDBMemoryScopeReachTests : MemoryRealServerTestBase
{
    // Each memory's text names what it was stored under.
    private static readonly (string Text, MongoDBMemoryScope Scope)[] Memories =
    [
        ("app", new("app")),
        ("app user", new("app", userId: "user")),
        ("app other-user", new("app", userId: "other-user")),
        ("app agent user", new("app", "agent", "user")),
        ("app user tenant", new("app", userId: "user", tenantId: "tenant")),
        ("user", new(userId: "user")),
        ("other-app user", new("other-app", userId: "user")),
    ];

    public static TheoryData<string, string[]> Reaches => new()
    {
        { "app", ["app"] },
        { "app + any user", ["app", "app other-user", "app user"] },
        { "app user", ["app user"] },
        { "app user + any agent", ["app agent user", "app user"] },
        { "app user + any tenant", ["app user", "app user tenant"] },
        { "app user + any agent, tenant", ["app agent user", "app user", "app user tenant"] },
        { "user", ["user"] },
    };

    private static MongoDBMemoryScope Scope(string name) => name switch
    {
        "app" => new("app"),
        "app + any user" => new("app") { AnyUser = true },
        "app user" => new("app", userId: "user"),
        "app user + any agent" => new("app", userId: "user") { AnyAgent = true },
        "app user + any tenant" => new("app", userId: "user") { AnyTenant = true },
        "app user + any agent, tenant" => new("app", userId: "user") { AnyAgent = true, AnyTenant = true },
        "user" => new(userId: "user"),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(Reaches))]
    public async Task AListReturnsOnlyWhatTheScopeReaches(string scope, string[] expected)
    {
        MongoDBMemoryProvider provider = await StoreAllAsync();

        MongoDBMemoryMetadataPage page = await provider.ListAsync(Scope(scope));

        Dictionary<string, string> texts = (await AllDocumentsAsync())
            .ToDictionary(document => document["_id"].AsString, document => document["content"].AsString);
        Assert.Equal(expected, page.Items.Select(item => texts[item.MemoryId]).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("app user", new[] { "app user" })]
    [InlineData("app user + any agent, tenant", new[] { "app agent user", "app user", "app user tenant" })]
    public async Task ClearingAUserDeletesOnlyWhatTheScopeReaches(string scope, string[] expected)
    {
        MongoDBMemoryProvider provider = await StoreAllAsync();

        Assert.Equal(expected.Length, await provider.ClearUserAsync(Scope(scope)));

        Assert.Equal(
            Memories.Select(memory => memory.Text).Except(expected).Order(StringComparer.Ordinal), await TextsAsync());
    }

    [Fact]
    public async Task ClearingASessionOfNoUserLeavesEveryUsersSessionOfThatName()
    {
        MongoDBMemoryProvider provider = CreateProvider();
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "nobody")], new("app", sessionId: "s"));
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "somebody")], new("app", userId: "user", sessionId: "s"));

        Assert.Equal(1, await provider.ClearSessionAsync("s", new("app")));

        Assert.Equal(["somebody"], await TextsAsync());
    }

    [Fact]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task ASearchReturnsOnlyWhatTheScopeReaches()
    {
        await PrepareAsync();
        MongoDBMemoryProvider provider = CreateProvider();
        await EnsureQueryableIndexAsync(provider);
        await StoreAllAsync();
        // Every memory of the application is searchable, so one that is missing below was left out.
        Assert.Equal(5, (await SearchUntilAsync(
            provider, "q", new("app") { AnyUser = true, AnyAgent = true, AnyTenant = true }, expected: 5, maxResults: 10)).Count);
        await SearchUntilAsync(provider, "q", new(userId: "user"));
        await SearchUntilAsync(provider, "q", new("other-app", userId: "user"));

        foreach ((string scope, string[] expected) in Reaches.Select(row => row.Data))
        {
            IReadOnlyList<MongoDBMemorySearchResult> results =
                await provider.SearchAsync("q", Scope(scope), maxResults: 10, exact: true);
            Assert.Equal(expected, results.Select(result => result.Message.Text).Order(StringComparer.Ordinal));
        }
    }

    private async Task<MongoDBMemoryProvider> StoreAllAsync()
    {
        MongoDBMemoryProvider provider = CreateProvider();
        foreach ((string text, MongoDBMemoryScope scope) in Memories)
        {
            await provider.StoreAsync([new ChatMessage(ChatRole.User, text)], scope);
        }

        return provider;
    }

    private async Task<IEnumerable<string>> TextsAsync() =>
        (await AllDocumentsAsync()).Select(document => document["content"].AsString).Order(StringComparer.Ordinal);
}
