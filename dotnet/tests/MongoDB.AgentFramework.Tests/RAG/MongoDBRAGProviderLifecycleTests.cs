using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

public sealed class MongoDBRAGProviderLifecycleTests
{
    [Fact]
    public async Task InjectedResourcesRemainCallerOwned()
    {
        using var client = new MongoClient(LazyCollection.UnreachableConnectionString("rag-injected"));
        var embeddings = new RecordingEmbeddingGenerator();
        MongoDBRAGProvider provider = new(
            client.GetDatabase("database").GetCollection<BsonDocument>("chunks"),
            embeddings,
            3,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn });

        await provider.DisposeAsync();
        await provider.DisposeAsync();

        Assert.False(provider.OwnsClient);
        Assert.Empty(embeddings.Calls);

        // The caller's client is still usable: an operation fails only because no server is reachable, not because
        // the provider disposed the client.
        await Assert.ThrowsAsync<TimeoutException>(() => client.ListDatabaseNamesAsync());
    }

    [Fact]
    public async Task ConnectionStringConstructorOwnsAndDisposesClientIdempotently()
    {
        MongoClient? created = null;
        MongoDBRAGProvider provider = new(
            "mongodb://localhost:27017",
            "database",
            "chunks",
            new RecordingEmbeddingGenerator(),
            3,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn },
            logger: null,
            clientFactory: _ => created = new MongoClient(LazyCollection.UnreachableConnectionString("rag-owned")));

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

        // "a.b" passes the provider's own name checks, but the driver rejects a database name containing '.' when the
        // provider resolves its collection, after the owned client exists.
        Assert.ThrowsAny<ArgumentException>(() => new MongoDBRAGProvider(
            "mongodb://localhost:27017",
            "a.b",
            "chunks",
            new RecordingEmbeddingGenerator(),
            3,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn },
            logger: null,
            clientFactory: _ => created = new MongoClient(LazyCollection.UnreachableConnectionString("rag-later"))));

        // The client was created by the factory before GetDatabase failed; since no MongoDBRAGProvider instance
        // is ever returned to the caller, the constructor itself must dispose it or it would otherwise leak.
        Assert.NotNull(created);
        using MongoClient client = created!;
        Assert.Throws<ObjectDisposedException>(() => client.GetDatabase("database"));
    }

    [Theory]
    [InlineData("database", "chunks", 0)]
    [InlineData("", "chunks", 3)]
    [InlineData("database", "", 3)]
    public void ConnectionStringConstructorValidatesArgumentsBeforeCreatingAClient(
        string databaseName, string collectionName, int vectorDimensions)
    {
        bool clientFactoryInvoked = false;

        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBRAGProvider(
            "mongodb://localhost:27017",
            databaseName,
            collectionName,
            new RecordingEmbeddingGenerator(),
            vectorDimensions,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn },
            logger: null,
            clientFactory: _ =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(LazyCollection.UnreachableConnectionString("rag"));
            }));

        // Argument validation that does not require a client runs first, so a validation failure never creates
        // (and therefore never needs to dispose) a client at all.
        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorValidatesOptionsBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        // TopK is a "no client required" options failure that MongoDBRAGProviderOptions.Copy() (called from the
        // chained collection constructor) would eventually catch via its own internal Validate() call -- but only
        // after Connect has already created and handed off an owned client. Options.Validate() must run in Connect
        // itself before the client is created, exactly like every other client-independent argument, or this
        // failure mode creates a client with nothing left to dispose it.
        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBRAGProvider(
            "mongodb://localhost:27017",
            "database",
            "chunks",
            new RecordingEmbeddingGenerator(),
            3,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn, TopK = -1 },
            logger: null,
            clientFactory: _ =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(LazyCollection.UnreachableConnectionString("rag"));
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorNeverEnumeratesOptionsListsAfterCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        // A caller-controlled IReadOnlyList that only tolerates a single enumeration proves the constructor
        // validates/copies MongoDBRAGProviderOptions exactly once, entirely before the owned client is created.
        // Before this fix, Connect validated options directly (one enumeration) and the chained collection
        // constructor separately called options.Copy() (a second, later enumeration) after the client already
        // existed; if that second enumeration ever threw, the just-created client leaked, because no
        // MongoDBRAGProvider instance was ever returned to dispose it. With the fix, the single validated/copied
        // snapshot is produced before ConnectClient runs, so a list that cannot tolerate a second read fails here
        // -- before any client is created -- instead of after.
        Assert.Throws<InvalidOperationException>(() => new MongoDBRAGProvider(
            "mongodb://localhost:27017",
            "database",
            "chunks",
            new RecordingEmbeddingGenerator(),
            3,
            new MongoDBRAGProviderOptions
            {
                SearchMode = MongoDBSearchMode.VectorAnn,
                MetadataFieldNames = new SingleUseFieldNames(["field"], toleratedEnumerations: 1),
            },
            logger: null,
            clientFactory: _ =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(LazyCollection.UnreachableConnectionString("rag"));
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public async Task ConnectionStringConstructorOnlyEnumeratesOptionsListsOnceOverall()
    {
        // A list tolerating exactly the two reads one full Validate()+Copy() pass performs (the foreach inside
        // Validate and the collection-expression spread inside Copy) must succeed end to end, proving construction
        // never performs a second such pass after that snapshot is taken.
        MongoDBRAGProvider provider = new(
            "mongodb://localhost:27017",
            "database",
            "chunks",
            new RecordingEmbeddingGenerator(),
            3,
            new MongoDBRAGProviderOptions
            {
                SearchMode = MongoDBSearchMode.VectorAnn,
                MetadataFieldNames = new SingleUseFieldNames(["field"], toleratedEnumerations: 2),
            },
            logger: null,
            clientFactory: _ => new MongoClient(LazyCollection.UnreachableConnectionString("rag-once")));

        Assert.True(provider.OwnsClient);
        await provider.DisposeAsync();
    }

    [Fact]
    public void NonPositiveVectorDimensionsAreRejected()
    {
        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBRAGProvider(
            LazyCollection.Create(),
            new RecordingEmbeddingGenerator(),
            0,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn }));
    }

    [Fact]
    public void InvalidOptionsAreRejectedAtConstructionTime()
    {
        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBRAGProvider(
            LazyCollection.Create(),
            new RecordingEmbeddingGenerator(),
            3,
            new MongoDBRAGProviderOptions
            {
                SearchMode = MongoDBSearchMode.VectorAnn,
                TopK = -1,
            }));
    }

    [Fact]
    public void NullCollectionIsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => new MongoDBRAGProvider(
            collection: null!,
            new RecordingEmbeddingGenerator(),
            3,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn }));
    }

    [Fact]
    public void NullEmbeddingGeneratorIsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => new MongoDBRAGProvider(
            LazyCollection.Create(),
            embeddingGenerator: null!,
            3,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn }));
    }

    [Fact]
    public void NullOptionsAreRejected()
    {
        Assert.Throws<ArgumentNullException>(() => new MongoDBRAGProvider(
            LazyCollection.Create(),
            new RecordingEmbeddingGenerator(),
            3,
            options: null!));
    }

    [Fact]
    public async Task FullTextOnlyCollectionConstructorDoesNotRequireAnEmbeddingGenerator()
    {
        MongoDBRAGProvider provider = new(
            LazyCollection.Create(),
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.FullText });

        await provider.DisposeAsync();

        Assert.False(provider.OwnsClient);
    }

    [Theory]
    [InlineData(MongoDBSearchMode.VectorAnn)]
    [InlineData(MongoDBSearchMode.VectorEnn)]
    [InlineData(MongoDBSearchMode.HybridRrf)]
    public void FullTextOnlyConstructorsRejectModesThatRequireVectorConfiguration(MongoDBSearchMode mode)
    {
        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBRAGProvider(
            LazyCollection.Create(),
            new MongoDBRAGProviderOptions { SearchMode = mode }));
    }

    [Fact]
    public void FullTextOnlyCollectionConstructorRejectsNullCollection()
    {
        Assert.Throws<ArgumentNullException>(() => new MongoDBRAGProvider(
            collection: null!,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.FullText }));
    }

    [Fact]
    public void FullTextOnlyCollectionConstructorRejectsNullOptions()
    {
        Assert.Throws<ArgumentNullException>(() => new MongoDBRAGProvider(
            LazyCollection.Create(),
            options: null!));
    }

    [Fact]
    public async Task FullTextOnlyConnectionStringConstructorOwnsAndDisposesClientIdempotently()
    {
        MongoClient? created = null;
        MongoDBRAGProvider provider = new(
            "mongodb://localhost:27017",
            "database",
            "chunks",
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.FullText },
            logger: null,
            clientFactory: _ => created = new MongoClient(LazyCollection.UnreachableConnectionString("rag-owned")));

        Assert.True(provider.OwnsClient);
        await provider.DisposeAsync();
        await provider.DisposeAsync();

        Assert.NotNull(created);
        Assert.Throws<ObjectDisposedException>(() => created!.GetDatabase("database"));
    }

    [Fact]
    public void FullTextOnlyConnectionStringConstructorDisposesOwnedClientWhenLaterValidationFails()
    {
        MongoClient? created = null;

        Assert.ThrowsAny<ArgumentException>(() => new MongoDBRAGProvider(
            "mongodb://localhost:27017",
            "a.b",
            "chunks",
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.FullText },
            logger: null,
            clientFactory: _ => created = new MongoClient(LazyCollection.UnreachableConnectionString("rag-later"))));

        Assert.NotNull(created);
        using MongoClient client = created!;
        Assert.Throws<ObjectDisposedException>(() => client.GetDatabase("database"));
    }

    [Fact]
    public void FullTextOnlyConnectionStringConstructorValidatesArgumentsBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBRAGProvider(
            "mongodb://localhost:27017",
            databaseName: string.Empty,
            "chunks",
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.FullText },
            logger: null,
            clientFactory: _ =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(LazyCollection.UnreachableConnectionString("rag"));
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void FullTextOnlyConnectionStringConstructorValidatesOptionsBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        // A VectorAnn mode requires configuration this constructor never supplies (no embedding generator), so it
        // must fail before a client is created, exactly like every other client-independent argument.
        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBRAGProvider(
            "mongodb://localhost:27017",
            "database",
            "chunks",
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn },
            logger: null,
            clientFactory: _ =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(LazyCollection.UnreachableConnectionString("rag"));
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void FullTextOnlyConnectionStringConstructorNeverEnumeratesOptionsListsAfterCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        // Mirrors ConnectionStringConstructorNeverEnumeratesOptionsListsAfterCreatingAClient for the FullText-only
        // family, which shares the same ConnectClient/options-snapshot refactor.
        Assert.Throws<InvalidOperationException>(() => new MongoDBRAGProvider(
            "mongodb://localhost:27017",
            "database",
            "chunks",
            new MongoDBRAGProviderOptions
            {
                SearchMode = MongoDBSearchMode.FullText,
                MetadataFieldNames = new SingleUseFieldNames(["field"], toleratedEnumerations: 1),
            },
            logger: null,
            clientFactory: _ =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(LazyCollection.UnreachableConnectionString("rag"));
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public async Task FullTextOnlyConnectionStringConstructorOnlyEnumeratesOptionsListsOnceOverall()
    {
        MongoDBRAGProvider provider = new(
            "mongodb://localhost:27017",
            "database",
            "chunks",
            new MongoDBRAGProviderOptions
            {
                SearchMode = MongoDBSearchMode.FullText,
                MetadataFieldNames = new SingleUseFieldNames(["field"], toleratedEnumerations: 2),
            },
            logger: null,
            clientFactory: _ => new MongoClient(LazyCollection.UnreachableConnectionString("rag-once")));

        Assert.True(provider.OwnsClient);
        await provider.DisposeAsync();
    }
}
