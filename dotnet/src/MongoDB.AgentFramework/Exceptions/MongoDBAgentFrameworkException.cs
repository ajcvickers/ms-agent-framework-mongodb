namespace MongoDB.AgentFramework;

/// <summary>
/// Base exception for errors raised by MongoDB Agent Framework integrations. A failure with no type of its own, such as a
/// document that can't be stored or read, is raised as this; the driver's exception, if there is one, is the inner
/// exception.
/// </summary>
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

    /// <summary>Whether the same call may succeed if it is made again later.</summary>
    public virtual bool IsTransient => false;
}
