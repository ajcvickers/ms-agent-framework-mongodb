#pragma warning disable MAAI001 // Agent framework evaluation-purposes-only APIs in this package version.

using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.EndToEnd;

/// <summary>
/// R-099: History is saved before the session. When the session save of a turn that asked for an approval is lost,
/// nobody can answer the request any more, and replaying it failed every later turn of the conversation.
/// </summary>
[FreshDatabase("It creates the History indexes.")]
public sealed class LostApprovalTests : IAsyncLifetime
{
    private static readonly MongoDBSessionIdentity Conversation = new("s");

    private RealDatabase _db = null!;
    private MongoDBChatHistoryProvider _history = null!;
    private int _ran;

    public async ValueTask InitializeAsync()
    {
        _db = await RealDatabase.ForSharedTestAsync(GetType());
        _history = new MongoDBChatHistoryProvider(
            _db.Client.GetDatabase(_db.Name).GetCollection<BsonDocument>("chat_history"),
            new MongoDBChatHistoryProviderOptions { ApplicationId = "e2e", AgentId = "approval" });
        await _history.EnsureIndexesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Theory]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-history")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ALostApprovalDoesNotBreakTheConversation(bool perServiceCall, bool answered)
    {
        var client = new ScriptedChatClient(
            Calls("msg-1", new TextReasoningContent("The user wants it looked up.")), Says("msg-2"), Says("msg-3"));
        ChatClientAgent agent = Agent(client, perServiceCall);
        JsonElement before = await StateAsync(agent, await NewSessionAsync(agent));
        AgentResponse first = await agent.RunAsync("please look it up", await RestoreAsync(agent, before));
        ToolApprovalRequestContent request = Request(first);

        // The session of that turn was never saved: the next turns start from the state before it.
        AgentSession session = await RestoreAsync(agent, before);
        await agent.RunAsync(
            answered ? new ChatMessage(ChatRole.User, [request.CreateResponse(true)]) : new ChatMessage(ChatRole.User, "and now?"),
            session);
        await agent.RunAsync("and then?", session);

        Assert.Equal(0, _ran);
        Assert.All(client.Requests.Skip(1), sent =>
        {
            Assert.DoesNotContain(sent.SelectMany(m => m.Contents), IsCallOrApproval);
            Assert.DoesNotContain(sent, m => m.Contents.All(c => c is TextReasoningContent));
        });
        // The transcript still has the call: it is only the model that no longer sees it. An answer that came too late was
        // ignored, so the transcript does not have it.
        AIContent[] stored = [.. (await _history.GetMessagesAsync(Conversation)).SelectMany(m => m.Contents)];
        Assert.Contains(stored, IsCallOrApproval);
        Assert.DoesNotContain(stored, c => c is ToolApprovalResponseContent);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-history")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASavedSessionStillApprovesAfterItIsRestored(bool perServiceCall)
    {
        var client = new ScriptedChatClient(Calls("msg-1"), Says("msg-2"), Says("msg-3"));
        ChatClientAgent agent = Agent(client, perServiceCall);
        AgentSession asked = await NewSessionAsync(agent);
        ToolApprovalRequestContent request = Request(await agent.RunAsync("please look it up", asked));

        AgentSession session = await RestoreAsync(agent, await StateAsync(agent, asked));
        await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(true)]), session);
        await agent.RunAsync("thanks", session);

        Assert.Equal(1, _ran);
        Assert.All(client.Requests.Skip(1), sent =>
            Assert.Contains(sent.SelectMany(m => m.Contents), c => c is FunctionResultContent { CallId: "call-1" }));
    }

    [Theory]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-history")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALostCallStaysSkippedWhenALaterOneHasTheSameId(bool perServiceCall)
    {
        var client = new ScriptedChatClient(Calls("msg-1"), Calls("msg-2"), Says("msg-3"), Says("msg-4"));
        ChatClientAgent agent = Agent(client, perServiceCall);
        JsonElement before = await StateAsync(agent, await NewSessionAsync(agent));
        await agent.RunAsync("please look it up", await RestoreAsync(agent, before));

        AgentSession session = await RestoreAsync(agent, before);
        ToolApprovalRequestContent request = Request(await agent.RunAsync("please look it up again", session));
        await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(true)]), session);
        await agent.RunAsync("thanks", session);

        Assert.Equal(1, _ran);
        AIContent[] sent = [.. client.Requests[^1].SelectMany(m => m.Contents)];
        Assert.Single(sent.OfType<FunctionCallContent>());
        Assert.Equal(sent.OfType<ToolApprovalResponseContent>().Count(), sent.OfType<ToolApprovalRequestContent>().Count());
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-history")]
    public async Task WithTheApprovalCheckOffALostSessionCanStillApprove()
    {
        var client = new ScriptedChatClient(Calls("msg-1"), Says("msg-2"));
        ChatClientAgent agent = Agent(client, perServiceCall: false, disableBinding: true);
        JsonElement before = await StateAsync(agent, await NewSessionAsync(agent));
        ToolApprovalRequestContent request = Request(await agent.RunAsync("please look it up", await RestoreAsync(agent, before)));

        await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(true)]), await RestoreAsync(agent, before));

        Assert.Equal(1, _ran);
        Assert.Contains((await _history.GetMessagesAsync(Conversation)).SelectMany(m => m.Contents), c => c is ToolApprovalResponseContent);
    }

    // Two windows, each with the session as it was when the question was asked, answer it one after the other. Both run the
    // tool, but a model service may refuse a history with the same call id twice.
    [Theory]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-history")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACallApprovedTwiceIsStoredOnce(bool perServiceCall)
    {
        var client = new ScriptedChatClient(Calls("msg-1"), Says("msg-2"), Says("msg-3"), Says("msg-4"));
        ChatClientAgent agent = Agent(client, perServiceCall);
        AgentSession asked = await NewSessionAsync(agent);
        ToolApprovalRequestContent request = Request(await agent.RunAsync("please look it up", asked));
        JsonElement state = await StateAsync(agent, asked);

        AgentSession last = await RestoreAsync(agent, state);
        await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(true)]), await RestoreAsync(agent, state));
        await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(true)]), last);
        await agent.RunAsync("thanks", last);

        AIContent[] sent = [.. client.Requests[^1].SelectMany(m => m.Contents)];
        Assert.Single(sent.OfType<FunctionCallContent>());
        Assert.Single(sent.OfType<FunctionResultContent>());
        // What the second window was told stays in the conversation.
        Assert.Contains(client.Requests[^1], m => m.Text == "answer msg-3");
    }

    // A tool that only the caller can run: its result is the next turn's message, whether or not the session was kept.
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-history")]
    public async Task ACallersOwnToolResultKeepsItsCallWithoutASavedSession()
    {
        var client = new ScriptedChatClient(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "pick_colour")]) { MessageId = "msg-1" }),
            Says("msg-2"));
        AIFunctionDeclaration pick = AIFunctionFactory.CreateDeclaration(
            "pick_colour", "asks the user for a colour", JsonDocument.Parse("""{"type":"object"}""").RootElement);
        ChatClientAgent agent = Agent(client, perServiceCall: true, tool: pick);
        await agent.RunAsync("paint it", await NewSessionAsync(agent));

        await agent.RunAsync(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", "red")]), await NewSessionAsync(agent));

        Assert.Contains(client.Requests[^1].SelectMany(m => m.Contents), c => c is FunctionCallContent { CallId: "call-1" });
    }

    // A service that runs a tool itself takes the answer itself: the session has no say in whether it can still be given.
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-history")]
    public async Task ARequestForAServiceRunToolIsSentWithoutASavedSession()
    {
        var request = new ToolApprovalRequestContent("mcp-request-1", new McpServerToolCallContent("mcp-call-1", "lookup", "server"));
        await _history.SaveMessagesAsync(Conversation, [new ChatMessage(ChatRole.Assistant, [request]) { MessageId = "msg-1" }]);
        var client = new ScriptedChatClient(Says("msg-2"));
        ChatClientAgent agent = Agent(client, perServiceCall: false);

        await agent.RunAsync("and now?", await NewSessionAsync(agent));

        Assert.Contains(client.Requests[0].SelectMany(m => m.Contents), c => c is ToolApprovalRequestContent);
    }

    // MongoDBAgentSessionStore accepts a save that changes nothing, so History must leave an ordinary turn's state alone.
    [Theory]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-history")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATurnThatWaitsForNothingLeavesTheSessionAsItWas(bool perServiceCall)
    {
        var client = new ScriptedChatClient(Says("msg-1"), Calls("msg-2"), Says("msg-3"));
        ChatClientAgent agent = Agent(client, perServiceCall, tool: Lookup());
        AgentSession session = await NewSessionAsync(agent);
        // The first turn of a session may add to it on the framework's side.
        await agent.RunAsync("hello", session);
        string before = (await StateAsync(agent, session)).GetRawText();

        await agent.RunAsync("please look it up", session);

        Assert.Equal(1, _ran);
        Assert.Equal(before, (await StateAsync(agent, session)).GetRawText());
    }

    private AIFunction Lookup() => AIFunctionFactory.Create(
        () =>
        {
            _ran++;
            return "tool-result";
        },
        "lookup",
        "looks something up");

    private ChatClientAgent Agent(
        IChatClient client, bool perServiceCall, bool disableBinding = false, AITool? tool = null) =>
        new(client, new ChatClientAgentOptions
        {
            ChatHistoryProvider = _history,
            RequirePerServiceCallChatHistoryPersistence = perServiceCall,
            DisableApprovalResponseBinding = disableBinding,
            ChatOptions = new ChatOptions { Tools = [tool ?? new ApprovalRequiredAIFunction(Lookup())] },
        });

    private static ChatResponse Calls(string messageId, params AIContent[] before) =>
        new(new ChatMessage(ChatRole.Assistant, [.. before, new FunctionCallContent("call-1", "lookup")]) { MessageId = messageId });

    private static ChatResponse Says(string messageId) =>
        new(new ChatMessage(ChatRole.Assistant, "answer " + messageId) { MessageId = messageId });

    private static bool IsCallOrApproval(AIContent content) =>
        content is FunctionCallContent or ToolApprovalRequestContent or ToolApprovalResponseContent;

    private static ToolApprovalRequestContent Request(AgentResponse response) =>
        Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>());

    private static async Task<AgentSession> NewSessionAsync(ChatClientAgent agent)
    {
        AgentSession session = await agent.CreateSessionAsync();
        session.SetMongoDBIdentity(Conversation);
        return session;
    }

    private static ValueTask<JsonElement> StateAsync(ChatClientAgent agent, AgentSession session) =>
        agent.SerializeSessionAsync(session);

    // A restored identity counts only once the application sets it again.
    private static async Task<AgentSession> RestoreAsync(ChatClientAgent agent, JsonElement state)
    {
        AgentSession session = await agent.DeserializeSessionAsync(state);
        session.SetMongoDBIdentity(Conversation);
        return session;
    }
}
