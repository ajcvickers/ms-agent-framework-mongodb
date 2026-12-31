using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>What a scope may say, checked without a server. <see cref="MongoDBMemoryScopeReachTests"/> checks what it reaches.</summary>
public sealed class MongoDBMemoryScopeTests
{
    [Fact]
    public void AScopeReachesNoMoreThanItNamesUnlessAskedTo()
    {
        var scope = new MongoDBMemoryScope { ApplicationId = "app" };

        Assert.Equal((false, false, false), (scope.AnyUser, scope.AnyAgent, scope.AnyTenant));
    }

    [Fact]
    public void NamingAnIdentityAndAskingForAnyOfThemIsAContradiction()
    {
        AssertRejected("AnyUser", () => new MongoDBMemoryScope { ApplicationId = "app", UserId = "user", AnyUser = true });
        AssertRejected("AnyAgent", () => new MongoDBMemoryScope { ApplicationId = "app", AgentId = "agent", AnyAgent = true });
        AssertRejected("AnyTenant", () => new MongoDBMemoryScope
        {
            ApplicationId = "app",
            TenantId = "tenant",
            AnyTenant = true,
        });
        // In the other order too.
        AssertRejected("AnyUser", () => new MongoDBMemoryScope { ApplicationId = "app", AnyUser = true, UserId = "user" });
        AssertRejected("AnyAgent", () => new MongoDBMemoryScope { ApplicationId = "app", AnyAgent = true, AgentId = "agent" });
        AssertRejected("AnyTenant", () => new MongoDBMemoryScope { ApplicationId = "app", AnyTenant = true, TenantId = "tenant" });

        // Not a contradiction: this asks for nothing.
        _ = new MongoDBMemoryScope
        {
            ApplicationId = "app",
            AgentId = "agent",
            UserId = "user",
            TenantId = "tenant",
            AnyUser = false,
            AnyAgent = false,
            AnyTenant = false,
        };

        static void AssertRejected(string property, Func<MongoDBMemoryScope> create) =>
            Assert.Contains(
                property, Assert.Throws<ArgumentException>(create).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnotherSessionKeepsWhatTheScopeReaches()
    {
        MongoDBMemoryScope any =
            new MongoDBMemoryScope { ApplicationId = "app", AnyUser = true, AnyAgent = true, AnyTenant = true }.WithSession("session");
        MongoDBMemoryScope one = new MongoDBMemoryScope { ApplicationId = "app", AnyAgent = true }.WithSession("session");

        Assert.Equal((true, true, true), (any.AnyUser, any.AnyAgent, any.AnyTenant));
        Assert.Equal((false, true, false), (one.AnyUser, one.AnyAgent, one.AnyTenant));
    }

    [Fact]
    public void ANameIsTrimmedAndCannotBeBlankAndASessionIsKeptAsItIs()
    {
        var scope = new MongoDBMemoryScope
        {
            ApplicationId = " app ",
            AgentId = " agent ",
            UserId = " user ",
            TenantId = " tenant ",
            SessionId = " session ",
        };

        Assert.Equal(
            ("app", "agent", "user", "tenant", " session "),
            (scope.ApplicationId, scope.AgentId, scope.UserId, scope.TenantId, scope.SessionId));
        Assert.Throws<ArgumentException>("ApplicationId", static () => new MongoDBMemoryScope { ApplicationId = " " });
        Assert.Throws<ArgumentException>("AgentId", static () => new MongoDBMemoryScope { AgentId = "" });
        Assert.Throws<ArgumentException>("UserId", static () => new MongoDBMemoryScope { UserId = " " });
        Assert.Throws<ArgumentException>("TenantId", static () => new MongoDBMemoryScope { TenantId = " " });
        Assert.Throws<ArgumentException>("SessionId", static () => new MongoDBMemoryScope { SessionId = " " });
    }

    // Its filter would match memories of no one in particular. A tenant or a session alone does not say whose they are.
    [Fact]
    public async Task AScopeThatNamesNoOneIsRefusedBeforeAnythingIsSent()
    {
        FaultInjector injector = FaultInjector.Over(LazyCollection.Create());
        var embeddings = new RecordingEmbeddingGenerator();
        var provider = new MongoDBMemoryProvider(
            injector.Collection, embeddings, new MongoDBMemoryProviderOptions { ApplicationId = "app" });
        var named = new MongoDBMemoryScope { ApplicationId = "app" };

        foreach (MongoDBMemoryScope scope in new MongoDBMemoryScope[]
        {
            new(),
            new() { TenantId = "tenant", SessionId = "session" },
            new() { AnyUser = true, AnyAgent = true, AnyTenant = true },
        })
        {
            await RefusedAsync(() => provider.StoreAsync([new ChatMessage(ChatRole.User, "blue")], scope));
            await RefusedAsync(() => provider.SearchAsync("blue", scope));
            await RefusedAsync(() => provider.ListAsync(scope));
            await RefusedAsync(() => provider.DeleteByIdAsync("id", scope));
            await RefusedAsync(() => provider.DeleteByMessageIdAsync(["id"], scope));
            await RefusedAsync(() => provider.ClearAsync(scope));
            Assert.Throws<ArgumentException>(() => new MongoDBMemoryProvider.State(scope));
            Assert.Throws<ArgumentException>(() => new MongoDBMemoryProvider.State(named, scope));
        }

        Assert.Empty(embeddings.Calls);
        Assert.Empty(injector.Calls);

        static Task RefusedAsync(Func<Task> call) => Assert.ThrowsAsync<ArgumentException>(call);
    }

    public static TheoryData<string> AnyProperties => ["AnyUser", "AnyAgent", "AnyTenant"];

    // A memory belongs to someone. Storing it under "any user" would drop the question of whose it is.
    [Theory]
    [MemberData(nameof(AnyProperties))]
    public async Task NothingIsStoredUnderAnyUserAgentOrTenant(string property)
    {
        var scope = new MongoDBMemoryScope
        {
            ApplicationId = "app",
            AnyUser = property == "AnyUser",
            AnyAgent = property == "AnyAgent",
            AnyTenant = property == "AnyTenant",
        };
        FaultInjector injector = FaultInjector.Over(LazyCollection.Create());
        var embeddings = new RecordingEmbeddingGenerator();
        var provider = new MongoDBMemoryProvider(
            injector.Collection, embeddings, new MongoDBMemoryProviderOptions { ApplicationId = "app" });

        ArgumentException direct = await Assert.ThrowsAsync<ArgumentException>(
            () => provider.StoreAsync([new ChatMessage(ChatRole.User, "blue")], scope));
        ArgumentException state =
            Assert.Throws<ArgumentException>(() => new MongoDBMemoryProvider.State(scope));

        Assert.Contains(property, direct.Message, StringComparison.Ordinal);
        Assert.Contains(property, state.Message, StringComparison.Ordinal);
        Assert.Empty(embeddings.Calls);
        Assert.Empty(injector.Calls);
        // Searching under it is what it is for.
        Assert.Same(scope, new MongoDBMemoryProvider.State(new MongoDBMemoryScope { ApplicationId = "app" }, scope).SearchScope);
    }
}
