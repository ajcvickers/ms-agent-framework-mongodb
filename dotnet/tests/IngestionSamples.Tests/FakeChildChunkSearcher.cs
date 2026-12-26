using MongoDB.AgentFramework.Samples.Ingestion;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Samples.Ingestion.Tests;

/// <summary>An in-memory <see cref="IChildChunkSearcher"/> substitute used only by offline retriever tests.</summary>
internal sealed class FakeChildChunkSearcher : IChildChunkSearcher
{
    private readonly IReadOnlyList<MongoDBSearchResult> _results;

    public FakeChildChunkSearcher(IReadOnlyList<MongoDBSearchResult> results)
    {
        _results = results;
    }

    public string? LastQuery { get; private set; }

    public Task<IReadOnlyList<MongoDBSearchResult>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastQuery = query;
        return Task.FromResult(_results);
    }

    public static MongoDBSearchResult ChildResult(string id, double score, string parentId, string? sourceName = null) =>
        new(
            id,
            text: $"child text for {id}",
            score: score,
            sourceName: sourceName,
            metadata: new Dictionary<string, BsonValue> { ["parent_id"] = parentId });

    public static MongoDBSearchResult ChildResultWithoutParent(string id, double score) =>
        new(id, text: $"child text for {id}", score: score);
}
