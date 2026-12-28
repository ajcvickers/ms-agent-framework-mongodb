using CustomerSupport;
using Microsoft.Agents.AI;
using MongoDB.AgentFramework;
using MongoDB.Driver;

namespace Microsoft.Extensions.DependencyInjection;

public static class CustomerSupportServices
{
    /// <summary>
    /// Adds <see cref="SupportAgent"/> and everything it uses. An <c>IMongoClient</c>, a chat client and an embedding generator
    /// must be registered too.
    /// </summary>
    public static IServiceCollection AddCustomerSupport(this IServiceCollection services, CustomerSupportOptions options)
    {
        services.AddMongoDBAgentFramework(options.DatabaseName)
            .AddRetriever(rag =>
            {
                rag.CollectionName = "help_articles";
                rag.VectorDimensions = options.EmbeddingDimensions;
                // Vector and full-text results are fused by the server, in one query.
                rag.SearchMode = MongoDBSearchMode.HybridRrf;
                rag.VectorIndexName = DatabaseSetup.HelpVectorIndex;
                rag.SearchIndexName = "help_text";
                rag.SearchTextFieldNames = ["text", "source.name"];
                // A model that also sees a URL may cite that instead of the title.
                rag.SourceUrlFieldName = null;
                rag.MaxResults = 3;
            })
            .AddCheckpointStore(checkpoints => checkpoints.WorkflowId = "refund")
            // One of each serves every customer: whose conversation a run belongs to comes from the identity on its session.
            .AddChatHistory(history =>
            {
                history.CollectionName = "chat_history";
                history.ApplicationId = SupportAgent.ApplicationId;
                history.AgentId = SupportAgent.Id;
                history.Retention = options.ConversationRetention;
            })
            .AddMemory(memory =>
            {
                memory.CollectionName = "memories";
                memory.VectorDimensions = options.EmbeddingDimensions;
                memory.ApplicationId = SupportAgent.ApplicationId;
                memory.Retention = TimeSpan.FromDays(365);
                memory.MinScore = options.MinMemoryScore;
                memory.VectorIndexName = DatabaseSetup.MemoryVectorIndex;
                memory.VectorFieldName = DatabaseSetup.MemoryVectorField;
            })
            .AddSessionStore(sessions =>
            {
                sessions.ApplicationId = SupportAgent.ApplicationId;
                sessions.AgentId = SupportAgent.Id;
                sessions.Retention = options.ConversationRetention;
            });

        // Gives the model the tool search_help, which finds help-centre passages by meaning and by keyword.
        services.AddSingleton(static provider => provider.GetRequiredService<MongoDBRetriever>().CreateTextSearchProvider(static search =>
        {
            search.SearchTime = TextSearchProviderOptions.TextSearchBehavior.OnDemandFunctionCalling;
            search.FunctionToolName = "search_help";
            search.FunctionToolDescription = "Searches the help centre.";
            search.CitationsPrompt = "Cite each passage you use by its source, in square brackets.";
        }));

        return services
            .AddSingleton(options)
            .AddSingleton(provider => provider.GetRequiredService<IMongoClient>().GetDatabase(options.DatabaseName))
            .AddSingleton<Shop>()
            .AddSingleton<RefundService>()
            .AddSingleton<SupportAgent>()
            .AddSingleton<CustomerData>()
            .AddSingleton<DatabaseSetup>()
            .AddSingleton<RefundFeed>()
            .AddHostedService(static provider => provider.GetRequiredService<RefundFeed>());
    }
}
