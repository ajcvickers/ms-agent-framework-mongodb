using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// Adversarial constructor/lifecycle tests for <see cref="MongoDBMemoryProvider"/>'s connection-string
/// constructor: proves every argument/option is validated entirely before an owned client is created, and that
/// an owned client created just before a later validation step fails (for example resolving the
/// database/collection) is still disposed even though no <see cref="MongoDBMemoryProvider"/> instance is ever
/// returned to the caller. Every client is a real <see cref="MongoClient"/> with no server behind it, so these run in
/// the fast loop without Docker; the positive control that needs a working server is in
/// <see cref="MongoDBMemoryProviderLifecycleRealServerTests"/>. Mirrors <c>MongoDBRAGProviderLifecycleTests</c>' and
/// <c>MongoDBMemoryIndexManagerLifecycleTests</c>' equivalent coverage for the same
/// construction-exception-safety design.
/// </summary>
public sealed class MongoDBMemoryProviderLifecycleTests
{
    [Fact]
    public async Task InjectedResourcesRemainCallerOwned()
    {
        using var client = new MongoClient(LazyCollection.UnreachableConnectionString("memory-injected"));
        var embeddings = new RecordingEmbeddingGenerator();
        MongoDBMemoryProvider provider = new(
            client.GetDatabase("database").GetCollection<BsonDocument>("memories"),
            embeddings,
            3,
            _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope(userId: "user")));

        await provider.DisposeAsync();
        await provider.DisposeAsync();

        Assert.False(provider.OwnsClient);
        Assert.Empty(embeddings.Calls);

