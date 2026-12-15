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
    public void OptionsRejectVectorPathThatOverlapsCanonicalField(string path)
    {
        var options = new MongoDBMemoryProviderOptions { VectorFieldName = path };

        Assert.Throws<MongoDBConfigurationException>(options.Validate);
    }

    [Fact]
    public void DiagnoseEmptySearchDefaultsToOffAndValidatesWhenOn()
    {
        Assert.False(new MongoDBMemoryProviderOptions().DiagnoseEmptySearch);

        var options = new MongoDBMemoryProviderOptions { DiagnoseEmptySearch = true };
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
    }

    [Fact]
    public void OptionsRejectInvalidAnnCandidateCount()
    {
        var options = new MongoDBMemoryProviderOptions
        {
            MaxResults = 10,
            NumCandidates = 9,
        };

        Assert.Throws<MongoDBConfigurationException>(() => options.Validate());
    }

    [Fact]
    public void ConstructorUsesPublicContextContractWithoutContactingMongoDB()
    {
        var injector = FaultInjector.Over(LazyCollection.Create());
        var provider = new MongoDBMemoryProvider(
            injector.Collection,
            new FakeEmbeddingGenerator(),
            3,
            _ => new MongoDBMemoryProvider.State(
                new MongoDBMemoryScope(userId: "user-a")));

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
