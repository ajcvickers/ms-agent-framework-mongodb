using CustomerSupport.Stores;
using Microsoft.Agents.AI;
using MongoDB.AgentFramework;

namespace Microsoft.Extensions.DependencyInjection;

public static class SupportStoreServiceCollectionExtensions
{
    /// <summary>
    /// Adds <see cref="MongoSupportStore"/> and the MongoDB components it uses. An <c>IMongoClient</c> and an embedding
    /// generator must be registered too.
    /// </summary>
    public static IServiceCollection AddMongoSupportStore(this IServiceCollection services, MongoSupportStoreOptions options)
    {
        services.AddMongoDBAgentFramework(options.DatabaseName)
            .AddRetriever(rag =>
            {
                rag.CollectionName = "help_articles";
                rag.VectorDimensions = options.EmbeddingDimensions;
                // Vector and full-text results are fused by the server, in one query.
                rag.SearchMode = MongoDBSearchMode.HybridRrf;
                rag.VectorIndexName = MongoSupportStore.VectorIndex;
                rag.SearchIndexName = MongoSupportStore.TextIndex;
                rag.SearchTextFieldNames = MongoSupportStore.SearchedFields;
                // A model that also sees a URL may cite that instead of the title.
                rag.SourceUrlFieldName = null;
                rag.MaxResults = 3;
            })
            .AddCheckpointStore(checkpoints => checkpoints.WorkflowId = "refund")
            // One of each serves every customer: whose conversation a run belongs to comes from the identity on its session.
            .AddChatHistory(history =>
            {
                history.CollectionName = "chat_history";
                history.ApplicationId = MongoSupportStore.ApplicationId;
                history.AgentId = MongoSupportStore.AgentId;
                history.Retention = options.ConversationRetention;
            })
            .AddMemory(memory =>
            {
                memory.CollectionName = "memories";
                memory.VectorDimensions = options.EmbeddingDimensions;
                memory.ApplicationId = MongoSupportStore.ApplicationId;
                memory.Retention = TimeSpan.FromDays(365);
                memory.MinScore = options.MinMemoryScore;
                memory.VectorIndexName = MongoSupportStore.MemoryVectorIndex;
                memory.VectorFieldName = MongoSupportStore.MemoryVectorField;
                // Only what the customer says: a model that recalls its own old answer repeats it instead of searching again.
                memory.StorageInputResponseMessageFilter = static _ => [];
            })
            .AddSessionStore(sessions =>
            {
                sessions.ApplicationId = MongoSupportStore.ApplicationId;
                sessions.AgentId = MongoSupportStore.AgentId;
                sessions.Retention = options.ConversationRetention;
            });
        return services.AddSingleton(options).AddSingleton<MongoSupportStore>();
    }
}
