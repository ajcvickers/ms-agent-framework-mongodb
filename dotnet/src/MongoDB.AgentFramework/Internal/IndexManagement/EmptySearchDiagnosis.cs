using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Globalization;

namespace MongoDB.AgentFramework.Internal.IndexManagement;

/// <summary>
/// Looks at one search index after a search found nothing (<c>DiagnoseEmptySearch</c>): MongoDB answers a search against a
/// missing or unbuilt index with an empty result, not an error. It warns once for each problem, and again when the index has
/// worked in between. It changes nothing about the search, and never names the index in the log.
/// </summary>
/// <param name="logger">Where it warns.</param>
/// <param name="component">What the log calls the component.</param>
/// <param name="kind">What the log calls the index.</param>
internal sealed class EmptySearchDiagnosis(ILogger logger, string component, string kind)
{
    private const int None = 0;
    private const int Missing = 1;
    private const int NotQueryable = 2;
    private const int Failed = 3;

    // The last problem warned about.
    private int _reported;

    /// <summary>A result proves that the index answers, so a later problem is a new one.</summary>
    public void FoundSomething() => Volatile.Write(ref _reported, None);

    /// <summary>A failure to look is logged at debug level only. Cancellation, a deadline among it, is thrown.</summary>
    public async Task InspectAsync(
        Func<CancellationToken, Task<BsonDocument?>> findIndex, CancellationToken cancellationToken)
    {
        int problem;
        try
        {
            BsonDocument? index = await findIndex(cancellationToken).ConfigureAwait(false);
            // What matters is whether the index answers queries, so the listing's own queryable flag decides (a STALE
            // index that is still queryable is not a problem); only a missing or FAILED index is judged by status.
            problem = MongoDBSearchIndexes.Classify(index) switch
            {
                MongoDBIndexStatus.Missing => Missing,
                MongoDBIndexStatus.Failed => Failed,
                _ => index!.GetValue("queryable", false).ToBoolean() ? None : NotQueryable,
            };
        }
        catch (Exception exception) when (
            exception is MongoException or MongoDBAgentFrameworkException or TimeoutException)
        {
            // Cancellation and the retrieval deadline win over a failure the driver reported because of them.
            cancellationToken.ThrowIfCancellationRequested();
            string reason = exception.GetType().Name;
            if ((exception as MongoCommandException ?? exception.InnerException as MongoCommandException) is { } command)
            {
                reason += $" (code {command.Code.ToString(CultureInfo.InvariantCulture)})";
            }

            // The reason is a type name and a server code: never the exception message, which can name the index.
            logger.LogDebug(
                "MongoDB {Component} could not inspect the {Kind} after an empty search: {Reason}.", component, kind, reason);
            return;
        }

        if (Interlocked.Exchange(ref _reported, problem) == problem)
        {
            return;
        }

        switch (problem)
        {
            case Missing:
                logger.LogWarning(
                    "The configured MongoDB {Component} {Kind} was not found; searches return no results until it exists.",
                    component,
                    kind);
                break;
            case NotQueryable:
                logger.LogWarning(
                    "The configured MongoDB {Component} {Kind} is not yet queryable; searches return no results until it is.",
                    component,
                    kind);
                break;
            case Failed:
                logger.LogWarning(
                    "The configured MongoDB {Component} {Kind} is in a failed state; searches may return no results until it is rebuilt.",
                    component,
                    kind);
                break;
        }
    }
}
