using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Adversarial constructor/lifecycle tests for <see cref="MongoDBRAGIndexManager"/>'s connection-string
/// constructor: proves every argument/definition is validated entirely before an owned client is created, and
/// that an owned client created just before a later validation step fails (for example resolving the
/// database/collection) is still disposed even though no <see cref="MongoDBRAGIndexManager"/> instance is ever
/// returned to the caller (docs/spec/features/index-management.md's caller-owned-vs-manager-owned disposal
/// semantics).
/// </summary>
public sealed class MongoDBRAGIndexManagerLifecycleTests
{
    [Fact]
    public async Task InjectedResourcesRemainCallerOwned()
    {
        using var client = new MongoClient(LazyCollection.UnreachableConnectionString("rag-injected"));
        MongoDBRAGIndexManager manager = new(
            client.GetDatabase("database").GetCollection<BsonDocument>("chunks"),
            vectorDefinition: new MongoDBVectorSearchIndexDefinition("facade_vector", "embedding", 3));

        Assert.False(manager.OwnsClient);
        await manager.DisposeAsync();
        await manager.DisposeAsync();

        // The caller's client is still usable: an operation fails only because no server is reachable, not because
        // the manager disposed the client.
        await Assert.ThrowsAsync<TimeoutException>(() => client.ListDatabaseNamesAsync());
    }

    [Fact]
    public async Task ConnectionStringConstructorOwnsAndDisposesClientIdempotently()
    {
        MongoClient? created = null;
        MongoDBRAGIndexManager manager = new(
            "mongodb://localhost:27017",
            "database",
            "chunks",
            new MongoDBVectorSearchIndexDefinition("facade_vector", "embedding", 3),
            searchDefinition: null,
            clientFactory: _ => created = new MongoClient(LazyCollection.UnreachableConnectionString("rag-owned")));

        Assert.True(manager.OwnsClient);
        await manager.DisposeAsync();
        await manager.DisposeAsync();

        Assert.NotNull(created);
        Assert.Throws<ObjectDisposedException>(() => created!.GetDatabase("database"));
    }

    [Fact]
    public void ConnectionStringConstructorValidatesArgumentsBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        // An empty databaseName is a "no client required" validation failure that RequireText catches inside
        // ConnectClient before MongoClientFactory.FromConnectionString ever runs.
        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBRAGIndexManager(
            "mongodb://localhost:27017",
            databaseName: "   ",
            "chunks",
            new MongoDBVectorSearchIndexDefinition("facade_vector", "embedding", 3),
            searchDefinition: null,
            clientFactory: _ =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(LazyCollection.UnreachableConnectionString("rag"));
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorValidatesAtLeastOneDefinitionBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        // Neither definition configured is a "no client required" validation failure that Connect catches before
        // MongoClientFactory.FromConnectionString ever runs, mirroring the collection constructor's own eager
        // check (ConstructorRequiresAtLeastOneDefinition).
        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBRAGIndexManager(
            "mongodb://localhost:27017",
            "database",
            "chunks",
            vectorDefinition: null,
            searchDefinition: null,
            clientFactory: _ =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(LazyCollection.UnreachableConnectionString("rag"));
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorDisposesOwnedClientWhenLaterValidationFails()
    {
        MongoClient? created = null;

        // "a.b" passes the manager's own name checks, but the driver rejects a database name containing '.' when the
        // manager resolves its collection, after the owned client exists.
        Assert.ThrowsAny<ArgumentException>(() => new MongoDBRAGIndexManager(
            "mongodb://localhost:27017",
            "a.b",
            "chunks",
            new MongoDBVectorSearchIndexDefinition("facade_vector", "embedding", 3),
            searchDefinition: null,
            clientFactory: _ => created = new MongoClient(LazyCollection.UnreachableConnectionString("rag-later"))));

        // The client was created by the factory before GetDatabase failed; since no MongoDBRAGIndexManager
        // instance is ever returned to the caller, the constructor itself must dispose it or it would leak.
        Assert.NotNull(created);
        using MongoClient client = created!;
        Assert.Throws<ObjectDisposedException>(() => client.GetDatabase("database"));
    }

    [Fact]
    public void ConstructorRequiresAtLeastOneDefinition()
    {
        MongoDBConfigurationException exception = Assert.Throws<MongoDBConfigurationException>(
            () => new MongoDBRAGIndexManager(LazyCollection.Create()));

        Assert.Contains("vectorDefinition", exception.Message);
    }

    [Fact]
    public async Task GetVectorSearchIndexThrowsConfigurationWhenNotConfigured()
    {
        MongoDBRAGIndexManager manager = new(
            LazyCollection.Create(),
            searchDefinition: new MongoDBSearchIndexDefinition("facade_search", ["text"]));

        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => manager.GetVectorSearchIndexAsync());
    }

    [Fact]
    public async Task GetSearchIndexThrowsConfigurationWhenNotConfigured()
    {
        MongoDBRAGIndexManager manager = new(
            LazyCollection.Create(),
            vectorDefinition: new MongoDBVectorSearchIndexDefinition("facade_vector", "embedding", 3));

        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => manager.GetSearchIndexAsync());
    }

    [Fact]
    public async Task ValidateHybridRequiresBothDefinitionsConfigured()
    {
        MongoDBRAGIndexManager manager = new(
            LazyCollection.Create(),
            new MongoDBVectorSearchIndexDefinition("facade_vector", "embedding", 3));

        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => manager.ValidateHybridAsync());
    }

    [Fact]
    public async Task InjectedCollectionRemainsCallerOwned()
    {
        using var client = new MongoClient(LazyCollection.UnreachableConnectionString("rag-hybrid"));
        MongoDBRAGIndexManager manager = new(
            client.GetDatabase("database").GetCollection<BsonDocument>("documents"),
            new MongoDBVectorSearchIndexDefinition("facade_vector", "embedding", 3),
            new MongoDBSearchIndexDefinition("facade_search", ["text"]));

        await manager.DisposeAsync();
        await manager.DisposeAsync();

        Assert.False(manager.OwnsClient);
        await Assert.ThrowsAsync<TimeoutException>(() => client.ListDatabaseNamesAsync());
    }
}
