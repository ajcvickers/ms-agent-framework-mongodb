using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>A message without an id is the same memory whenever the same author says the same thing in the same scope.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
public sealed class MongoDBMemoryRepeatTests : MemoryRealServerTestBase
{
    private static readonly MongoDBMemoryScope Scope = new() { ApplicationId = "app", UserId = "u", SessionId = "s" };

    private static MongoDBMemoryProviderOptions Keeping(TimeSpan? retention) => new() { NumCandidates = 10, Retention = retention };

    [Fact]
    public async Task ARepeatIsStoredOnceByAnyProvider()
    {
        MongoDBMemoryProvider first = CreateProvider();
        MongoDBMemoryProvider second = CreateProvider();
        ChatMessage[] messages = [new(ChatRole.User, "where is my order?"), new(ChatRole.User, "where is my order?")];

        Assert.Equal(1, await first.StoreAsync(messages, Scope));
        Assert.Equal(0, await second.StoreAsync(messages, Scope));

        Assert.Single(await AllDocumentsAsync());
    }

    [Fact]
    public async Task AnotherScopeRoleAuthorOrTextIsAnotherMemory()
    {
        MongoDBMemoryProvider provider = CreateProvider();
        await provider.StoreAsync([new(ChatRole.User, "ok")], Scope);

        Assert.Equal(1, await provider.StoreAsync([new(ChatRole.User, "ok")], Scope.WithSession("other")));
        Assert.Equal(1, await provider.StoreAsync([new(ChatRole.Assistant, "ok")], Scope));
        Assert.Equal(1, await provider.StoreAsync([new(ChatRole.User, "ok") { AuthorName = "Ada" }], Scope));
        Assert.Equal(1, await provider.StoreAsync([new(ChatRole.User, "OK")], Scope));
        Assert.Equal(1, await provider.StoreAsync([new(ChatRole.User, "ok") { MessageId = "m" }], Scope));

        Assert.Equal(6, (await AllDocumentsAsync()).Count);
    }

    // The session id is whatever the client sends. It must not be able to spell another tenant's scope.
    [Fact]
    public async Task ASessionIdCannotImitateAnotherTenant()
    {
        MongoDBMemoryProvider provider = CreateProvider();
        ChatMessage[] messages = [new(ChatRole.User, "ok") { MessageId = "m" }];

        await provider.StoreAsync(messages, new() { ApplicationId = "app", UserId = "u", SessionId = "s|tenant_id=t" });
        Assert.Equal(1, await provider.StoreAsync(messages, new()
        {
            ApplicationId = "app",
            UserId = "u",
            SessionId = "s",
            TenantId = "t",
        }));
    }

    [Fact]
    public async Task ARepeatIsKeptForAsLongAsANewMemory()
    {
        MongoDBMemoryProvider provider = CreateProvider(options: Keeping(TimeSpan.FromDays(10)));
        await provider.StoreAsync([new(ChatRole.User, "I ride a gravel bike"), new(ChatRole.User, "said once")], Scope);
        DateTime soon = DateTime.UtcNow.AddMinutes(1);
        await Collection.UpdateManyAsync(
            FilterDefinition<BsonDocument>.Empty, Builders<BsonDocument>.Update.Set("expires_at", soon));

        await provider.StoreAsync([new(ChatRole.User, "I ride a gravel bike")], Scope);

        Assert.True(await ExpiresAsync("I ride a gravel bike") > DateTime.UtcNow.AddDays(9));
        Assert.True(await ExpiresAsync("said once") < DateTime.UtcNow.AddDays(1));
    }

    [Fact]
    public async Task ARepeatNeverShortensHowLongAMemoryIsKept()
    {
        MongoDBMemoryProvider forGood = CreateProvider(options: Keeping(null));
        MongoDBMemoryProvider longer = CreateProvider(options: Keeping(TimeSpan.FromDays(100)));
        MongoDBMemoryProvider shorter = CreateProvider(options: Keeping(TimeSpan.FromDays(1)));
        await forGood.StoreAsync([new(ChatRole.User, "for good")], Scope);
        await longer.StoreAsync([new(ChatRole.User, "longer")], Scope);

        await shorter.StoreAsync([new(ChatRole.User, "for good"), new(ChatRole.User, "longer")], Scope);

        Assert.False((await AllDocumentsAsync()).Single(static d => d["content"] == "for good").Contains("expires_at"));
        Assert.True(await ExpiresAsync("longer") > DateTime.UtcNow.AddDays(99));
    }

    [Fact]
    public async Task ARunLeavesNothingInTheSession()
    {
        MongoDBMemoryProvider provider = CreateProvider(scope: Scope);
        var agent = new ChatClientAgent(
            new ScriptedChatClient(new ChatResponse(new ChatMessage(ChatRole.Assistant, "a nice bike"))),
            new ChatClientAgentOptions { AIContextProviders = [provider] });
        AgentSession session = await agent.CreateSessionAsync();

        await agent.RunAsync("my bike", session);

        Assert.Empty(provider.StateKeys);
        Assert.False(session.StateBag.Serialize().TryGetProperty("mongodb_memory_pending_batches", out _));
        Assert.Single(await AllDocumentsAsync());
    }

    private async Task<DateTime> ExpiresAsync(string content) =>
        (await AllDocumentsAsync()).Single(d => d["content"] == content)["expires_at"].ToUniversalTime();
}
