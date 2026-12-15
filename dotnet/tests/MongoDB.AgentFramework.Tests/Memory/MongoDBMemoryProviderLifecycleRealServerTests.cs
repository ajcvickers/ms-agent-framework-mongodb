using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// The positive control for <see cref="MongoDBMemoryProviderLifecycleTests"/>' validation-before-client tests: the
/// connection-string constructor over a client that reaches a real Atlas Local server.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
public sealed class MongoDBMemoryProviderLifecycleRealServerTests : MemoryRealServerTestBase
{
    [Fact]
    public async Task ConnectionStringConstructorSucceedsWithAFullyFunctionalClientWhenEverythingIsValid()
    {
        // Companion positive control for the allowlist test in MongoDBMemoryProviderLifecycleTests: proves the
        // connection-string constructor (and the PreparedConfiguration plumbing) still succeeds end-to-end against a
        // working server for valid input, so the negative assertions there are meaningful.
        bool clientFactoryInvoked = false;
        MongoClient? created = null;

        MongoDBMemoryProvider provider = new(
            MongoTestEnvironment.Uri,
            Db.Name,
            CollectionName,
            new RecordingEmbeddingGenerator(),
            Dimensions,
            _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope("app", userId: "u")),
            options: null,
            logger: null,
            clientFactory: connectionString =>
            {
                clientFactoryInvoked = true;
                return created = new MongoClient(connectionString);
            });

        // The provider owns the factory-created client: dispose it even when an assertion below fails.
        try
        {
            Assert.True(clientFactoryInvoked);
            Assert.True(provider.OwnsClient);

            await provider.StoreAsync(
                [new ChatMessage(ChatRole.User, "blue")], new MongoDBMemoryScope("app", userId: "u"));
            BsonDocument document = Assert.Single(await AllDocumentsAsync());
            Assert.Equal("u", document["user_id"].AsString);
            Assert.Equal("blue", document["content"].AsString);
        }
        finally
        {
            await provider.DisposeAsync();
        }

        Assert.NotNull(created);
        Assert.Throws<ObjectDisposedException>(() => created!.GetDatabase(Db.Name));
    }
}
