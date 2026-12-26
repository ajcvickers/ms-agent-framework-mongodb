using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>What <see cref="MongoDBRetrieverIndexManager"/> needs to be told before it can do anything.</summary>
public sealed class MongoDBRetrieverIndexManagerLifecycleTests
{
    [Fact]
    public void ConstructorRequiresAtLeastOneDefinition()
    {
        MongoDBConfigurationException exception = Assert.Throws<MongoDBConfigurationException>(
            () => new MongoDBRetrieverIndexManager(LazyCollection.Create()));

        Assert.Contains("vectorDefinition", exception.Message);
    }

    [Fact]
    public async Task GetVectorSearchIndexThrowsConfigurationWhenNotConfigured()
    {
        MongoDBRetrieverIndexManager manager = new(
            LazyCollection.Create(),
            searchDefinition: new MongoDBSearchIndexDefinition("facade_search", ["text"]));

        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => manager.GetVectorSearchIndexAsync());
    }

    [Fact]
    public async Task GetSearchIndexThrowsConfigurationWhenNotConfigured()
    {
        MongoDBRetrieverIndexManager manager = new(
            LazyCollection.Create(),
            vectorDefinition: new MongoDBVectorSearchIndexDefinition("facade_vector", "embedding", 3));

        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => manager.GetSearchIndexAsync());
    }

    [Fact]
    public async Task ValidateHybridRequiresBothDefinitionsConfigured()
    {
        MongoDBRetrieverIndexManager manager = new(
            LazyCollection.Create(),
            new MongoDBVectorSearchIndexDefinition("facade_vector", "embedding", 3));

        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => manager.ValidateHybridAsync());
    }
}
