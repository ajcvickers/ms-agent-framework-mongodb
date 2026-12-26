namespace MongoDB.AgentFramework;

/// <summary>Base exception for errors raised by MongoDB Agent Framework integrations.</summary>
public class MongoDBAgentFrameworkException : Exception
{
    /// <summary>Initializes an exception with an actionable message.</summary>
    /// <param name="message">The error message.</param>
    public MongoDBAgentFrameworkException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes an exception while preserving its underlying cause.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying error.</param>
    public MongoDBAgentFrameworkException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
