using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;

namespace MongoDB.AgentFramework.Tests.Memory;

public sealed class MongoDBMemoryConfigurationTests
{
    [Theory]
    [InlineData("content")]
    [InlineData("content.embedding")]
    [InlineData("user_id.vector")]
    [InlineData("tenant_id")]
    [InlineData("schema_version")]
    public void OptionsRejectVectorPathThatOverlapsCanonicalField(string path)
    {
        var options = new MongoDBMemoryProviderOptions { ApplicationId = "app", VectorFieldName = path };

        Assert.Throws<MongoDBConfigurationException>(options.Validate);
    }

    [Fact]
    public void AScopeReadsItsIdentitiesAsASessionIdentityDoes()
    {
        // The framework hook stores under a MongoDBSessionIdentity. A scope built from the same strings must reach it.
        var identity = new MongoDBSessionIdentity(" session ", " user ", " tenant ");

        var scope = new MongoDBMemoryScope(" app ", " agent ", " user ", " session ", " tenant ");

        Assert.Equal(
            (identity.SessionId, identity.UserId, identity.TenantId, "app", "agent"),
            (scope.SessionId, scope.UserId, scope.TenantId, scope.ApplicationId, scope.AgentId));
    }

    [Fact]
    public void DiagnoseEmptySearchDefaultsToOffAndValidatesWhenOn()
    {
        Assert.False(new MongoDBMemoryProviderOptions().DiagnoseEmptySearch);

        var options = new MongoDBMemoryProviderOptions { ApplicationId = "app", DiagnoseEmptySearch = true };
        options.Validate();

        Assert.True(options.DiagnoseEmptySearch);
    }

    [Fact]
    public void ScopeRequiresDurableIdentity()
    {
        Assert.Throws<MongoDBConfigurationException>(
            () => new MongoDBMemoryScope());
        Assert.Throws<MongoDBConfigurationException>(
            () => new MongoDBMemoryScope(userId: " "));
        // Everyone's memories in a tenant are not one durable identity.
        Assert.Throws<MongoDBConfigurationException>(
            () => new MongoDBMemoryScope(tenantId: "tenant"));
        Assert.Throws<MongoDBConfigurationException>(
            () => new MongoDBMemoryScope(userId: "user", tenantId: " "));
    }

    [Fact]
    public void AScopeWithAnotherSessionKeepsEverythingElse()
    {
        MongoDBMemoryScope scope =
            new MongoDBMemoryScope("app", "agent", "user", "session", "tenant").WithSession("other");

        Assert.Equal(
            ("app", "agent", "user", "other", "tenant"),
            (scope.ApplicationId, scope.AgentId, scope.UserId, scope.SessionId, scope.TenantId));
    }

    [Fact]
    public void StateTakesTheStorageScopeFirstAndSearchesItByDefault()
    {
        var storage = new MongoDBMemoryScope("app", userId: "user", sessionId: "session");
        var search = new MongoDBMemoryScope("app", userId: "user");

        var both = new MongoDBMemoryProvider.State(storage, search);
        var one = new MongoDBMemoryProvider.State(storage);

        Assert.Same(storage, both.StorageScope);
        Assert.Same(search, both.SearchScope);
        Assert.Same(storage, one.SearchScope);
    }

    [Fact]
    public void OptionsSayWhoseMemoriesTheseAreInExactlyOneWay()
    {
        static MongoDBMemoryProvider.State Factory(AgentSession? session) => new(new MongoDBMemoryScope("app"));

        AssertRejected(new MongoDBMemoryProviderOptions());
        AssertRejected(new MongoDBMemoryProviderOptions { AgentId = "agent" });
        AssertRejected(new MongoDBMemoryProviderOptions { ApplicationId = " " });
        AssertRejected(new MongoDBMemoryProviderOptions { ApplicationId = "app", AgentId = " " });
        AssertRejected(new MongoDBMemoryProviderOptions { ApplicationId = "app", StateFactory = Factory });
        AssertRejected(new MongoDBMemoryProviderOptions { AgentId = "agent", StateFactory = Factory });
        new MongoDBMemoryProviderOptions { ApplicationId = "app", AgentId = "agent" }.Validate();
        new MongoDBMemoryProviderOptions { StateFactory = Factory }.Validate();

        static void AssertRejected(MongoDBMemoryProviderOptions options) =>
            Assert.Throws<MongoDBConfigurationException>(options.Validate);
    }

    [Fact]
    public void OptionsRejectInvalidAnnCandidateCount()
    {
        var options = new MongoDBMemoryProviderOptions
        {
            ApplicationId = "app",
            MaxResults = 10,
            NumCandidates = 9,
        };

        Assert.Throws<MongoDBConfigurationException>(() => options.Validate());
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(1.01)]
    [InlineData(double.NaN)]
    public void OptionsRejectAMinimumScoreNoMemoryOrEveryMemoryWouldPass(double minScore) =>
        Assert.Contains(
            "MinScore",
            Assert.Throws<MongoDBConfigurationException>(
                new MongoDBMemoryProviderOptions { ApplicationId = "app", MinScore = minScore }.Validate).Message,
            StringComparison.Ordinal);

    [Fact]
    public void ConstructorUsesPublicContextContractWithoutContactingMongoDB()
    {
        var injector = FaultInjector.Over(LazyCollection.Create());
        var provider = new MongoDBMemoryProvider(
            injector.Collection,
            new FakeEmbeddingGenerator(),
            new MongoDBMemoryProviderOptions { ApplicationId = "app", VectorDimensions = 3 });

        Assert.IsAssignableFrom<AIContextProvider>(provider);
        Assert.Empty(injector.Calls);
    }

    private sealed class FakeEmbeddingGenerator :
        IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Construction generated embeddings.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
