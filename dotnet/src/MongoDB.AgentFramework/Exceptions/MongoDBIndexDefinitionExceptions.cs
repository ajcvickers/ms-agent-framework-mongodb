namespace MongoDB.AgentFramework;

// One internal type for each reason, for the code and telemetry that act on it. Callers see MongoDBIndexException.

internal sealed class MongoDBIndexMissingException(string message)
    : MongoDBIndexException(MongoDBIndexErrorReason.Missing, message);

internal sealed class MongoDBIndexMismatchException(string message)
    : MongoDBIndexException(MongoDBIndexErrorReason.Mismatch, message);

internal sealed class MongoDBIndexNotReadyException(string message)
    : MongoDBIndexException(MongoDBIndexErrorReason.NotReady, message);

// A failed build never becomes ready on its own, so bounded polling must not retry it.
internal sealed class MongoDBIndexFailedException(string message)
    : MongoDBIndexException(MongoDBIndexErrorReason.Failed, message);

internal sealed class MongoDBIndexPrivilegeException : MongoDBIndexException
{
    public MongoDBIndexPrivilegeException(string message)
        : base(MongoDBIndexErrorReason.Privilege, message)
    {
    }

    public MongoDBIndexPrivilegeException(string message, Exception innerException)
        : base(MongoDBIndexErrorReason.Privilege, message, innerException)
    {
    }
}

