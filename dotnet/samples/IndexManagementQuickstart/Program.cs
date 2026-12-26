using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;
using MongoDB.Bson;
using MongoDB.Driver;

// Index setup with least privilege (ADR 0006): deployment-time tooling, running as an identity that may create indexes,
// sets them up and waits until they answer queries. The application then runs as an identity that only validates, which
// changes nothing. In a real deployment the two use different connection strings; here they share one client.
string uri = Environment.GetEnvironmentVariable("MONGODB_URI")
    ?? throw new InvalidOperationException("Set MONGODB_URI.");
string databaseName = Environment.GetEnvironmentVariable("MONGODB_DATABASE")
    ?? throw new InvalidOperationException("Set MONGODB_DATABASE.");
string memoryCollectionName = Environment.GetEnvironmentVariable("MONGODB_MEMORY_COLLECTION")
    ?? "agent_framework_memories";
string ragCollectionName = Environment.GetEnvironmentVariable("MONGODB_RAG_COLLECTION")
    ?? "agent_framework_rag_chunks";

using var client = new MongoClient(uri);
IMongoDatabase database = client.GetDatabase(databaseName);

// What the indexes have to be follows from the options of the components that use them.
var memory = new MongoDBMemoryProvider(database, new SampleEmbeddingGenerator(), new MongoDBMemoryProviderOptions
{
    CollectionName = memoryCollectionName,
    VectorDimensions = 3,
    ApplicationId = "index-management-sample",
});
var rag = new MongoDBRAGProvider(database, new SampleEmbeddingGenerator(), new MongoDBRAGProviderOptions
{
    CollectionName = ragCollectionName,
    VectorDimensions = 3,
    SearchMode = MongoDBSearchMode.HybridRrf,
    VectorIndexName = "agent_framework_rag_vector",
    SearchIndexName = "agent_framework_rag_search",
    SearchTextFieldNames = ["text"],
    MandatoryFilter = MongoDBRAGFilter.Equal("tenant_id", "quickstart"),
});

Console.WriteLine("== Provisioner role: set up (deployment-time identity) ==");
await MongoDBIndexSetup.EnsureIndexesAsync(
    [memory, rag],
    new MongoDBIndexSetupOptions
    {
        Timeout = TimeSpan.FromMinutes(2),
        Progress = new Progress<MongoDBIndexSetupProgress>(
            step => Console.WriteLine($"  {step.CollectionName}.{step.IndexName}: {step.State}")),
    });
Console.WriteLine("  Every index exists and the search indexes answer queries.");

Console.WriteLine();
Console.WriteLine("== Runtime role: validate only (the identity the application runs as) ==");
await MongoDBIndexSetup.ValidateIndexesAsync([memory, rag]);
Console.WriteLine("  Every index matches its component's options.");

Console.WriteLine();
Console.WriteLine("== Cleanup: drop the search indexes (provisioner role only) ==");
IMongoCollection<BsonDocument> memories = database.GetCollection<BsonDocument>(memoryCollectionName);
IMongoCollection<BsonDocument> knowledge = database.GetCollection<BsonDocument>(ragCollectionName);
await memories.SearchIndexes.DropOneAsync("agent_framework_memory");
await knowledge.SearchIndexes.DropOneAsync("agent_framework_rag_vector");
await knowledge.SearchIndexes.DropOneAsync("agent_framework_rag_search");
Console.WriteLine("  Dropped all three search indexes.");

sealed class SampleEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default) =>
        // Index setup embeds nothing.
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
