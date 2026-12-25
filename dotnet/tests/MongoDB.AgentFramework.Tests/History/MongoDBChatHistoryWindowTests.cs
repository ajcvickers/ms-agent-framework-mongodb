using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// What History loads when it leaves out the start of a conversation. Model services refuse a request with a tool result
/// whose call is not in it, and a refused run stores nothing, so such a start would fail every later turn as well.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryWindowTests : HistoryRealServerTestBase
{
    private static readonly MongoDBSessionIdentity Session = new("window");

    private static ChatMessage Call(string id, params string[] callIds) =>
        new(ChatRole.Assistant, [.. callIds.Select(static call => new FunctionCallContent(call, "look_up"))]) { MessageId = id };

    private static ChatMessage Result(string id, string callId) =>
        new(ChatRole.Tool, [new FunctionResultContent(callId, "found")]) { MessageId = id };

    private static ChatMessage Said(string id, ChatRole role) => new(role, id) { MessageId = id };

    private MongoDBChatHistoryProvider CreateProvider(int maxMessages = 100, TimeSpan? maxAge = null) =>
        new(Collection, new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "app",
            AgentId = "agent",
            MaxMessages = maxMessages,
            MaxAge = maxAge,
        });

    private static IReadOnlyList<string> Ids(IReadOnlyList<ChatMessage> messages) => [.. messages.Select(static message => message.MessageId!)];

    [Theory]
    [InlineData(1, new[] { "answer" })]
    [InlineData(2, new[] { "answer" })] // would start at result-b
    [InlineData(3, new[] { "answer" })] // would start at result-a
    [InlineData(4, new[] { "calls", "result-a", "result-b", "answer" })]
    [InlineData(5, new[] { "question", "calls", "result-a", "result-b", "answer" })]
    [InlineData(6, new[] { "earlier", "question", "calls", "result-a", "result-b", "answer" })]
    public async Task ACutConversationNeverStartsWithAResultWithoutItsCall(int maxMessages, string[] expected)
    {
        await using MongoDBChatHistoryProvider history = CreateProvider(maxMessages);
        await history.SaveMessagesAsync(Session,
        [
            Said("earlier", ChatRole.User), Said("question", ChatRole.User), Call("calls", "a", "b"),
            Result("result-a", "a"), Result("result-b", "b"), Said("answer", ChatRole.Assistant),
        ]);

        Assert.Equal(expected, Ids(await history.GetMessagesAsync(Session)));
    }

    // The confirmation has the user's role, so starting at a user message would not be enough.
    [Fact]
    public async Task ACutConversationNeverStartsWithAConfirmationWithoutItsRequest()
    {
        var call = new FunctionCallContent("a", "refund");
        await using MongoDBChatHistoryProvider history = CreateProvider(maxMessages: 4);
        await history.SaveMessagesAsync(Session,
        [
            new ChatMessage(ChatRole.Assistant, [new ToolApprovalRequestContent("r", call)]) { MessageId = "request" },
            new ChatMessage(ChatRole.User, [new ToolApprovalResponseContent("r", true, call)]) { MessageId = "confirmation" },
            Call("call", "a"), Result("result", "a"), Said("answer", ChatRole.Assistant),
        ]);

        Assert.Equal(["call", "result", "answer"], Ids(await history.GetMessagesAsync(Session)));
    }

    // A model service that runs tools itself answers with the call and its result in one message.
    [Fact]
    public async Task AMessageWithBothACallAndItsResultIsKept()
    {
        await using MongoDBChatHistoryProvider history = CreateProvider(maxMessages: 1);
        await history.SaveMessagesAsync(Session,
        [
            Said("question", ChatRole.User),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("a", "look_up"), new FunctionResultContent("a", "found")])
            {
                MessageId = "both",
            },
        ]);

        Assert.Equal(["both"], Ids(await history.GetMessagesAsync(Session)));
    }

    // A call and its result can be saved apart, so their ages differ.
    [Fact]
    public async Task TheAgeLimitDoesNotSeparateACallFromItsResultEither()
    {
        await using MongoDBChatHistoryProvider history = CreateProvider(maxAge: TimeSpan.FromHours(1));
        await history.SaveMessagesAsync(Session, [Call("call", "a"), Result("result", "a"), Said("answer", ChatRole.Assistant)]);
        await Collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("message_id", "call"),
            Builders<BsonDocument>.Update.Set("created_at", DateTime.UtcNow.AddHours(-2)));

        Assert.Equal(["answer"], Ids(await history.GetMessagesAsync(Session)));
    }

    [Fact]
    public async Task NorDoesExpiry()
    {
        await using MongoDBChatHistoryProvider history = CreateProvider();
        await history.SaveMessagesAsync(Session, [Call("call", "a"), Result("result", "a"), Said("answer", ChatRole.Assistant)]);
        // What the TTL index does to the oldest message.
        Assert.Equal(1, (await Collection.DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("message_id", "call"))).DeletedCount);

        Assert.Equal(["answer"], Ids(await history.GetMessagesAsync(Session)));
    }

    // Nothing was cut, so whatever the application stored comes back.
    [Fact]
    public async Task AWholeConversationIsReturnedAsStored()
    {
        await using MongoDBChatHistoryProvider history = CreateProvider(maxMessages: 2);
        await history.SaveMessagesAsync(Session, [Result("result", "a"), Said("answer", ChatRole.Assistant)]);

        Assert.Equal(["result", "answer"], Ids(await history.GetMessagesAsync(Session)));
    }
}