        // The caller's client is still usable: an operation fails only because no server is reachable, not because
        // the provider disposed the client.
        await Assert.ThrowsAsync<TimeoutException>(() => client.ListDatabaseNamesAsync());
    }

    [Fact]
    public async Task PublicConnectionStringConstructorOwnsItsClientWithoutConnecting()
    {
        // The public overload builds its own client; the driver connects lazily, so constructing and disposing needs no server.
        MongoDBMemoryProvider provider = new(
            LazyCollection.UnreachableConnectionString("memory-public"),
            "database",
            "memories",
            new RecordingEmbeddingGenerator(),
            3,
            _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope(userId: "user")));

        Assert.True(provider.OwnsClient);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task ConnectionStringConstructorOwnsAndDisposesClientIdempotently()
    {
        MongoClient? created = null;
        MongoDBMemoryProvider provider = new(
            LazyCollection.UnreachableConnectionString("memory-owned"),
            "database",
            "memories",
            new RecordingEmbeddingGenerator(),
            3,
            _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope(userId: "user")),
            options: null,
            logger: null,
            clientFactory: connectionString => created = new MongoClient(connectionString));

        Assert.True(provider.OwnsClient);
        await provider.DisposeAsync();
        await provider.DisposeAsync();

        // Disposing the provider disposed the client it created; a disposed MongoClient refuses any further use.
        Assert.NotNull(created);
        Assert.Throws<ObjectDisposedException>(() => created!.GetDatabase("database"));
    }

    [Fact]
    public void ConnectionStringConstructorDisposesOwnedClientWhenLaterValidationFails()
    {
        MongoClient? created = null;

        // "a.b" passes the provider's own name check, but the driver rejects a database name containing '.' when the
        // provider resolves its collection, after the owned client exists.
        Assert.ThrowsAny<ArgumentException>(() => new MongoDBMemoryProvider(
            LazyCollection.UnreachableConnectionString("memory-later"),
            "a.b",
            "memories",
            new RecordingEmbeddingGenerator(),
            3,
            _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope(userId: "user")),
            options: null,
            logger: null,
            clientFactory: connectionString => created = new MongoClient(connectionString)));

        // The client was created by the factory before GetDatabase failed; since no MongoDBMemoryProvider
        // instance is ever returned to the caller, the constructor itself must dispose it or it would otherwise
        // leak. A disposed MongoClient refuses any further use.
        Assert.NotNull(created);
        using MongoClient client = created!;
        Assert.Throws<ObjectDisposedException>(() => client.GetDatabase("database"));
    }

    [Fact]
    public void ConnectionStringConstructorValidatesArgumentsBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBMemoryProvider(
            LazyCollection.UnreachableConnectionString("memory-validation"),
            databaseName: "   ",
            "memories",
            new RecordingEmbeddingGenerator(),
            3,
            _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope(userId: "user")),
            options: null,
            logger: null,
            clientFactory: connectionString =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(connectionString);
            }));

        // Argument validation that does not require a client runs first, so a validation failure never creates
        // (and therefore never needs to dispose) a client at all.
        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorValidatesVectorDimensionsBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBMemoryProvider(
            LazyCollection.UnreachableConnectionString("memory-validation"),
            "database",
            "memories",
            new RecordingEmbeddingGenerator(),
            vectorDimensions: 0,
            _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope(userId: "user")),
            options: null,
            logger: null,
            clientFactory: connectionString =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(connectionString);
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorValidatesOptionsBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        // NumCandidates < MaxResults is a "no client required" options failure that
        // MongoDBMemoryProviderOptions.Copy() (called from the chained collection constructor) would eventually
        // catch via its own internal Validate() call -- but only after Connect had already created and handed off
        // an owned client, if options were re-validated there instead of before client creation. Validate() must
        // run before the client is created, exactly like every other client-independent argument, or this failure
        // mode creates a client with nothing left to dispose it.
        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBMemoryProvider(
            LazyCollection.UnreachableConnectionString("memory-validation"),
            "database",
            "memories",
            new RecordingEmbeddingGenerator(),
            3,
            _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope(userId: "user")),
            new MongoDBMemoryProviderOptions { NumCandidates = 1, MaxResults = 3 },
            logger: null,
            clientFactory: connectionString =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(connectionString);
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorValidatesIndexNameAgainstTheAllowlistBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        // IndexName is well-formed enough to satisfy MongoDBMemoryProviderOptions.Validate()'s plain non-empty check,
        // but "bad/name" fails the independent, stricter MongoDB Vector Search index-name allowlist
        // (Internal.IndexName) that constructing MongoDBVectorSearchIndexDefinition enforces. PrepareOptions must
        // derive that index definition -- and therefore reject "bad/name" -- entirely before Connect ever calls the
        // client factory, or the owned client would be created and then immediately leaked when the core
        // constructor later failed to build the index definition.
        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBMemoryProvider(
            LazyCollection.UnreachableConnectionString("memory-validation"),
            "database",
            "memories",
            new RecordingEmbeddingGenerator(),
            3,
            _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope(userId: "user")),
            new MongoDBMemoryProviderOptions { IndexName = "bad/name" },
            logger: null,
            clientFactory: connectionString =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(connectionString);
            }));

        // The client factory is never invoked at all: the strongest possible assertion, and stronger than merely
        // proving an already-created client gets disposed.
        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorValidatesEmbeddingGeneratorBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        Assert.Throws<ArgumentNullException>(() => new MongoDBMemoryProvider(
            LazyCollection.UnreachableConnectionString("memory-validation"),
            "database",
            "memories",
            embeddingGenerator: null!,
            3,
            _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope(userId: "user")),
            options: null,
            logger: null,
            clientFactory: connectionString =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(connectionString);
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorValidatesStateFactoryBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        Assert.Throws<ArgumentNullException>(() => new MongoDBMemoryProvider(
            LazyCollection.UnreachableConnectionString("memory-validation"),
            "database",
            "memories",
            new RecordingEmbeddingGenerator(),
            3,
            stateFactory: null!,
            options: null,
            logger: null,
            clientFactory: connectionString =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(connectionString);
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void NonPositiveVectorDimensionsAreRejectedForTheInjectedCollectionConstructor()
    {
        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBMemoryProvider(
            LazyCollection.Create(),
            new RecordingEmbeddingGenerator(),
            0,
            _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope(userId: "user"))));
    }

    [Fact]
    public void NullEmbeddingGeneratorIsRejectedForTheInjectedCollectionConstructor()
    {
        Assert.Throws<ArgumentNullException>(() => new MongoDBMemoryProvider(
            LazyCollection.Create(),
            embeddingGenerator: null!,
            3,
            _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope(userId: "user"))));
    }

    [Fact]
    public void NullStateFactoryIsRejectedForTheInjectedCollectionConstructor()
    {
        Assert.Throws<ArgumentNullException>(() => new MongoDBMemoryProvider(
            LazyCollection.Create(),
            new RecordingEmbeddingGenerator(),
            3,
            stateFactory: null!));
    }

    [Fact]
    public void NullCollectionIsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => new MongoDBMemoryProvider(
            collection: null!,
            new RecordingEmbeddingGenerator(),
            3,
            _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope(userId: "user"))));
    }
}
