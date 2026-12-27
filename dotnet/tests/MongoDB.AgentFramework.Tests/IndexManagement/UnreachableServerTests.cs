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
        ["memory provider: ensure vector"] = c => MemoryProvider(c).EnsureVectorSearchIndexAsync(),
        ["memory provider: validate vector"] = c => MemoryProvider(c).ValidateVectorSearchIndexAsync(),
        ["memory provider: ensure"] = c => MemoryProvider(c).EnsureIndexesAsync(),
        ["memory provider: validate"] = c => MemoryProvider(c).ValidateIndexesAsync(),
        ["rag provider: ensure"] = c => RagProvider(c, MongoDBSearchMode.HybridRrf).EnsureIndexesAsync(),
        ["rag provider: validate"] = c => RagProvider(c, MongoDBSearchMode.HybridRrf).ValidateIndexesAsync(),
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
            return failure is MongoDBUnavailableException { InnerException: TimeoutException }
                ? ""
                : $"{call.Key}: {failure?.GetType().Name ?? "no exception"}";
        }));

        Assert.All(wrong, static outcome => Assert.Equal("", outcome));
    }

    private static MongoDBMemoryProvider MemoryProvider(IMongoCollection<BsonDocument> collection) =>
        new(collection, new RecordingEmbeddingGenerator(), new MongoDBMemoryProviderOptions { ApplicationId = "app" });

    private static MongoDBRetriever RagProvider(IMongoCollection<BsonDocument> collection, MongoDBSearchMode mode) =>
        new(collection, new RecordingEmbeddingGenerator(), new MongoDBRetrieverOptions { SearchMode = mode });
}
