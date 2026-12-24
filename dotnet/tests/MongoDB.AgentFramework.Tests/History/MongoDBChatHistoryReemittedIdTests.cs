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
        Assert.Equal(5, stored["schema_version"].AsInt32);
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

    [Fact]
    public async Task APartlyStoredBatchIsStillRejectedWhenTheStoredMessageIsUnchanged()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.SaveMessagesAsync(new("session"), [Assistant("first", "msg-1")]);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(new("session"), [Assistant("first", "msg-1"), Assistant("new", "msg-2")]));

        Assert.Contains("partly stored", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(await MessageDocumentsAsync());
    }

    [Fact]
    public async Task ASchema3RowFailsTheReadAndIsNotMatchedByASaveOfTheSameMessage()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        ChatMessage message = Assistant("first", "msg-1");
        await provider.SaveMessagesAsync(new("session"), [message]);

        // Rewrite the saved row to the schema 3 shape: the identity is the bare message id, and so is what _id is derived
        // from (SHA-256 of "message|" + scope JSON + "|" + the identity).
        BsonDocument row = Assert.Single(await MessageDocumentsAsync());
        var scope = new BsonDocument();
        foreach (string name in new[] { "scope_discriminator", "tenant_id", "application_id", "agent_id", "user_id", "session_id" })
        {
            scope[name] = row[name];
        }

        Assert.Equal(Sha256Hex($"message|{scope.ToJson()}|{row["stable_message_id"].AsString}"), row["_id"].AsString);
        await Collection.DeleteManyAsync(new BsonDocument("_kind", "message"));
        row["_id"] = Sha256Hex($"message|{scope.ToJson()}|msg-1");
        row["stable_message_id"] = "msg-1";
        row["schema_version"] = 3;
        await Collection.InsertOneAsync(row);

        await Assert.ThrowsAsync<MongoDBMappingException>(() => provider.GetMessagesAsync(new("session")));

        // As it behaves today: the save derives the content-based _id, does not find the schema 3 row and appends a duplicate
        // (writes are not blocked; the session then fails on read until it is cleared).
        await provider.SaveMessagesAsync(new("session"), [message]);
        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal(2, stored.Count);
        Assert.Equal([3, 5], stored.Select(d => d["schema_version"].AsInt32).Order());
        await Assert.ThrowsAsync<MongoDBMappingException>(() => provider.GetMessagesAsync(new("session")));
    }

    private static string Sha256Hex(string value)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(value)))
            .Replace("-", string.Empty)
            .ToLowerInvariant();
    }
}
