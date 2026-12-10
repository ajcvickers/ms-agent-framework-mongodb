using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Diagnostics;
using System.Runtime.ExceptionServices;

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>
/// Waits for the server's TTL monitor to delete a real expired document. The monitor normally wakes every 60 s; on the
/// test process's own container the wait sets <c>ttlMonitorSleepSecs</c> to 1 and restores the previous value
/// afterwards. The parameter is server-wide and every test in the process shares one container, so waits run one at a
/// time: no wait restores the value while another still needs it. On an external deployment (<c>MONGODB_URI</c>) the
/// parameter is left alone and the wait allows for the default interval.
/// </summary>
/// <remarks>
/// Another test may be running the monitor fast at any moment, so a caller confirms the document exists before it
/// creates the TTL index, then calls this. The wait itself doesn't check that the document was ever there.
/// </remarks>
internal static class FastTtlMonitor
{
    private static readonly SemaphoreSlim s_gate = new(1, 1);

    public static async Task WaitUntilDeletedAsync(
        IMongoClient client,
        IMongoCollection<BsonDocument> collection,
        FilterDefinition<BsonDocument> filter)
    {
        await s_gate.WaitAsync();
        try
        {
            if (MongoTestEnvironment.IsExternalDeployment)
            {
                await PollAsync(collection, filter, TimeSpan.FromSeconds(150));
                return;
            }

            IMongoDatabase admin = client.GetDatabase("admin");
            BsonDocument reply = await admin.RunCommandAsync<BsonDocument>(SetSleepSeconds(1));
            Exception? pollFailure = null;
            try
            {
                await PollAsync(collection, filter, TimeSpan.FromSeconds(30));
            }
            catch (Exception exception)
            {
                pollFailure = exception;
            }

            // Restore either way, but a failed restore must not hide a failed wait.
            try
            {
                await admin.RunCommandAsync<BsonDocument>(SetSleepSeconds(reply["was"].ToInt32()));
            }
            catch (Exception restoreFailure) when (pollFailure is not null)
            {
                throw new AggregateException(
                    "The TTL wait failed, and restoring ttlMonitorSleepSecs failed too.", pollFailure, restoreFailure);
            }

            if (pollFailure is not null)
            {
                ExceptionDispatchInfo.Capture(pollFailure).Throw();
            }
        }
        finally
        {
            s_gate.Release();
        }
    }

    private static BsonDocument SetSleepSeconds(int seconds) =>
        new() { { "setParameter", 1 }, { "ttlMonitorSleepSecs", seconds } };

    // Polls with a short delay: this waits on a server background process, not on a deadline a fake clock could drive.
    private static async Task PollAsync(
        IMongoCollection<BsonDocument> collection,
        FilterDefinition<BsonDocument> filter,
        TimeSpan bound)
    {
        var elapsed = Stopwatch.StartNew();
        while (await collection.CountDocumentsAsync(filter) > 0)
        {
            if (elapsed.Elapsed > bound)
            {
                Assert.Fail($"The server's TTL monitor had not deleted the expired document after {bound.TotalSeconds} s.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }
}
