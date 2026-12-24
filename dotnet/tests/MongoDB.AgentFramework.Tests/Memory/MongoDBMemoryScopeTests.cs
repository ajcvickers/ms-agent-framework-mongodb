using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>What a scope may say, checked without a server. <see cref="MongoDBMemoryScopeReachTests"/> checks what it reaches.</summary>
public sealed class MongoDBMemoryScopeTests
{
    [Fact]
    public void AScopeReachesNoMoreThanItNamesUnlessAskedTo()
    {
        var scope = new MongoDBMemoryScope("app");

        Assert.Equal((false, false, false), (scope.AnyUser, scope.AnyAgent, scope.AnyTenant));
    }

    [Fact]
    public void NamingAnIdentityAndAskingForAnyOfThemIsAContradiction()
    {
        AssertRejected("AnyUser", () => new MongoDBMemoryScope("app", userId: "user") { AnyUser = true });
        AssertRejected("AnyAgent", () => new MongoDBMemoryScope("app", agentId: "agent") { AnyAgent = true });
        AssertRejected("AnyTenant", () => new MongoDBMemoryScope("app", tenantId: "tenant") { AnyTenant = true });

        // Not a contradiction: this asks for nothing.
        _ = new MongoDBMemoryScope("app", "agent", "user", tenantId: "tenant") { AnyUser = false, AnyAgent = false, AnyTenant = false };

        static void AssertRejected(string property, Func<MongoDBMemoryScope> create) =>
            Assert.Contains(
                property, Assert.Throws<MongoDBConfigurationException>(create).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnotherSessionKeepsWhatTheScopeReaches()
    {
        MongoDBMemoryScope any =
            new MongoDBMemoryScope("app") { AnyUser = true, AnyAgent = true, AnyTenant = true }.WithSession("session");
        MongoDBMemoryScope one = new MongoDBMemoryScope("app") { AnyAgent = true }.WithSession("session");

        Assert.Equal((true, true, true), (any.AnyUser, any.AnyAgent, any.AnyTenant));
        Assert.Equal((false, true, false), (one.AnyUser, one.AnyAgent, one.AnyTenant));
    }

    public static TheoryData<string> AnyProperties => ["AnyUser", "AnyAgent", "AnyTenant"];

    // A memory belongs to someone. Storing it under "any user" would drop the question of whose it is.
    [Theory]
    [MemberData(nameof(AnyProperties))]
    public async Task NothingIsStoredUnderAnyUserAgentOrTenant(string property)
    {
        var scope = new MongoDBMemoryScope("app")
        {
            AnyUser = property == "AnyUser",
            AnyAgent = property == "AnyAgent",
            AnyTenant = property == "AnyTenant",
        };
        FaultInjector injector = FaultInjector.Over(LazyCollection.Create());
        var embeddings = new RecordingEmbeddingGenerator();
        var provider = new MongoDBMemoryProvider(
            injector.Collection, embeddings, 3, new MongoDBMemoryProviderOptions { ApplicationId = "app" });

        MongoDBConfigurationException direct = await Assert.ThrowsAsync<MongoDBConfigurationException>(
            () => provider.StoreAsync([new ChatMessage(ChatRole.User, "blue")], scope));
        MongoDBConfigurationException state =
            Assert.Throws<MongoDBConfigurationException>(() => new MongoDBMemoryProvider.State(scope));

        Assert.Contains(property, direct.Message, StringComparison.Ordinal);
        Assert.Contains(property, state.Message, StringComparison.Ordinal);
        Assert.Empty(embeddings.Calls);
        Assert.Empty(injector.Calls);
        // Searching under it is what it is for.
        Assert.Same(scope, new MongoDBMemoryProvider.State(new MongoDBMemoryScope("app"), scope).SearchScope);
    }
}
