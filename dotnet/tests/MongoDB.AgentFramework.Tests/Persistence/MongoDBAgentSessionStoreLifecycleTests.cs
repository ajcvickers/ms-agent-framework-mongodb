using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>
/// Adversarial constructor/lifecycle tests for <see cref="MongoDBAgentSessionStore"/>: proves it constructs against the
/// resolved Agent Framework assembly, and that every constructor argument is validated entirely before an owned client
/// is created -- including that an owned client created just before a later validation/connection step fails is still
/// disposed even though no <see cref="MongoDBAgentSessionStore"/> instance is ever returned to the caller (mirrors
/// <c>MongoDBMemoryIndexManagerLifecycleTests</c>/<c>MongoDBRAGIndexManagerLifecycleTests</c>). Every client is a real
/// <see cref="MongoClient"/> with no server behind it, so these run in the fast loop without Docker.
/// </summary>
public sealed class MongoDBAgentSessionStoreLifecycleTests
{
    private static MongoDBAgentSessionStoreOptions ValidOptions => new()
    {
        ApplicationId = "app",
        AgentId = "agent",
    };

    private static string UnreachableConnectionString() => LazyCollection.UnreachableConnectionString("session-lifecycle");

    [Fact]
    public void ConstructorAcceptsTheResolvedAgentFrameworkAssembly()
    {
        // No runtime Agent Framework version gate (D4): the store constructs against whatever
        // Microsoft.Agents.AI.Abstractions version the app resolves -- here the 1.28 floor.
        Version? resolved = typeof(Microsoft.Agents.AI.AIAgent).Assembly.GetName().Version;
        Assert.True(resolved >= new Version(1, 28, 0, 0), $"Resolved Microsoft.Agents.AI.Abstractions {resolved}");

        MongoDBAgentSessionStore store = new(LazyCollection.Create(), ValidOptions);

        Assert.False(store.OwnsClient);
    }

    [Fact]
    public void ConnectionStringConstructorValidatesOptionsBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBAgentSessionStore(
            UnreachableConnectionString(),
            "database",
            "sessions",
            new MongoDBAgentSessionStoreOptions { ApplicationId = "   ", AgentId = "agent" },
            clientFactory: connectionString =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(connectionString);
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorValidatesTheDatabaseNameBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBAgentSessionStore(
            UnreachableConnectionString(),
            databaseName: "   ",
            "sessions",
            ValidOptions,
            clientFactory: connectionString =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(connectionString);
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorDisposesTheOwnedClientWhenLaterValidationFails()
    {
        MongoClient? created = null;

        // "a.b" passes the store's own name check, but the driver rejects a database name containing '.' when the
        // store resolves its collection, after the owned client exists.
        Assert.Throws<ArgumentException>(() => new MongoDBAgentSessionStore(
            UnreachableConnectionString(),
            "a.b",
            "sessions",
            ValidOptions,
            clientFactory: connectionString => created = new MongoClient(connectionString)));

        // The client was created by the factory before resolving the collection failed; since no
        // MongoDBAgentSessionStore instance is ever returned to the caller, the constructor itself must dispose it or
        // it would leak. A disposed MongoClient refuses any further use.
        Assert.NotNull(created);
        using MongoClient client = created!;
        Assert.Throws<ObjectDisposedException>(() => client.GetDatabase("database"));
    }

    [Fact]
    public async Task ConnectionStringConstructorOwnsAndDisposesClientIdempotently()
    {
        MongoClient? created = null;
        MongoDBAgentSessionStore store = new(
            UnreachableConnectionString(),
            "database",
            "sessions",
            ValidOptions,
            clientFactory: connectionString => created = new MongoClient(connectionString));

        Assert.True(store.OwnsClient);
        await store.DisposeAsync();
        await store.DisposeAsync();

        // Disposing the store disposed the client it created; a disposed MongoClient refuses any further use.
        Assert.NotNull(created);
        Assert.Throws<ObjectDisposedException>(() => created!.GetDatabase("database"));
    }
}
