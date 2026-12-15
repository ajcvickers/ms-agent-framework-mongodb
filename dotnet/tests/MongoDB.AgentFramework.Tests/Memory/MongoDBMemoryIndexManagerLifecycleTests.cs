using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// Adversarial constructor/lifecycle tests for <see cref="MongoDBMemoryIndexManager"/>'s connection-string
/// constructor: proves every argument/definition is validated entirely before an owned client is created, and
/// that an owned client created just before a later validation step fails (for example resolving the
/// database/collection) is still disposed even though no <see cref="MongoDBMemoryIndexManager"/> instance is ever
/// returned to the caller (docs/spec/features/index-management.md's caller-owned-vs-manager-owned disposal
/// semantics). Every client is a real <see cref="MongoClient"/> with no server behind it, so these run in the fast
/// loop without Docker.
/// </summary>
public sealed class MongoDBMemoryIndexManagerLifecycleTests
{
    [Fact]
    public async Task InjectedResourcesRemainCallerOwned()
    {
        using var client = new MongoClient(LazyCollection.UnreachableConnectionString("memory-manager-injected"));
        MongoDBMemoryIndexManager manager = new(
            client.GetDatabase("database").GetCollection<BsonDocument>("chunks"),
            new MongoDBVectorSearchIndexDefinition("facade_vector", "embedding", 3));

        Assert.False(manager.OwnsClient);
        await manager.DisposeAsync();
        await manager.DisposeAsync();

        // The caller's client is still usable: an operation fails only because no server is reachable, not because
        // the manager disposed the client.
        await Assert.ThrowsAsync<TimeoutException>(() => client.ListDatabaseNamesAsync());
    }

    [Fact]
    public async Task PublicConnectionStringConstructorsOwnTheirClientWithoutConnecting()
    {
        // Without and with the optional logger overload; the driver connects lazily, so no server is needed.
        MongoDBMemoryIndexManager withoutLogger = new(
            LazyCollection.UnreachableConnectionString("memory-manager-public"),
            "database",
            "chunks",
            new MongoDBVectorSearchIndexDefinition("facade_vector", "embedding", 3));
        MongoDBMemoryIndexManager withLogger = new(
            LazyCollection.UnreachableConnectionString("memory-manager-public"),
            "database",
            "chunks",
            new MongoDBVectorSearchIndexDefinition("facade_vector", "embedding", 3),
            logger: null);

        Assert.True(withoutLogger.OwnsClient);
        Assert.True(withLogger.OwnsClient);
        await withoutLogger.DisposeAsync();
        await withLogger.DisposeAsync();
    }

    [Fact]
    public async Task DatabaseAndClientConstructorsLeaveTheCallersClientAlone()
    {
        using var client = new MongoClient(LazyCollection.UnreachableConnectionString("memory-manager-database"));
        var definition = new MongoDBVectorSearchIndexDefinition("facade_vector", "embedding", 3);
        MongoDBMemoryIndexManager fromDatabase = new(client.GetDatabase("database"), "chunks", definition);
        MongoDBMemoryIndexManager fromClient = new(client, "database", "chunks", definition);

        Assert.False(fromDatabase.OwnsClient);
        Assert.False(fromClient.OwnsClient);
        await fromDatabase.DisposeAsync();
        await fromClient.DisposeAsync();
        await Assert.ThrowsAsync<TimeoutException>(() => client.ListDatabaseNamesAsync());
    }

    [Fact]
    public async Task ConnectionStringConstructorOwnsAndDisposesClientIdempotently()
    {
        MongoClient? created = null;
        MongoDBMemoryIndexManager manager = new(
            LazyCollection.UnreachableConnectionString("memory-manager-owned"),
            "database",
            "chunks",
            new MongoDBVectorSearchIndexDefinition("facade_vector", "embedding", 3),
            clientFactory: connectionString => created = new MongoClient(connectionString));

        Assert.True(manager.OwnsClient);
        await manager.DisposeAsync();
        await manager.DisposeAsync();

        // Disposing the manager disposed the client it created; a disposed MongoClient refuses any further use.
        Assert.NotNull(created);
        Assert.Throws<ObjectDisposedException>(() => created!.GetDatabase("database"));
    }

    [Fact]
    public void ConnectionStringConstructorValidatesArgumentsBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        // An empty databaseName is a "no client required" validation failure that RequireText catches inside
        // ConnectClient before MongoClientFactory.FromConnectionString ever runs; the client factory must never
        // be invoked, since a validation-only failure should never create (and therefore never need to dispose)
        // a client at all.
        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBMemoryIndexManager(
            LazyCollection.UnreachableConnectionString("memory-manager-validation"),
            databaseName: "   ",
            "chunks",
            new MongoDBVectorSearchIndexDefinition("facade_vector", "embedding", 3),
            clientFactory: connectionString =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(connectionString);
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorValidatesTheDefinitionBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        Assert.Throws<ArgumentNullException>(() => new MongoDBMemoryIndexManager(
            LazyCollection.UnreachableConnectionString("memory-manager-validation"),
            "database",
            "chunks",
            definition: null!,
            clientFactory: connectionString =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(connectionString);
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorDisposesOwnedClientWhenLaterValidationFails()
    {
        MongoClient? created = null;

        // "a.b" passes the manager's own name check, but the driver rejects a database name containing '.' when the
        // manager resolves its collection, after the owned client exists.
        Assert.ThrowsAny<ArgumentException>(() => new MongoDBMemoryIndexManager(
            LazyCollection.UnreachableConnectionString("memory-manager-later"),
            "a.b",
            "chunks",
            new MongoDBVectorSearchIndexDefinition("facade_vector", "embedding", 3),
            clientFactory: connectionString => created = new MongoClient(connectionString)));

        // The client was created by the factory before GetDatabase failed; since no MongoDBMemoryIndexManager
        // instance is ever returned to the caller, the constructor itself must dispose it or it would leak. A
        // disposed MongoClient refuses any further use.
        Assert.NotNull(created);
        using MongoClient client = created!;
        Assert.Throws<ObjectDisposedException>(() => client.GetDatabase("database"));
    }
}
