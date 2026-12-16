namespace MongoDB.AgentFramework.Tests.Infrastructure;

public static class MongoTestEnvironment
{
    internal const string DefaultAtlasLocalImage = "mongodb/mongodb-atlas-local:latest";

    // Day-to-day the tests run on `latest`, and the fixture checks for a newer image and pulls it when there is one.
    // Any run, local or CI, can pin another version by setting ATLAS_LOCAL_IMAGE to a full image reference (empty or
    // whitespace means the default), so another version needs no code change. CI sets it from dotnet/atlas-local-image.txt
    // (a dated pin) for PR/push builds and Evergreen, and the weekly dotnet-atlas-local-matrix.yml workflow runs other
    // versions (R-065). Undated tags (`latest`, `preview`, `8.3.2`) are rebuilt in
    // place, so the tag alone doesn't say which build ran: check with
    // `docker run --rm --entrypoint mongod <image> --version`. A dated tag is immutable.
    // Hybrid search ($rankFusion) needs MongoDB 8 or later.
    public static string AtlasLocalImage { get; } = ResolveAtlasLocalImage();

    internal static string ResolveAtlasLocalImage()
    {
        string? configured = Environment.GetEnvironmentVariable("ATLAS_LOCAL_IMAGE");
        return string.IsNullOrWhiteSpace(configured) ? DefaultAtlasLocalImage : configured.Trim();
    }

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
