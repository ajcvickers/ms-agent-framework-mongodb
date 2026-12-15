using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// The ownership tests make no server call. The index and readiness tests that used to live here run on a real server
/// in <see cref="MongoDBMemoryIndexAndReadinessRealServerTests"/>.
/// </summary>
public sealed class MongoDBMemoryIndexAndOwnershipTests
{
    [Fact]
    public async Task InjectedResourcesRemainCallerOwned()
    {
        using var client = new MongoClient(LazyCollection.UnreachableConnectionString("memory-ownership-injected"));
        var embeddings = new RecordingEmbeddingGenerator();
        MongoDBMemoryProvider provider = new(
            client.GetDatabase("database").GetCollection<BsonDocument>("memories"),
            embeddings,
            3,
            _ => new MongoDBMemoryProvider.State(
                new MongoDBMemoryScope(userId: "user")));

        await provider.DisposeAsync();
        await provider.DisposeAsync();

        Assert.False(provider.OwnsClient);
        Assert.Empty(embeddings.Calls);
        await Assert.ThrowsAsync<TimeoutException>(() => client.ListDatabaseNamesAsync());
    }

    [Fact]
    public async Task ConnectionStringConstructorOwnsAndDisposesClientIdempotently()
    {
        MongoClient? created = null;
        MongoDBMemoryProvider provider = new(
            LazyCollection.UnreachableConnectionString("memory-ownership-owned"),
            "database",
            "memories",
            new RecordingEmbeddingGenerator(),
            3,
            _ => new MongoDBMemoryProvider.State(
                new MongoDBMemoryScope(userId: "user")),
            options: null,
            logger: null,
            clientFactory: connectionString => created = new MongoClient(connectionString));

        Assert.True(provider.OwnsClient);
        await provider.DisposeAsync();
        await provider.DisposeAsync();

        Assert.NotNull(created);
        Assert.Throws<ObjectDisposedException>(() => created!.GetDatabase("database"));
    }
}
