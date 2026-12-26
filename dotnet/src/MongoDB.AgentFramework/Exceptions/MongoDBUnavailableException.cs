namespace MongoDB.AgentFramework;

/// <summary>
/// Raised when MongoDB can't be reached, the connection is lost, or an operation runs out of time. The same call may
/// succeed later. The driver's own exception is the inner exception.
/// </summary>
public class MongoDBUnavailableException : MongoDBAgentFrameworkException
{
    /// <summary>Initializes an exception with an actionable message.</summary>
    /// <param name="message">The error message.</param>
    public MongoDBUnavailableException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes an exception while preserving its underlying cause.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying error.</param>
    public MongoDBUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <inheritdoc />
    public override bool IsTransient => true;
}

// A configured operation deadline expired. Telemetry tells it apart from a lost connection.
internal sealed class MongoDBTimeoutException(string message, Exception innerException)
    : MongoDBUnavailableException(message, innerException);
