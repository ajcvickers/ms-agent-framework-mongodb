using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;

// On-demand retrieval: the model decides when to search and for what. The application decides where, and for whom.

var rag = new MongoDBRetriever(SampleSettings.Database(), embeddingGenerator: null, new MongoDBRetrieverOptions
{
    CollectionName = "on_demand_retrieval",
    SearchMode = MongoDBSearchMode.FullText,   // Needs no embedding model.
    SearchAnalyzer = "lucene.english",         // The model's "return" also finds "returned".
    TenantFieldName = "tenant_id",             // Every search is limited to the tenant of the session.
    MaxResults = 3,
});

// Two shops share the collection. Text is added before the index is made, so the index has it once it is ready.
await rag.AddChunksAsync(
    [
        Chunk("spokewright-returns", "Returns policy", "Helmets and other unused items can be returned within 30 days."),
        Chunk("spokewright-delivery", "Delivery", "Orders placed before noon are sent the same day."),
    ],
    tenantId: "spokewright");
await rag.AddChunksAsync(
    [Chunk("wheelhouse-returns", "Returns policy", "Helmets can be returned within 90 days.")],
    tenantId: "wheelhouse");
await rag.EnsureIndexesAsync();   // Once, at deployment.

var agent = new ChatClientAgent(SampleSettings.ChatClient(), new ChatClientAgentOptions
{
    ChatOptions = new ChatOptions
    {
        // A model that is not told when to search may do so for a greeting as well.
        Instructions = "You help the customers of a bicycle shop. When a customer asks about a rule of the shop, search for it before "
            + "you answer, and name the source. Answer anything else, such as a greeting, without a search.",
    },
    AIContextProviders =
    [
        rag.CreateTextSearchProvider(static options =>
        {
            options.SearchTime = TextSearchProviderOptions.TextSearchBehavior.OnDemandFunctionCalling;
            options.FunctionToolName = "search_shop_rules";
            options.FunctionToolDescription = "Searches the shop's rules on returns, delivery and warranty.";
        }),
    ],
});

// In an application, the user and the tenant come from the authenticated caller. The model cannot name another tenant: all
// it can pass to the tool is a question.
AgentSession session = await agent.CreateSessionAsync();
session.SetMongoDBIdentity(new MongoDBSessionIdentity("conversation-1", userId: "user-123", tenantId: "spokewright"));

await AskAsync("Hello!");
await AskAsync("How long do I have to return a helmet?");

async Task AskAsync(string question)
{
    Console.WriteLine($"User: {question}");
    AgentResponse response = await agent.RunAsync(question, session);
    foreach (FunctionCallContent call in response.Messages.SelectMany(static message => message.Contents).OfType<FunctionCallContent>())
    {
        Console.WriteLine($"  The model searched for: {string.Join(", ", call.Arguments?.Values ?? [])}");
    }

    Console.WriteLine($"Agent: {response.Text}");
}

static MongoDBChunk Chunk(string sourceId, string name, string text) => new()
{
    Id = $"{sourceId}#1",
    SourceId = sourceId,
    SourceName = name,
    Text = text,
};
