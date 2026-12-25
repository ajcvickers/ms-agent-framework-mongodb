using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// One provider, and one agent, serve every conversation: whose history is read and written comes from the identity on
/// the session, on a real server.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryIdentityTests : HistoryRealServerTestBase
{
    [Fact]
    public async Task OneAgentKeepsInterleavedConversationsApart()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider history = CreateProvider();
        var model = new RecordingChatClient("reply");
        var agent = new ChatClientAgent(model, new ChatClientAgentOptions { ChatHistoryProvider = history });
        // The same session id under two users, under two tenants, and a second conversation of the first user.
        (string Name, MongoDBSessionIdentity Identity)[] conversations =
        [
            ("alice", new("s", "alice", "t1")),
            ("bob", new("s", "bob", "t1")),
            ("alice-elsewhere", new("s", "alice", "t2")),
            ("alice-again", new("s2", "alice", "t1")),
            ("nobody", new("s")),
        ];
        var sessions = new Dictionary<string, AgentSession>();
        foreach ((string name, MongoDBSessionIdentity identity) in conversations)
        {
            sessions[name] = await agent.CreateSessionAsync();
            sessions[name].SetMongoDBIdentity(identity);
        }

        for (int turn = 1; turn <= 2; turn++)
        {
            foreach ((string name, _) in conversations)
            {
                await agent.RunAsync($"{name} {turn}", sessions[name]);
            }
        }

        for (int index = 0; index < conversations.Length; index++)
        {
            (string name, MongoDBSessionIdentity identity) = conversations[index];
            Assert.Equal(
                [$"{name} 1", "reply", $"{name} 2"],
                model.Requests[conversations.Length + index].Select(message => message.Text));
            Assert.Equal(
                [$"{name} 1", "reply", $"{name} 2", "reply"],
                (await history.GetMessagesAsync(identity)).Select(message => message.Text));
        }

        // The documents say whose they are.
        BsonDocument bobs = (await MessageDocumentsAsync()).First(document => document["user_id"] == "bob");
        Assert.Equal("t1", bobs["tenant_id"]);
        Assert.Equal("s", bobs["session_id"]);
    }

    [Fact]
    public async Task ClearingOneUsersConversationLeavesTheSameSessionIdOfOthers()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider history = CreateProvider();
        var alice = new MongoDBSessionIdentity("s", "alice");
        var bob = new MongoDBSessionIdentity("s", "bob");
        var nobody = new MongoDBSessionIdentity("s");
        foreach (MongoDBSessionIdentity who in new[] { alice, bob, nobody })
        {
            await history.SaveMessagesAsync(who, [new ChatMessage(ChatRole.User, $"of {who.UserId}")]);
        }

        Assert.Equal(1, await history.ClearMessagesAsync(alice));

        Assert.Empty(await history.GetMessagesAsync(alice));
        Assert.Equal("of bob", Assert.Single(await history.GetMessagesAsync(bob)).Text);
        Assert.Equal("of ", Assert.Single(await history.GetMessagesAsync(nobody)).Text);
    }

    // Session and message ids come from the client, so two users can send the same ones.
    [Fact]
    public async Task DirectSavesOfTheSameMessagesForTwoUsersAreBothStored()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider history = CreateProvider();
        var alice = new MongoDBSessionIdentity("s", "alice");
        var bob = new MongoDBSessionIdentity("s", "bob");

        await Task.WhenAll(
            history.SaveMessagesAsync(alice, [new ChatMessage(ChatRole.User, "yes") { MessageId = "m" }]),
            history.SaveMessagesAsync(bob, [new ChatMessage(ChatRole.User, "yes") { MessageId = "m" }]));

        Assert.Equal("yes", Assert.Single(await history.GetMessagesAsync(alice)).Text);
        Assert.Equal("yes", Assert.Single(await history.GetMessagesAsync(bob)).Text);
    }
}
