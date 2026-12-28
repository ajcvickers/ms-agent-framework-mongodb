using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;
using Docker.DotNet.Models;
using MongoDB.Bson;
using MongoDB.Driver;

[assembly: AssemblyFixture(typeof(MongoDB.AgentFramework.Tests.Infrastructure.AtlasLocalFixture))]

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// One Atlas-local container per test process, unless MONGODB_URI points at an existing deployment.
/// Atlas-local is a single-node replica set with Atlas Search and Vector Search, so transactions,
/// $vectorSearch, $search and $rankFusion all work.
/// </summary>
/// <remarks>
/// <para>
/// The container starts in <see cref="InitializeAsync"/>, before any test runs, when the run includes an integration
/// test (<see cref="TestRunSetup"/> knows): xUnit's per-test <c>Timeout</c> includes the test's <c>InitializeAsync</c>, so
/// a cold start (image pull plus container start, about a minute on CI) inside the first test would be counted against
/// that test's 30 s or 60 s timeout. Unit-only runs must not need Docker or pay for a container start, so they start
/// nothing. <see cref="PrewarmVariable"/> forces either: <c>1</c> always starts it there, <c>0</c> leaves it to the first
/// test that needs it. Integration tests call
/// <see cref="EnsureStartedAsync"/> (in their <c>InitializeAsync</c>) before reading <see cref="MongoTestEnvironment.Uri"/>.
/// A failed start is cached, so every integration test fails fast with the same exception.
/// </para>
/// <para>
/// The search service (mongot) builds two indexes at a time unless told otherwise, whatever the machine, and most of a
/// build is waiting; so many tests creating an index at once queued for it (R-084). A start script placed before the
/// image's own on its PATH raises that to <see cref="IndexBuildsAtOnce"/>. It works on the 9.x images; the 8.x ones
/// start mongot without a config file and are left as they are.
/// </para>
/// <para>
/// Once its own container is up, the fixture warms the search service (mongot) with a throwaway vector index, so the
/// slow first index of a cold mongot is not paid inside a test (<see cref="WarmUpAsync"/>);
/// <see cref="WarmUpVariable"/>=<c>0</c> skips that.
/// </para>
/// <para>
/// The search service embeds for an <c>autoEmbed</c> index by calling Voyage AI, which costs money. Here it calls
/// <see cref="VoyageStandIn"/> instead, unless <see cref="VoyageKeyVariable"/> holds a key for the real service.
/// </para>
/// <para>
/// This file, <see cref="VoyageStandIn"/>, <see cref="MongoTestEnvironment"/> and <see cref="TestRunSetup"/> are also compiled into
/// IngestionSamples.Tests (linked in its project file), so each test assembly has its own fixture and its own container.
/// Keep them self-contained (MongoDB.Driver, Testcontainers and xUnit only).
/// </para>
/// </remarks>
public sealed class AtlasLocalFixture : IAsyncLifetime
{
    private const string LoopbackAddress = "127.0.0.1";

    /// <summary>Forces or prevents starting the container before any test runs; see <see cref="ShouldPrewarm"/>.</summary>
    internal const string PrewarmVariable = "AF_TEST_PREWARM_ATLAS";

    /// <summary><c>0</c> or <c>false</c> skips the mongot warm-up; see <see cref="IsWarmUpRequested"/>.</summary>
    internal const string WarmUpVariable = "AF_TEST_WARMUP_ATLAS";

    /// <summary>A Voyage AI key, to run the automated embedding tests against the real service.</summary>
    internal const string VoyageKeyVariable = "AF_TEST_VOYAGE_API_KEY";

    private const int IndexBuildsAtOnce = 16;

    private static readonly byte[] s_searchStartScript = System.Text.Encoding.ASCII.GetBytes(
        $$"""
        #!/bin/sh
        config=
        previous=
        for argument in "$@"; do
          [ "$previous" = --config ] && config=$argument
          previous=$argument
        done
        if [ -w "$config" ] && ! grep -q '^advancedConfigs:' "$config"; then
          printf 'advancedConfigs:\n  replication:\n    mongodb:\n      numConcurrentInitialSyncs: {{IndexBuildsAtOnce}}\n' >> "$config"
        fi
        exec /opt/mongot/mongot "$@"

        """.Replace("\r\n", "\n"));

