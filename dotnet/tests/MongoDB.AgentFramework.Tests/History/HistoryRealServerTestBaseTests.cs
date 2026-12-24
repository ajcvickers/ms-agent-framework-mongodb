using Microsoft.Extensions.AI;

namespace MongoDB.AgentFramework.Tests.History;

[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class HistoryRealServerTestBaseTests : HistoryRealServerTestBase
{
    [Fact]
    public async Task ASavedMessageIsAMessageDocumentInSequenceOrder()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        await provider.SaveMessagesAsync(
            new("session"),
            [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }, new ChatMessage(ChatRole.User, "b") { MessageId = "b" }]);

        Assert.Equal([1L, 2L], (await MessageDocumentsAsync()).Select(d => d["sequence"].AsInt64));
    }
}
