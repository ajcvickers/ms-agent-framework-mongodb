using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// Constructor and client-ownership tests for <see cref="MongoDBMemoryIndexManager"/>. Its operations are tested on a
/// real server in <see cref="MongoDBMemoryIndexManagerRealServerTests"/> and <see cref="MongoDBMemoryIndexManagerFaultTests"/>.
/// </summary>
public sealed class MongoDBMemoryIndexManagerTests
{
    [Fact]
    public void ConstructorRequiresAtLeastOneOfDefinitionAndCollection()
    {
        Assert.Throws<ArgumentNullException>(
            () => new MongoDBMemoryIndexManager(
                (IMongoCollection<BsonDocument>)null!,
                Definition()));
        Assert.Throws<ArgumentNullException>(
            () => new MongoDBMemoryIndexManager(
                LazyCollection.Create(),
                null!));
    }

    [Fact]
    public async Task InjectedCollectionRemainsCallerOwned()
    {
        using var client = new MongoClient(LazyCollection.UnreachableConnectionString("memory-manager-injected"));
        MongoDBMemoryIndexManager manager = new(
            client.GetDatabase("database").GetCollection<BsonDocument>("memories"),
            Definition());

        await manager.DisposeAsync();
        await manager.DisposeAsync();

        Assert.False(manager.OwnsClient);
        await Assert.ThrowsAsync<TimeoutException>(() => client.ListDatabaseNamesAsync());
    }

    [Fact]
    public async Task ConnectionStringConstructorOwnsAndDisposesClientIdempotently()
    {
        MongoClient? created = null;
        MongoDBMemoryIndexManager manager = new(
            LazyCollection.UnreachableConnectionString("memory-manager-owned"),
            "database",
            "memories",
            Definition(),
            clientFactory: connectionString => created = new MongoClient(connectionString));

        Assert.True(manager.OwnsClient);
        await manager.DisposeAsync();
        await manager.DisposeAsync();

        Assert.NotNull(created);
        Assert.Throws<ObjectDisposedException>(() => created!.GetDatabase("database"));
    }

    [Fact]
    public void ConnectionStringConstructorRejectsEmptyDatabaseName()
    {
        Assert.Throws<MongoDBConfigurationException>(
            () => new MongoDBMemoryIndexManager(
                LazyCollection.UnreachableConnectionString("memory-manager-empty-db"),
                "  ",
                "memories",
                Definition()));
    }

    private static MongoDBVectorSearchIndexDefinition Definition() =>
        new("facade_vector", "embedding", 3);
}
