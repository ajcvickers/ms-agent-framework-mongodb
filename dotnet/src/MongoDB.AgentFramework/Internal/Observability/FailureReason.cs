using MongoDB.Driver;
using System.Globalization;
using System.Text;

namespace MongoDB.AgentFramework.Internal.Observability;

/// <summary>
/// Says in a log why something failed: the types of the exception and its causes, and the server's error code. Never an
/// exception's message, which can name hosts, indexes or stored values.
/// </summary>
internal static class FailureReason
{
    public static string Describe(Exception exception)
    {
        var reason = new StringBuilder();
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (reason.Length > 0)
            {
                reason.Append(": ");
            }

            reason.Append(current.GetType().Name);
            if (current is MongoCommandException command)
            {
                reason.Append(" (code ").Append(command.Code.ToString(CultureInfo.InvariantCulture));
                if (!string.IsNullOrEmpty(command.CodeName))
                {
                    reason.Append(", ").Append(command.CodeName);
                }

                reason.Append(')');
            }
        }

        return reason.ToString();
    }
}
