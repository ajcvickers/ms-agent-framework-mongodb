using MongoDB.AgentFramework;

namespace BehindTheScenes;

/// <summary>What one turn of an agent did, for <see cref="ActivityPanel"/> to show.</summary>
/// <param name="Recalls">The searches of Memory, with what they found.</param>
/// <param name="ToolCalls">The tools the model called.</param>
/// <param name="Retrievals">The searches of documents, with the passages they found.</param>
/// <param name="Writes">What was written to MongoDB, in the order it was written.</param>
public sealed record Activity(
    IReadOnlyList<MongoDBMemoryRecall> Recalls,
    IReadOnlyList<ToolCall> ToolCalls,
    IReadOnlyList<MongoDBRetrieval> Retrievals,
    IReadOnlyList<DatabaseWrite> Writes);

/// <param name="Name">The tool.</param>
/// <param name="Arguments">What the model passed, as JSON.</param>
/// <param name="Result">What the model got back, or null when the tool has not run.</param>
/// <param name="NeedsApproval">Whether the tool waits until a person allows the call.</param>
public sealed record ToolCall(string Name, string Arguments, string? Result, bool NeedsApproval);

/// <param name="Collection">The collection that was written to.</param>
/// <param name="Kind">What was done to it.</param>
/// <param name="Count">How many documents it added, changed or removed.</param>
/// <param name="Documents">
/// The inserted documents, the updates with their filters, or the filters of the deletes, as JSON to read. Embeddings and long texts are cut short.
/// </param>
public sealed record DatabaseWrite(string Collection, WriteKind Kind, int Count, IReadOnlyList<string> Documents);

public enum WriteKind
{
    Inserted,
    Updated,
    Deleted,
}
