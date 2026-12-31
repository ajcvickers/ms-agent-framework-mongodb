using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;
using MongoDB.Driver;

// Memory and RAG in one agent. Memory is what this user said. RAG is what the shop says, the same for everyone.
// Neither writes to the other: what a user claims never becomes one of the shop's rules.

IMongoDatabase database = SampleSettings.Database();
IEmbeddingGenerator<string, Embedding<float>> embeddings = SampleSettings.EmbeddingGenerator();

var memory = new MongoDBMemoryProvider(database, embeddings, new MongoDBMemoryProviderOptions
{
    CollectionName = "memory_and_rag_memories",
    ApplicationId = "memory-and-rag",
    VectorDimensions = SampleSettings.EmbeddingDimensions,
    MaxResults = 3,
});
var rag = new MongoDBRetriever(database, embeddings, new MongoDBRetrieverOptions
{
    CollectionName = "memory_and_rag_rules",
    VectorDimensions = SampleSettings.EmbeddingDimensions,
    MaxResults = 2,
});

// Text is added before the index is made, so the index has it once it is ready.
await rag.AddChunksAsync(
[
    new MongoDBChunk { Id = "returns#1", SourceId = "returns", SourceName = "Returns policy", Text = "A helmet can be returned within 30 days." },
    new MongoDBChunk { Id = "delivery#1", SourceId = "delivery", SourceName = "Delivery", Text = "Orders placed before noon are sent the same day." },
]);
await MongoDBIndexSetup.EnsureIndexesAsync([memory, rag]);   // Once, at deployment.

// All that is remembered of one user. An earlier run of this sample left some, so start again.
var user = new MongoDBMemoryScope { ApplicationId = "memory-and-rag", UserId = "user-123" };
await memory.ClearAsync(user);

var agent = new ChatClientAgent(SampleSettings.ChatClient(), new ChatClientAgentOptions
{
    ChatOptions = new ChatOptions
    {
        Instructions = "You help the customers of a bicycle shop. The shop's rules come only from the passages. Answer in one sentence.",
    },
    AIContextProviders = [memory, rag.CreateTextSearchProvider()],
});

await AskAsync("conversation-1", "By the way, my helmet is a size M.");
await SampleSettings.WaitUntilFoundAsync(async () => (await memory.SearchAsync("helmet", user)).Count > 0);

using (MongoDBRunReport report = MongoDBRunReport.Start())
{
    await AskAsync("conversation-2", "Can my helmet be returned, and what size was it?");
    foreach (MongoDBMemorySearchResult recalled in report.MemoryRecalls.SelectMany(static recall => recall.Results))
    {
        Console.WriteLine($"  Remembered: {recalled.Message.Text}");
    }

    foreach (MongoDBSearchResult passage in report.Retrievals.SelectMany(static retrieval => retrieval.Results))
    {
        Console.WriteLine($"  Read: {passage.SourceName}: {passage.Text}");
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
