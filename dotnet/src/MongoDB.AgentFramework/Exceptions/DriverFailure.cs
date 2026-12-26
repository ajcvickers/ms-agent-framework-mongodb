using MongoDB.AgentFramework.Internal.IndexManagement;

namespace MongoDB.AgentFramework;

// What a failed read or write is reported as. An unreachable server is the same exception whatever was being done.
internal static class DriverFailure
{
    public static MongoDBAgentFrameworkException Retrieval(string message, Exception cause) =>
        MongoDBSearchIndexes.IsConnectionFailure(cause)
            ? new MongoDBUnavailableException(message, cause)
            : new MongoDBRetrievalException(message, cause);

    public static MongoDBAgentFrameworkException Persistence(string message, Exception cause) =>
        MongoDBSearchIndexes.IsConnectionFailure(cause)
            ? new MongoDBUnavailableException(message, cause)
            : new MongoDBPersistenceException(message, cause);
}
