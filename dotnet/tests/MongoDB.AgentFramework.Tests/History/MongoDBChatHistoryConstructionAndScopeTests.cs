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

        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "hello") { MessageId = "m" }]);

        Assert.Equal("m", Assert.Single(await MessageDocumentsAsync())["stable_message_id"]);
        Assert.Equal(["m"], (await provider.GetMessagesAsync("session")).Select(message => message.MessageId));
    }

    [Fact]
    public async Task TheDatabaseOverloadWritesToTheNamedCollection()
    {
        await PrepareAsync();
        await using var provider = new MongoDBChatHistoryProvider(Db.Database, CollectionName, Options());

        await provider.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "hello") { MessageId = "m" }]);

        Assert.Equal("m", Assert.Single(await MessageDocumentsAsync())["stable_message_id"]);
        Assert.Equal(["m"], (await provider.GetMessagesAsync("session")).Select(message => message.MessageId));
    }

    [Fact]
    public async Task APaddedTenantAndTheTrimmedTenantShareOneHistory()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider padded = CreateProvider(options: Options() with { TenantId = " t " });
        await using MongoDBChatHistoryProvider trimmed = CreateProvider(options: Options() with { TenantId = "t" });

        await padded.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "from padded") { MessageId = "p" }]);
        await trimmed.SaveMessagesAsync("session", [new ChatMessage(ChatRole.User, "from trimmed") { MessageId = "t" }]);

        Assert.Equal(["p", "t"], (await padded.GetMessagesAsync("session")).Select(message => message.MessageId));
        Assert.Equal(["p", "t"], (await trimmed.GetMessagesAsync("session")).Select(message => message.MessageId));
        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal(2, stored.Count);
        Assert.All(stored, document => Assert.Equal("t", document["tenant_id"]));
        Assert.Single(stored.Select(document => document["scope_discriminator"]).Distinct());
    }
}
