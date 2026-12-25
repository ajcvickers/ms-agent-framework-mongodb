using Microsoft.Extensions.AI;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// A padded tenant is the same scope as the trimmed one, on a real server.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryConstructionAndScopeTests : HistoryRealServerTestBase
{
    [Fact]
    public async Task APaddedTenantAndTheTrimmedTenantShareOneHistory()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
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
