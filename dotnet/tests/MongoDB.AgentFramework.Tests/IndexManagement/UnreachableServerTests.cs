using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.IndexManagement;

/// <summary>
/// What every index setup and validation method reports when no server can be reached: a real client with nothing
/// listening, whose driver throws a <see cref="TimeoutException"/>.
/// </summary>
public sealed class UnreachableServerTests
{
    private static readonly MongoDBVectorSearchIndexDefinition Vector = new("v", "embedding", 3);
    private static readonly MongoDBSearchIndexDefinition Search = new("s", ["text"]);

    private static readonly Dictionary<string, Func<IMongoCollection<BsonDocument>, Task>> Calls = new()
    {
        ["memory manager: list"] = c => Memory(c).ListIndexesAsync(),
        ["memory manager: get"] = c => Memory(c).GetIndexAsync(),
        ["memory manager: validate"] = c => Memory(c).ValidateIndexAsync(),
        ["memory manager: create"] = c => Memory(c).CreateIndexAsync(),
        ["memory manager: ensure"] = c => Memory(c).EnsureIndexAsync(),
        ["memory manager: update"] = c => Memory(c).UpdateIndexAsync(),
        ["memory manager: drop"] = c => Memory(c).DropIndexAsync(),
        ["memory manager: wait"] = c => Memory(c).WaitUntilReadyAsync(),
        ["memory provider: ensure"] = c => MemoryProvider(c).EnsureVectorSearchIndexAsync(),
        ["memory provider: validate"] = c => MemoryProvider(c).ValidateVectorSearchIndexAsync(),
        ["rag manager: list"] = c => Rag(c).ListIndexesAsync(),
        ["rag manager: get vector"] = c => Rag(c).GetVectorSearchIndexAsync(),
        ["rag manager: get search"] = c => Rag(c).GetSearchIndexAsync(),
        ["rag manager: validate vector"] = c => Rag(c).ValidateVectorSearchIndexAsync(),
        ["rag manager: validate search"] = c => Rag(c).ValidateSearchIndexAsync(),
        ["rag manager: validate hybrid"] = c => Rag(c).ValidateHybridAsync(),
        ["rag manager: create vector"] = c => Rag(c).CreateVectorSearchIndexAsync(),
        ["rag manager: create search"] = c => Rag(c).CreateSearchIndexAsync(),
        ["rag manager: create hybrid"] = c => Rag(c).CreateHybridAsync(),
        ["rag manager: ensure vector"] = c => Rag(c).EnsureVectorSearchIndexAsync(),
        ["rag manager: ensure search"] = c => Rag(c).EnsureSearchIndexAsync(),
        ["rag manager: ensure hybrid"] = c => Rag(c).EnsureHybridAsync(),
        ["rag manager: update vector"] = c => Rag(c).UpdateVectorSearchIndexAsync(),
        ["rag manager: update search"] = c => Rag(c).UpdateSearchIndexAsync(),
        ["rag manager: drop vector"] = c => Rag(c).DropVectorSearchIndexAsync(),
        ["rag manager: drop search"] = c => Rag(c).DropSearchIndexAsync(),
        ["rag manager: wait vector"] = c => Rag(c).WaitUntilVectorSearchIndexReadyAsync(),
        ["rag manager: wait search"] = c => Rag(c).WaitUntilSearchIndexReadyAsync(),
        ["rag provider: validate search"] = c => RagProvider(c, MongoDBSearchMode.FullText).ValidateSearchIndexAsync(),
        ["rag provider: validate hybrid"] =
            c => RagProvider(c, MongoDBSearchMode.HybridRrf).ValidateHybridSearchCapabilityAsync(),
    };

    [Fact]
    public async Task AnIndexCallThatCannotReachTheServerIsAConnectionFailure()
    {
        // All at once: each call waits for the driver to give up on finding a server.
        string[] wrong = await Task.WhenAll(Calls.Select(async call =>
        {
            Exception? failure = await Record.ExceptionAsync(() => call.Value(LazyCollection.Create()));
            return failure is MongoDBConnectionException { InnerException: TimeoutException }
                ? ""
                : $"{call.Key}: {failure?.GetType().Name ?? "no exception"}";
        }));

        Assert.All(wrong, static outcome => Assert.Equal("", outcome));
    }

    private static MongoDBMemoryIndexManager Memory(IMongoCollection<BsonDocument> collection) => new(collection, Vector);

    private static MongoDBMemoryProvider MemoryProvider(IMongoCollection<BsonDocument> collection) =>
        new(collection, new RecordingEmbeddingGenerator(), 3, _ => throw new InvalidOperationException("no agent runs here"));

    private static MongoDBRAGIndexManager Rag(IMongoCollection<BsonDocument> collection) => new(collection, Vector, Search);

    private static MongoDBRAGProvider RagProvider(IMongoCollection<BsonDocument> collection, MongoDBSearchMode mode) =>
        new(collection, new RecordingEmbeddingGenerator(), 3, new MongoDBRAGProviderOptions { SearchMode = mode });
}
