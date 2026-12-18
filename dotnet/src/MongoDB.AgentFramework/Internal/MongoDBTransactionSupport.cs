using MongoDB.Bson;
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

    /// <summary>
    /// Aborts an open transaction with a short deadline of its own. A cancelled caller's token would stop the driver
    /// from sending abortTransaction at all, leaving the transaction (and its writes) open on the server until
    /// the server reaps it 60 to 90 s later.
    /// </summary>
    internal static async Task AbortWithOwnDeadlineAsync(IClientSessionHandle session)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await session.AbortTransactionAsync(timeout.Token).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Best effort: the kill below and the server's own expiry are the backstops.
        catch (Exception)
        {
        }
#pragma warning restore CA1031
    }

    /// <summary>
    /// Ends a cancelled transaction on the server. The driver aborts and commits with the caller's cancelled token,
    /// which marks the transaction ended without sending abortTransaction or commitTransaction, so the server keeps
    /// it (and its writes) open until it reaps it, 60-90 s later; later work on that session can conflict until
    /// then. Killing our own session needs no privilege. Best effort and not awaited, so the kill adds no delay (the
    /// awaited abort before it can: up to its 5 s deadline when the network is what failed); the session is marked
    /// dirty so the driver never reuses it.
    /// </summary>
    internal static void EndServerTransaction(IClientSessionHandle session, IMongoClient client)
    {
        BsonDocument lsid;
        try
        {
            lsid = session.WrappedCoreSession.Id;
            session.WrappedCoreSession.MarkDirty();
        }
#pragma warning disable CA1031 // Best effort: the server reaps the transaction on its own.
        catch (Exception)
        {
            return;
        }

        _ = KillSessionAsync(client, lsid);
    }

    // The kill goes out on another connection, so the server can run it before a command the cancelled call had
    // already sent; when that command is the one that starts the transaction, it starts after the kill and stays open.
    // The session is dirty and never reused, so killing it again later cannot touch anyone else's work.
    private static readonly TimeSpan[] KillDelays = [TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)];

    private static async Task KillSessionAsync(IMongoClient client, BsonDocument lsid)
    {
        foreach (TimeSpan delay in KillDelays)
        {
            try
            {
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                }

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await client.GetDatabase("admin").RunCommandAsync<BsonDocument>(
                    new BsonDocument("killSessions", new BsonArray { lsid }),
                    cancellationToken: timeout.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
#pragma warning restore CA1031
    }
}
