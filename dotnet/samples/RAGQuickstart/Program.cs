using System.Globalization;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using MongoDB.AgentFramework;

// RAG: an agent answers from texts of the application, which are searched by meaning before each call of the model.

// A search that fails does not end the agent's run: it answers without passages. The log is where it shows.
using ILoggerFactory logging = LoggerFactory.Create(static log => log.AddConsole().SetMinimumLevel(LogLevel.Warning));

var rag = new MongoDBRetriever(SampleSettings.Database(), SampleSettings.EmbeddingGenerator(), new MongoDBRetrieverOptions
{
    CollectionName = "rag_quickstart",
    VectorDimensions = SampleSettings.EmbeddingDimensions,
    MaxResults = 2,
}, logging);

// Text is added before the index is made, so the index has it once it is ready.
await rag.AddChunksAsync(
[
    Chunk("returns", "Returns policy", "Unused items can be returned within 30 days."),
    Chunk("delivery", "Delivery", "Orders placed before noon are sent the same day."),
    Chunk("warranty", "Wheel warranty", "Broken spokes are replaced free of charge for three years."),
]);
await rag.EnsureIndexesAsync();   // Once, at deployment.

var agent = new ChatClientAgent(SampleSettings.ChatClient(), new ChatClientAgentOptions
{
    ChatOptions = new ChatOptions { Instructions = "Answer the customers of a bicycle shop from the passages, and name the source." },
    AIContextProviders = [rag.CreateTextSearchProvider()],
});

const string Question = "How long do I have until an item can no longer be returned?";
using MongoDBRunReport report = MongoDBRunReport.Start();
Console.WriteLine($"User: {Question}");
Console.WriteLine($"Agent: {await agent.RunAsync(Question)}");
foreach (MongoDBSearchResult passage in report.Retrievals.SelectMany(static retrieval => retrieval.Results))
{
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  Read ({passage.Score:0.00}): {passage.SourceName}: {passage.Text}"));
}

static MongoDBChunk Chunk(string sourceId, string name, string text) => new()
{
    Id = $"{sourceId}#1",
    SourceId = sourceId,
    SourceName = name,
    SourceUrl = $"https://example.com/{sourceId}",
    Text = text,
};
