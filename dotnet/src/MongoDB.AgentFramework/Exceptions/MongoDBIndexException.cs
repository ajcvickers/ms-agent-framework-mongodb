namespace MongoDB.AgentFramework;

/// <summary>Why an index is not usable.</summary>
public enum MongoDBIndexErrorReason
{
    /// <summary>The index does not exist.</summary>
    Missing,

    /// <summary>The index exists with another definition.</summary>
    Mismatch,

    /// <summary>The index is still being built.</summary>
    NotReady,

    /// <summary>The server failed to build the index. It does not recover without being repaired.</summary>
    Failed,

    /// <summary>The identity may not perform the index operation.</summary>
    Privilege,
}

/// <summary>Raised when a required MongoDB index is missing, different, not ready, failed or not permitted.</summary>
public class MongoDBIndexException : MongoDBAgentFrameworkException
{
    /// <summary>Initializes an exception with an actionable message.</summary>
    /// <param name="reason">Why the index is not usable.</param>
    /// <param name="message">The error message.</param>
    public MongoDBIndexException(MongoDBIndexErrorReason reason, string message)
        : base(message)
    {
        Reason = reason;
    }

    /// <summary>Initializes an exception while preserving its underlying cause.</summary>
    /// <param name="reason">Why the index is not usable.</param>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying error.</param>
    public MongoDBIndexException(MongoDBIndexErrorReason reason, string message, Exception innerException)
        : base(message, innerException)
    {
        Reason = reason;
    }

    /// <summary>Why the index is not usable.</summary>
    public MongoDBIndexErrorReason Reason { get; }

    /// <inheritdoc />
    public override bool IsTransient => Reason == MongoDBIndexErrorReason.NotReady;
}
