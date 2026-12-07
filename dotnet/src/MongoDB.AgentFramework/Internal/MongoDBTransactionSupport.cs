using MongoDB.Driver;

namespace MongoDB.AgentFramework.Internal;

/// <summary>Recognizes a deployment that cannot run multi-document transactions.</summary>
internal static class MongoDBTransactionSupport
{
    /// <summary>
    /// True for the two shapes an unsupported deployment produces: the server's code 20 ("Transaction numbers")
    /// and the driver's client-side <see cref="NotSupportedException"/> once the topology is known to be a
    /// standalone server (<c>CoreSession.EnsureTransactionsAreSupported</c>).
    /// </summary>
    internal static bool IsUnsupported(Exception exception) =>
        (exception is MongoCommandException { Code: 20 } command &&
            command.ErrorMessage.Contains("Transaction numbers", StringComparison.OrdinalIgnoreCase)) ||
        (exception is NotSupportedException notSupported &&
            notSupported.Message.Contains("do not support transactions", StringComparison.OrdinalIgnoreCase));
}
