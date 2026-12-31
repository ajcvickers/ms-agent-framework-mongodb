using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;

// Exact Chat History: an agent that is created anew for every question still knows the whole conversation.

IChatClient chatClient = SampleSettings.ChatClient();
var history = new MongoDBChatHistoryProvider(SampleSettings.Database(), new MongoDBChatHistoryProviderOptions
{
    CollectionName = "history_quickstart",
    ApplicationId = "history-quickstart",
    AgentId = "assistant",
    MaxMessages = 100,
});
await history.EnsureIndexesAsync();   // Once, at deployment.

// Whose conversation this is. In an application, the user comes from the authenticated caller.
var conversation = new MongoDBSessionIdentity("conversation-1", userId: "user-123");

// An earlier run of this sample left its conversation, so start again.
await history.ClearMessagesAsync(conversation);

await AskAsync("My order is SW-1042, and it has not arrived.");
await AskAsync("Which order was I asking about?");

IReadOnlyList<ChatMessage> stored = await history.GetMessagesAsync(conversation);
Console.WriteLine($"Stored {stored.Count} messages:");
foreach (ChatMessage message in stored)
{
    Console.WriteLine($"  {message.Role}: {message.Text}");
}

async Task AskAsync(string question)
{
    // A new agent and a new session, as after a restart or on another server. Only the identity is the same.
    var agent = new ChatClientAgent(chatClient, new ChatClientAgentOptions
    {
        ChatOptions = new ChatOptions { Instructions = "You help the customers of a bicycle shop. Answer in one sentence." },
        ChatHistoryProvider = history,
    });
    AgentSession session = await agent.CreateSessionAsync();
    session.SetMongoDBIdentity(conversation);

    Console.WriteLine($"User: {question}");
    Console.WriteLine($"Agent: {await agent.RunAsync(question, session)}");
}