    // The EF Core provider's test server uses the same bound for acquiring its container.
    private static readonly TimeSpan s_prewarmTimeout = TimeSpan.FromMinutes(5);

    // How long DisposeAsync (or a timed-out prewarm) waits for an unfinished start before removing its container, and
    // how long a timed-out prewarm spends on that wait plus the removal.
    private static readonly TimeSpan s_abandonedStartWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_abandonedStartCleanup = TimeSpan.FromSeconds(60);

    private static readonly object s_startLock = new();
    private static Task? s_start;
    private static IContainer? s_container;
    private static VoyageStandIn? s_voyage;

    /// <summary>
    /// How long the warm-up's vector index took to become queryable on this process's own container, or null when no
    /// warm-up finished (not started yet, skipped with <see cref="WarmUpVariable"/>, failed, or an external deployment).
    /// </summary>
    internal static long? WarmUpMilliseconds { get; private set; }

    /// <summary>
    /// Whether the search service of this process's own container logged that it uses its default for the number of index
    /// builds at once, so the start script did not work; null before the start or on an external deployment.
    /// </summary>
    internal static bool? IndexBuildsAtOnceDefaulted { get; private set; }

    /// <summary>
    /// Set only by the assembly fixture's <see cref="InitializeAsync"/>: true when the start had already completed when it
    /// returned (a prewarmed start), false when prewarm was not requested; null before it ran.
    /// </summary>
    internal static bool? StartedByPrewarm { get; private set; }

    public static Task EnsureStartedAsync() => Start(CancellationToken.None, WarmUpBound(prewarmed: false));

    // The first caller starts the container and its token bounds that start; later callers share the same task, so a
    // failed (or timed-out) start is cached.
    private static Task Start(CancellationToken cancellationToken, TimeSpan warmUpBound)
    {
        lock (s_startLock)
        {
            return s_start ??= StartAsync(cancellationToken, warmUpBound);
        }
    }

    /// <summary>
    /// The warm-up's bound: generous for a prewarmed start (outside any test), short for a lazy start inside the first
    /// test, so the warm-up can't eat that test's 30 s budget (on timeout it logs its line and the test carries on).
    /// </summary>
    internal static TimeSpan WarmUpBound(bool prewarmed) =>
        prewarmed ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(15);

    public async ValueTask InitializeAsync()
    {
        if (!ShouldPrewarm(Environment.GetEnvironmentVariable(PrewarmVariable), TestRunSetup.IntegrationTestsSelected))
        {
            StartedByPrewarm = false;
            return;
        }

        // A failed start fails here, so the whole run fails with the fixture's exception: clearer than every
        // integration test failing with it one by one. With MONGODB_URI set this returns at once (no container).
        using var timeout = new CancellationTokenSource(s_prewarmTimeout);
        try
        {
            await Start(timeout.Token, WarmUpBound(prewarmed: true)).WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (timeout.IsCancellationRequested)
        {
            // The start saw the cancellation too; give it a moment to stop, then remove any container it created, so a
            // host without the Testcontainers reaper is not left with an orphan. Bounded and best effort: Docker may be
            // what hung, and the TimeoutException below must be the one thrown.
            using var cleanup = new CancellationTokenSource(s_abandonedStartCleanup);
            try
            {
                await DisposeContainerAfterStartAsync().WaitAsync(cleanup.Token).ConfigureAwait(false);
            }
            catch (Exception cleanupException)
            {
                Console.Error.WriteLine(
                    $"Atlas Local: removing the container after the start timed out failed " +
                    $"({cleanupException.GetType().Name}: {FirstLine(cleanupException.Message)}).");
            }

            throw new TimeoutException(
                $"Atlas Local ({MongoTestEnvironment.AtlasLocalImage}) did not start within " +
                $"{s_prewarmTimeout.TotalMinutes:0} minutes (the fixture starts it before any test runs; " +
                $"{PrewarmVariable}=0 leaves it to the first test that needs it).",
                exception);
        }

        // Read from the start task itself, not assumed: the test that checks this proves the start happened here.
        lock (s_startLock)
        {
            StartedByPrewarm = s_start is { Status: System.Threading.Tasks.TaskStatus.RanToCompletion };
        }
    }

    /// <summary>
    /// True for <c>1</c> or <c>true</c>, false for <c>0</c> or <c>false</c> (any case, surrounding whitespace ignored, as
    /// <see cref="MongoTestEnvironment"/> does for the image); anything else, empty or unset prewarms when the run includes
    /// integration tests.
    /// </summary>
    internal static bool ShouldPrewarm(string? value, bool integrationTestsSelected) =>
        value?.Trim().ToUpperInvariant() switch
        {
            "1" or "TRUE" => true,
            "0" or "FALSE" => false,
            _ => integrationTestsSelected,
        };

    /// <summary>
    /// False for <c>0</c> or <c>false</c> (any case, surrounding whitespace ignored); anything else, empty or unset warms up.
    /// </summary>
    internal static bool IsWarmUpRequested(string? value) =>
        value?.Trim() is not { } trimmed ||
        (trimmed != "0" && !string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase));

