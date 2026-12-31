using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
[FreshDatabase("Both tests create and wait for a vector search index.")]
public sealed class MemoryRealServerTestBaseTests : MemoryRealServerTestBase
{
    [Fact]
    public async Task ProviderStoresAndSearchesAcrossARealIndex()
    {
        MongoDBMemoryProvider provider = CreateProvider();
        await Collection.InsertOneAsync(new BsonDocument("_id", "seed"));
        await Collection.DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("_id", "seed"));
        await EnsureQueryableIndexAsync(provider);

        await provider.StoreAsync(
            [new ChatMessage(ChatRole.User, "blue is preferred")],
            new MongoDBMemoryScope { ApplicationId = "app", UserId = "u", SessionId = "s" });
        IReadOnlyList<MongoDBMemorySearchResult> results = await SearchUntilAsync(
            provider, "blue", new MongoDBMemoryScope { ApplicationId = "app", UserId = "u" });

        Assert.Single(results);
        Assert.Single(await AllDocumentsAsync());
    }

    [Fact]
    public async Task SearchEmptyHelperProvesTheIndexCaughtUpBeforeAssertingEmpty()
    {
        MongoDBMemoryProvider provider = CreateProvider();
        await Collection.InsertOneAsync(new BsonDocument("_id", "seed"));
        await Collection.DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("_id", "seed"));
        await EnsureQueryableIndexAsync(provider);
        var scopeA = new MongoDBMemoryScope { ApplicationId = "app", UserId = "a" };
        var scopeB = new MongoDBMemoryScope { ApplicationId = "app", UserId = "b" };

        await AssertSearchEmptyAsync(provider, "blue", scopeA);

        await provider.StoreAsync([new ChatMessage(ChatRole.User, "blue is preferred")], scopeA);

        await AssertSearchEmptyAsync(provider, "blue", scopeB, scopeA, "blue");
        await Assert.ThrowsAnyAsync<Exception>(
            () => AssertSearchEmptyAsync(provider, "blue", scopeA, scopeA, "blue"));
        await Assert.ThrowsAnyAsync<Exception>(() => AssertSearchEmptyAsync(provider, "blue", scopeB));
    }
}
