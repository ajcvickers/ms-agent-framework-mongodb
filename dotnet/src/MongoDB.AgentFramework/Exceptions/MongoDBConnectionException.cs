namespace MongoDB.AgentFramework;

/// <summary>
/// Raised when an index management or validation call can't connect to MongoDB, or loses its connection. It says nothing
/// about the index or about what the deployment supports. The driver's own exception is the inner exception.
/// </summary>
public sealed class MongoDBConnectionException : MongoDBAgentFrameworkException
{
    /// <summary>Initializes an exception with an actionable message.</summary>
    /// <param name="message">The error message.</param>
    public MongoDBConnectionException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes an exception while preserving its underlying cause.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying error.</param>
    public MongoDBConnectionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
