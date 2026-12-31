using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;

// Retrieval as a step of a workflow: it always runs, with the question as it is. No model decides whether to search.

var rag = new MongoDBRetriever(SampleSettings.Database(), embeddingGenerator: null, new MongoDBRetrieverOptions
{
    CollectionName = "workflow_retrieval",
    SearchMode = MongoDBSearchMode.FullText,   // Needs no embedding model.
    SearchAnalyzer = "lucene.english",         // "return" also finds "returned".
    MaxResults = 3,
});

// Text is added before the index is made, so the index has it once it is ready.
await rag.AddChunksAsync(
[
    new MongoDBChunk { Id = "returns#1", SourceId = "returns", SourceName = "Returns policy", Text = "Unused items can be returned within 30 days." },
    new MongoDBChunk { Id = "delivery#1", SourceId = "delivery", SourceName = "Delivery", Text = "Orders placed before noon are sent the same day." },
]);
await rag.EnsureIndexesAsync();   // Once, at deployment.

AIAgent agent = new ChatClientAgent(
    SampleSettings.ChatClient(),
    instructions: "Answer the question from the passages, and name the source in brackets. If they do not say, say so.");

ExecutorBinding retrieve = ((Func<string, CancellationToken, ValueTask<string>>)RetrieveAsync).BindAsExecutor("retrieve");
ExecutorBinding answer = ((Func<string, CancellationToken, ValueTask<string>>)AnswerAsync).BindAsExecutor("answer");
Workflow workflow = new WorkflowBuilder(retrieve)
    .AddEdge(retrieve, answer)
    .WithOutputFrom(answer)
    .Build();

const string Question = "How long do I have until an item can no longer be returned?";
Console.WriteLine($"Question: {Question}");
await using Run run = await InProcessExecution.RunAsync(workflow, Question);

// A step that fails is reported as an event, not as an exception.
if (run.OutgoingEvents.OfType<WorkflowErrorEvent>().FirstOrDefault() is { } error)
{
    throw new InvalidOperationException("The workflow failed.", error.Exception);
}

Console.WriteLine($"Answer: {run.OutgoingEvents.OfType<WorkflowOutputEvent>().Last().As<string>()}");

async ValueTask<string> RetrieveAsync(string question, CancellationToken cancellationToken)
{
    IReadOnlyList<MongoDBSearchResult> passages = await rag.SearchAsync(question, cancellationToken);
    Console.WriteLine($"  Found {passages.Count} passage(s).");
    return $"Question: {question}\n\nPassages:\n{string.Join('\n', passages.Select(static passage => $"[{passage.SourceName}] {passage.Text}"))}";
}

async ValueTask<string> AnswerAsync(string prompt, CancellationToken cancellationToken) =>
    (await agent.RunAsync(prompt, cancellationToken: cancellationToken)).Text;
