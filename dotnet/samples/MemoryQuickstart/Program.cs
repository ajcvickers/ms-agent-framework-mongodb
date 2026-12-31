using System.Globalization;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using MongoDB.AgentFramework;

// Semantic Memory: what a user says in one conversation is recalled in a later one. The memories closest to the question are
// recalled, however far from it they are, unless MinScore sets a limit.

// A search or a save that fails does not end the agent's run. The log is where it shows.
using ILoggerFactory logging = LoggerFactory.Create(static log => log.AddConsole().SetMinimumLevel(LogLevel.Warning));

var memory = new MongoDBMemoryProvider(
    SampleSettings.Database(),
    SampleSettings.EmbeddingGenerator(),
    new MongoDBMemoryProviderOptions
    {
        CollectionName = "memory_quickstart",
        ApplicationId = "memory-quickstart",
        VectorDimensions = SampleSettings.EmbeddingDimensions,
        MaxResults = 3,
    },
    logging);
await memory.EnsureIndexesAsync();   // Once, at deployment.

// All that is remembered of one user. An earlier run of this sample left some, so start again.
var user = new MongoDBMemoryScope { ApplicationId = "memory-quickstart", UserId = "user-123" };
await memory.ClearAsync(user);

var agent = new ChatClientAgent(SampleSettings.ChatClient(), new ChatClientAgentOptions
{
    ChatOptions = new ChatOptions { Instructions = "You help the customers of a bicycle shop. Answer in one sentence." },
    AIContextProviders = [memory],
});

await AskAsync("conversation-1", "I like blue, and my frame is a size 56.");
await SampleSettings.WaitUntilFoundAsync(async () => (await memory.SearchAsync("blue", user)).Count > 0);

// Another conversation, so the agent has nothing but its memory of the user.
using (MongoDBRunReport report = MongoDBRunReport.Start())
{
    await AskAsync("conversation-2", "Which helmet would suit me?");
    foreach (MongoDBMemorySearchResult recalled in report.MemoryRecalls.SelectMany(static recall => recall.Results))
    {
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  Remembered ({recalled.Score:0.00}): {recalled.Message.Text}"));
    }
}

async Task AskAsync(string conversationId, string question)
{
    AgentSession session = await agent.CreateSessionAsync();

    // Whose memories these are. In an application, the user comes from the authenticated caller.
    session.SetMongoDBIdentity(new MongoDBSessionIdentity(conversationId, userId: "user-123"));
    Console.WriteLine($"User: {question}");
    Console.WriteLine($"Agent: {await agent.RunAsync(question, session)}");
}
