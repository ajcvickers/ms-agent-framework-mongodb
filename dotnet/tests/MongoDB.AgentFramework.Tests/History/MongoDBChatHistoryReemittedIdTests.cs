using Microsoft.Extensions.AI;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// R-054: a message's identity is its message id and its content. The framework's own history is an append-only list in
/// which one id can recur with different content (a tool-approval request, then the function call it becomes).
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryReemittedIdTests : HistoryRealServerTestBase
{
    private static ChatMessage Assistant(string text, string? id) =>
        new(ChatRole.Assistant, text) { MessageId = id };

    [Fact]
    public async Task SameIdWithDifferentContentIsAppendedAsANewMessage()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        await provider.SaveMessagesAsync(new("session"), [Assistant("first", "msg-1")]);
        await provider.SaveMessagesAsync(new("session"), [Assistant("second", "msg-1")]);

        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal(2, stored.Count);
        Assert.All(stored, d => Assert.Equal("msg-1", d["message_id"].AsString));
        Assert.Equal(2, stored.Select(d => d["stable_message_id"].AsString).Distinct().Count());
        Assert.Equal([1L, 2L], stored.Select(d => d["sequence"].AsInt64));
        IReadOnlyList<ChatMessage> loaded = await provider.GetMessagesAsync(new("session"));
        Assert.Equal(["first", "second"], loaded.Select(m => m.Text));
    }

    [Fact]
    public async Task SameIdAndSameContentIsAnIdempotentRetry()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        ChatMessage[] batch = [Assistant("first", "msg-1"), new ChatMessage(ChatRole.User, "u") { MessageId = "u-1" }];

        await provider.SaveMessagesAsync(new("session"), batch);
        await provider.SaveMessagesAsync(new("session"), batch);

        Assert.Equal(2, (await MessageDocumentsAsync()).Count);
    }

    [Fact]
    public async Task TheStableIdIsTheMessageIdAndAHashOfThePayload()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        ChatMessage message = Assistant("first", "msg-1");

        await provider.SaveMessagesAsync(new("session"), [message]);

        BsonDocument stored = Assert.Single(await MessageDocumentsAsync());
        Assert.Equal(
            MongoDBChatHistoryProvider.StableMessageId("msg-1", LosslessMessageFixtures.ExpectedBytes(message)),
            stored["stable_message_id"].AsString);
        Assert.Matches("^msg-1#[0-9a-f]{64}$", stored["stable_message_id"].AsString);
        Assert.Equal(6, stored["schema_version"].AsInt32);
    }

    [Fact]
    public async Task SameIdWithDifferentContentInOneBatchSavesBothInOrder()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        await provider.SaveMessagesAsync(
            new("session"), [Assistant("request", "msg-1"), Assistant("call", "msg-1")]);

        IReadOnlyList<ChatMessage> loaded = await provider.GetMessagesAsync(new("session"));
        Assert.Equal(["request", "call"], loaded.Select(m => m.Text));
    }
}
