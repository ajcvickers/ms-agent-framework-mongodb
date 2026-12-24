using Microsoft.Extensions.AI;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// Where the database and client constructor overloads write, and that a padded tenant is the same scope as the trimmed
/// one, on a real server.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryConstructionAndScopeTests : HistoryRealServerTestBase
{
    [Fact]
    public async Task TheClientOverloadWritesToTheNamedDatabaseAndCollection()
    {
        await PrepareAsync();
        await using var provider = new MongoDBChatHistoryProvider(Db.Client, Db.Name, CollectionName, Options());

        var message = new ChatMessage(ChatRole.User, "hello") { MessageId = "m" };
        await provider.SaveMessagesAsync(new("session"), [message]);

        Assert.Equal(
            MongoDBChatHistoryProvider.StableMessageId("m", LosslessMessageFixtures.ExpectedBytes(message)),
            Assert.Single(await MessageDocumentsAsync())["stable_message_id"].AsString);
        Assert.Equal(["m"], (await provider.GetMessagesAsync(new("session"))).Select(saved => saved.MessageId));
    }

    [Fact]
    public async Task TheDatabaseOverloadWritesToTheNamedCollection()
    {
        await PrepareAsync();
        await using var provider = new MongoDBChatHistoryProvider(Db.Database, CollectionName, Options());

        var message = new ChatMessage(ChatRole.User, "hello") { MessageId = "m" };
        await provider.SaveMessagesAsync(new("session"), [message]);

        Assert.Equal(
            MongoDBChatHistoryProvider.StableMessageId("m", LosslessMessageFixtures.ExpectedBytes(message)),
            Assert.Single(await MessageDocumentsAsync())["stable_message_id"].AsString);
        Assert.Equal(["m"], (await provider.GetMessagesAsync(new("session"))).Select(saved => saved.MessageId));
    }

    [Fact]
    public async Task APaddedTenantAndTheTrimmedTenantShareOneHistory()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var padded = new MongoDBSessionIdentity("session", tenantId: " t ");
        var trimmed = new MongoDBSessionIdentity("session", tenantId: "t");

        await provider.SaveMessagesAsync(padded, [new ChatMessage(ChatRole.User, "from padded") { MessageId = "p" }]);
        await provider.SaveMessagesAsync(trimmed, [new ChatMessage(ChatRole.User, "from trimmed") { MessageId = "t" }]);

        Assert.Equal(["p", "t"], (await provider.GetMessagesAsync(padded)).Select(saved => saved.MessageId));
        Assert.Equal(["p", "t"], (await provider.GetMessagesAsync(trimmed)).Select(saved => saved.MessageId));
        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal(2, stored.Count);
        Assert.All(stored, document => Assert.Equal("t", document["tenant_id"]));
        Assert.Single(stored.Select(document => document["scope_discriminator"]).Distinct());
    }
}