    public async ValueTask DisposeAsync()
    {
        try
        {
            // An external deployment outlives the process, so what the tests left on it (the class-scoped shared
            // databases) is dropped here; the per-process container is simply removed.
            if (MongoTestEnvironment.IsExternalDeployment)
            {
                await MongoTestEnvironment.RunExternalCleanupsAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await DisposeContainerAfterStartAsync().ConfigureAwait(false);
        }
    }

    // Waits (bounded) for a start that is still running, such as one a timed-out prewarm gave up on, so the container it
    // is creating is removed rather than orphaned; then removes the container. Safe to call twice.
    private static async Task DisposeContainerAfterStartAsync()
    {
        Task? start;
        lock (s_startLock)
        {
            start = s_start;
        }

        // A start still running after this wait is abandoned (it may still create a container, or log or warm up without
        // the prewarm token): that only happens in a run that has already failed and is shutting down, so it is left.
        if (start is { IsCompleted: false })
        {
            using var wait = new CancellationTokenSource(s_abandonedStartWait);
            try
            {
                await start.WaitAsync(wait.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Its outcome is reported elsewhere (or was abandoned); only the container matters here.
            }
        }

        IContainer? container = Interlocked.Exchange(ref s_container, null);
        if (container is not null)
        {
            await container.DisposeAsync().ConfigureAwait(false);
        }

        Interlocked.Exchange(ref s_voyage, null)?.Dispose();
    }

    private static async Task StartAsync(CancellationToken cancellationToken, TimeSpan warmUpBound)
    {
        string? external = Environment.GetEnvironmentVariable("MONGODB_URI");
        if (!string.IsNullOrWhiteSpace(external))
        {
            MongoTestEnvironment.Uri = external;
            return;
        }

        string image = MongoTestEnvironment.AtlasLocalImage;
        try
        {
            // Undated tags are rebuilt in place, so the check for a newer image runs on every start (Testcontainers'
            // PullPolicy.Always is a `docker pull`: the daemon compares the registry digest and downloads layers only
            // when they differ; concurrent pulls of one image from parallel test processes share the download). A dated
            // tag is immutable, so a local copy is enough.
            s_container = Build(image, pullAlways: !IsDatedTag(image));
            try
            {
                await s_container.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is not DockerUnavailableException && s_container.State == TestcontainersStates.Undefined &&
                !cancellationToken.IsCancellationRequested)
            {
                // The container was never created. Testcontainers leaves State Undefined until after creation, so this
                // covers everything before it (Ryuk start, `docker info`, image inspect, pull, container create), not
                // only the pull: say so, and use the local copy; a missing one fails again below, with the image name.
                Console.Error.WriteLine(
                    $"Atlas Local: failed before the container was created (image check, pull or container create) " +
                    $"for {image} ({exception.GetType().Name}: {FirstLine(exception.Message)}); using the local image " +
                    "if present; see the inner exception if it fails.");
                s_container = Build(image, pullAlways: false);
                await s_container.StartAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (DockerUnavailableException exception)
        {
            throw new InvalidOperationException(MongoTestEnvironment.UnavailableMessage + $" Image: {image}.", exception);
        }
        catch (Exception exception) when (
            s_container is { State: TestcontainersStates.Undefined } && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                MongoTestEnvironment.UnavailableMessage +
                $" The image {image} is not available locally and the container could not be created: {FirstLine(exception.Message)}",
                exception);
        }

        MongoTestEnvironment.Uri =
            $"mongodb://{LoopbackAddress}:{s_container.GetMappedPublicPort(27017)}/?directConnection=true";
        (string output, _) = await s_container.GetLogsAsync(ct: cancellationToken).ConfigureAwait(false);
        IndexBuildsAtOnceDefaulted = output.Contains("numConcurrentInitialSyncs not configured");
        await LogServerBuildAsync(image).ConfigureAwait(false);
        await WarmUpAsync(warmUpBound).ConfigureAwait(false);
    }

    // Own container only (StartAsync returns before this for MONGODB_URI). The first vector index on a cold mongot takes
    // several seconds to become queryable (much longer under a burst of parallel test classes), later ones a second or
    // two; the EF Core provider's tests warm it the same way. Best effort: a failure or timeout prints one line and the
    // run carries on. Skipped with AF_TEST_WARMUP_ATLAS=0. Self-contained on purpose (no test helpers), because
    // IngestionSamples.Tests compiles this file too.
    private static async Task WarmUpAsync(TimeSpan bound)
    {
        if (!IsWarmUpRequested(Environment.GetEnvironmentVariable(WarmUpVariable)))
        {
            return;
        }

        const string collectionName = "warmup";
        const string indexName = "warmup_vector_index";
        string databaseName = $"aftest_warmup_{Guid.NewGuid().ToString("N")[..8]}";
        using var client = new MongoClient(MongoTestEnvironment.Uri);
        using var timeout = new CancellationTokenSource(bound);
        try
        {
            IMongoDatabase database = client.GetDatabase(databaseName);
            await database.CreateCollectionAsync(collectionName, cancellationToken: timeout.Token).ConfigureAwait(false);
            IMongoCollection<BsonDocument> collection = database.GetCollection<BsonDocument>(collectionName);
            await collection.InsertOneAsync(
                    new BsonDocument { { "_id", 1 }, { "embedding", new BsonArray { 0.1, 0.2, 0.3 } } },
                    cancellationToken: timeout.Token)
                .ConfigureAwait(false);

            var definition = new BsonDocument(
                "fields",
                new BsonArray
                {
                    new BsonDocument
                    {
                        { "type", "vector" }, { "path", "embedding" }, { "numDimensions", 3 }, { "similarity", "cosine" },
                    },
                });
            var stopwatch = Stopwatch.StartNew();
            await collection.SearchIndexes
                .CreateOneAsync(new CreateSearchIndexModel(indexName, SearchIndexType.VectorSearch, definition), timeout.Token)
                .ConfigureAwait(false);

            TimeSpan pause = TimeSpan.FromMilliseconds(250);
            while (true)
            {
                List<BsonDocument> indexes = await (await collection.SearchIndexes
                        .ListAsync(indexName, cancellationToken: timeout.Token).ConfigureAwait(false))
                    .ToListAsync(timeout.Token).ConfigureAwait(false);
                if (indexes.Any(index => index.TryGetValue("queryable", out BsonValue queryable) && queryable == true))
                {
                    break;
                }

                if (indexes.Any(index => index.TryGetValue("status", out BsonValue status) && status == "FAILED"))
                {
                    throw new InvalidOperationException($"the warm-up vector index is FAILED: {indexes[0].ToJson()}");
                }

                await Task.Delay(pause, timeout.Token).ConfigureAwait(false);
                pause = TimeSpan.FromMilliseconds(Math.Min(pause.TotalMilliseconds * 1.5, 2000));
            }

            WarmUpMilliseconds = Math.Max(1, stopwatch.ElapsedMilliseconds);
            Console.Error.WriteLine($"Atlas Local warm-up: first vector index queryable after {WarmUpMilliseconds} ms");
        }
        catch (Exception exception)
        {
            string reason = exception is OperationCanceledException && timeout.IsCancellationRequested
                ? $"its {bound.TotalSeconds:0} s bound ran out (create, index build or the wait for queryable)"
                : $"{exception.GetType().Name}: {FirstLine(exception.Message)}";
            Console.Error.WriteLine($"Atlas Local warm-up did not finish: {reason}; the tests carry on.");
        }
        finally
        {
            try
            {
                using var dropTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await client.DropDatabaseAsync(databaseName, dropTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best effort: the database lives only as long as this process's container.
            }
        }
    }

    // One line per test process, once the container is up: the tag alone doesn't say which build ran. The image id is
    // not printed: Testcontainers keeps its Docker client internal, so it would need a second Docker client.
    private static async Task LogServerBuildAsync(string image)
    {
        try
        {
            using var client = new MongoClient(MongoTestEnvironment.Uri);
            BsonDocument buildInfo = await client.GetDatabase("admin")
                .RunCommandAsync<BsonDocument>(new BsonDocument("buildInfo", 1)).ConfigureAwait(false);
            Console.Error.WriteLine($"Atlas Local: {image}, MongoDB {buildInfo["version"].AsString}");
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Atlas Local: {image} started (build details unavailable: {exception.GetType().Name})");
        }
    }

    private static ContainerBuilder WithEmbeddingService(ContainerBuilder builder)
    {
        string? key = Environment.GetEnvironmentVariable(VoyageKeyVariable);
        if (!string.IsNullOrWhiteSpace(key))
        {
            return builder.WithEnvironment("VOYAGE_API_KEY", key!.Trim());
        }

        s_voyage ??= new VoyageStandIn();
        builder = builder
            .WithEnvironment("VOYAGE_API_KEY", "stand-in")
            .WithEnvironment("EMBEDDING_PROVIDER_ENDPOINT", s_voyage.Endpoint);
        // Docker Desktop knows the name; on Linux it has to be given.
        return RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
            ? builder.WithExtraHost(VoyageStandIn.HostName, "host-gateway")
            : builder;
    }

    private static IContainer Build(string image, bool pullAlways) =>
        // Testcontainers 4.17 obsoletes the parameterless ContainerBuilder() + WithImage(...) form.
        // The container has no authentication, so publish its port on the loopback interface only.
        WithEmbeddingService(new ContainerBuilder(image))
            .WithImagePullPolicy(pullAlways ? PullPolicy.Always : PullPolicy.Missing)
            .WithPortBinding(27017, assignRandomHostPort: true)
            .WithResourceMapping(
                s_searchStartScript,
                FilePath.Of("/usr/local/bin/mongot"),
                fileMode: UnixFileModes.UserRead | UnixFileModes.UserWrite | UnixFileModes.UserExecute |
                    UnixFileModes.GroupRead | UnixFileModes.GroupExecute | UnixFileModes.OtherRead | UnixFileModes.OtherExecute)
            .WithCreateParameterModifier(parameters =>
            {
                parameters.HostConfig ??= new HostConfig();
                parameters.HostConfig.PortBindings ??= new Dictionary<string, IList<PortBinding>>();
                parameters.HostConfig.PortBindings["27017/tcp"] =
                    [new PortBinding { HostIP = LoopbackAddress, HostPort = "0" }];
            })
            .WithWaitStrategy(Wait.ForUnixContainer().UntilContainerIsHealthy())
            .Build();

    // Date-stamped tags such as 8.3.2-20260608T114107Z and digest references (repo@sha256:...) are immutable.
    internal static bool IsDatedTag(string image) =>
        Regex.IsMatch(image, @":[^:/@]*-\d{8}T\d{6}Z$") || Regex.IsMatch(image, @"@sha256:[0-9a-f]{64}$");

    private static string FirstLine(string message)
    {
        int end = message.IndexOfAny(['\r', '\n']);
        string line = end < 0 ? message : message[..end];
        return line.Length > 160 ? line[..160] + "..." : line;
    }
}
