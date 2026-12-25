using Microsoft.Extensions.AI;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>A message without a MessageId is always new: nothing says that it is the same as another one.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryIdlessIdentityTests : HistoryRealServerTestBase
{
    private const string IdlessPattern = "^~id:[0-9a-f]{32}$";

    private static ChatMessage User(string text, string? id = null) => new(ChatRole.User, text) { MessageId = id };

    [Fact]
    public async Task TheSameTextIsStoredAsOftenAsItIsSaid()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        await provider.SaveMessagesAsync(new("session"), [User("ok"), User("ok")]);
        await provider.SaveMessagesAsync(new("session"), [User("ok")]);

        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal(["ok", "ok", "ok"], (await provider.GetMessagesAsync(new("session"))).Select(m => m.Text));
        Assert.All(stored, d => Assert.Matches(IdlessPattern, d["stable_message_id"].AsString));
        Assert.All(stored, d => Assert.Equal(BsonNull.Value, d["message_id"]));
        Assert.Equal(3, stored.Select(d => d["stable_message_id"].AsString).Distinct().Count());
    }

    [Fact]
    public async Task AMixedBatchKeepsTheIdsItHas()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        await provider.SaveMessagesAsync(new("session"), [User("first"), User("with id", "m-1"), User("last")]);

        string[] ids = [.. (await MessageDocumentsAsync()).Select(d => d["stable_message_id"].AsString)];
        Assert.Equal(3, ids.Length);
        Assert.Matches(IdlessPattern, ids[0]);
        Assert.Matches("^m-1#[0-9a-f]{64}$", ids[1]);
        Assert.Matches(IdlessPattern, ids[2]);
    }
}
