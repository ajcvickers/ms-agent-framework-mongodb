#pragma warning disable MAAI001 // Agent framework evaluation-purposes-only APIs in this package version.

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.EndToEnd;

/// <summary>
/// R-054: tool approval re-emits an assistant message id with different content (the approval request, then the function
/// call). The framework's own history appends both; so must ours, in the same order.
/// </summary>
[FreshDatabase("It creates the History indexes.")]
public sealed class ToolApprovalHistoryTests : IAsyncLifetime
{
    private RealDatabase _db = null!;

    public async ValueTask InitializeAsync() => _db = await RealDatabase.ForSharedTestAsync(GetType());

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
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApprovalFlowStoresTheSameSequenceAsTheInMemoryProviderAndReplaysOnALaterRun(bool perServiceCall)
    {
        IMongoCollection<BsonDocument> collection =
            _db.Client.GetDatabase(_db.Name).GetCollection<BsonDocument>("chat_history");
        await using var mongo = new MongoDBChatHistoryProvider(
            collection,
            new MongoDBChatHistoryProviderOptions { ApplicationId = "e2e", AgentId = "approval" });
        await mongo.EnsureIndexesAsync();
        var inMemory = new InMemoryChatHistoryProvider();

        ChatClientAgent referenceAgent = CreateAgent(inMemory, perServiceCall, out _);
        AgentSession referenceSession = await referenceAgent.CreateSessionAsync();
        await RunApprovalFlowAsync(referenceAgent, referenceSession);

        ChatClientAgent agent = CreateAgent(mongo, perServiceCall, out ScriptedChatClient client);
        AgentSession session = await agent.CreateSessionAsync();
        session.SetMongoDBIdentity(new("s"));
        await RunApprovalFlowAsync(agent, session);

        // Pin the reference so an empty or truncated pair cannot compare equal: msg-1 appears with the function call.
        string[] expected = Describe(inMemory.GetMessages(referenceSession));
        Assert.NotEmpty(expected);
        Assert.Contains(expected, d => d.StartsWith("assistant|msg-1|", StringComparison.Ordinal) &&
            d.Contains(nameof(FunctionCallContent), StringComparison.Ordinal));
        if (!perServiceCall)
        {
            Assert.Equal(
                [
                    "user||TextContent",
                    "assistant|msg-1|ToolApprovalRequestContent",
                    "user||ToolApprovalResponseContent",
                    "assistant|msg-1|FunctionCallContent",
                    "tool||FunctionResultContent",
                    "assistant|msg-2|TextContent",
                ],
                expected);
        }

        Assert.Equal(expected, Describe(await mongo.GetMessagesAsync(new("s"))));

        // A later run replays the stored history (including the re-emitted id) without error.
        await agent.RunAsync("thanks", session);
        Assert.Equal(3, client.Requests.Count);
    }

    private static ChatClientAgent CreateAgent(
        ChatHistoryProvider history, bool perServiceCall, out ScriptedChatClient client)
    {
        AIFunction tool = new ApprovalRequiredAIFunction(
            AIFunctionFactory.Create(() => "tool-result", "lookup", "looks something up"));
        var call = new FunctionCallContent("call-1", "lookup", new Dictionary<string, object?>());
        client = new ScriptedChatClient(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, [call]) { MessageId = "msg-1" }),
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "all done") { MessageId = "msg-2" }),
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "you are welcome") { MessageId = "msg-3" }));
        return new ChatClientAgent(
            client,
            new ChatClientAgentOptions
            {
                ChatHistoryProvider = history,
                RequirePerServiceCallChatHistoryPersistence = perServiceCall,
                ChatOptions = new ChatOptions { Tools = [tool] },
            });
    }

    private static async Task RunApprovalFlowAsync(ChatClientAgent agent, AgentSession session)
    {
        AgentResponse first = await agent.RunAsync("please look it up", session);
        ToolApprovalRequestContent request = Assert.Single(
            first.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>());
        await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(true)]), session);
    }

    private static string[] Describe(IEnumerable<ChatMessage> messages) =>
        [.. messages.Select(m => $"{m.Role}|{m.MessageId}|{string.Join(",", m.Contents.Select(c => c.GetType().Name))}")];
}
