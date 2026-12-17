namespace MongoDB.AgentFramework.Tests.Infrastructure;

public static class MongoTestEnvironment
{
    // Pinned to an immutable, date-stamped tag. This build is MongoDB 8.3.2 (mongot 1.69.0), the image `latest`
    // resolved to locally on 2026-12-02 (digest sha256:d969ee06...); the undated `8.3.2` tag is rebuilt in place.
    // Check with `docker run --rm --entrypoint mongod mongodb/mongodb-atlas-local:<tag> --version`.
    // Hybrid search ($rankFusion) needs MongoDB 8 or later.
    public const string AtlasLocalImage = "mongodb/mongodb-atlas-local:8.3.2-20260608T114107Z";

    internal const string UnavailableMessage =
        "MongoDB is not available. Integration tests need Docker running (for the Atlas-local container) " +
        "or MONGODB_URI set to an existing deployment.";

    private static string? s_uri;

    /// <summary>
    /// True when <c>MONGODB_URI</c> points the tests at an existing deployment instead of the per-process Atlas-local
    /// container, so server-wide settings and topology are not the test process's to change.
    /// </summary>
    public static bool IsExternalDeployment =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MONGODB_URI"));

    public static string Uri
    {
        get => s_uri ?? throw new InvalidOperationException(UnavailableMessage);
        internal set => s_uri = value;
    }

    // Work AtlasLocalFixture runs when the test process ends against an external deployment (IsExternalDeployment), such
    // as dropping the class-scoped shared test databases; with the per-process container nothing runs (the container is
    // removed). Only reached under its own lock, through AddExternalCleanup and RunExternalCleanupsAsync.
    private static readonly List<Func<Task>> s_externalCleanups = [];

    internal static void AddExternalCleanup(Func<Task> cleanup)
    {
        lock (s_externalCleanups)
        {
            s_externalCleanups.Add(cleanup);
        }
    }

    internal static bool HasExternalCleanup(Func<Task> cleanup)
    {
        lock (s_externalCleanups)
        {
            return s_externalCleanups.Contains(cleanup);
        }
    }

    /// <summary>Runs the registered external-deployment cleanups (see <see cref="RunCleanupsAsync"/>).</summary>
    internal static Task RunExternalCleanupsAsync()
    {
        List<Func<Task>> cleanups;
        lock (s_externalCleanups)
        {
            cleanups = [.. s_externalCleanups];
        }

        return RunCleanupsAsync(cleanups);
    }

    /// <summary>Runs every cleanup in order, even after one fails, then throws the failures together.</summary>
    internal static async Task RunCleanupsAsync(IEnumerable<Func<Task>> cleanups)
    {
        var failures = new List<Exception>();
        foreach (Func<Task> cleanup in cleanups)
        {
            try
            {
                await cleanup().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }

        if (failures.Count > 0)
        {
            throw new AggregateException("Cleanup of the external deployment failed; test databases may be left on it.", failures);
        }
    }

    // MongoDB database names are limited to 63 bytes; truncate the test name, never the unique suffix.
    public static string CreateDatabaseName(string testName) =>
        $"aftest_{(testName.Length > 40 ? testName[..40] : testName)}_{Guid.NewGuid().ToString("N")[..8]}";
}
