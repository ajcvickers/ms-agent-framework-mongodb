using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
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
/// The container starts on first use, not when the assembly fixture is created: xUnit creates assembly fixtures
/// before any test runs, even when a filter such as <c>Category!=Integration</c> selects no integration test, and
/// unit-only runs must not need Docker or pay for a container start. Integration tests call
/// <see cref="EnsureStartedAsync"/> (in their <c>InitializeAsync</c>) before reading <see cref="MongoTestEnvironment.Uri"/>.
/// A failed start is cached, so every integration test fails fast with the same exception.
/// </para>
/// <para>
/// This file and <see cref="MongoTestEnvironment"/> are also compiled into IngestionSamples.Tests (linked in its
/// project file), so each test assembly has its own fixture and its own container.
/// </para>
/// </remarks>
public sealed class AtlasLocalFixture : IAsyncLifetime
{
    private const string LoopbackAddress = "127.0.0.1";

    private static readonly Lazy<Task> s_start = new(StartAsync);
    private static IContainer? s_container;

    public static Task EnsureStartedAsync() => s_start.Value;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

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
            if (s_container is not null)
            {
                await s_container.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task StartAsync()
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
                await s_container.StartAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is not DockerUnavailableException && s_container.State == TestcontainersStates.Undefined)
            {
                // The container was never created. Testcontainers leaves State Undefined until after creation, so this
                // covers everything before it (Ryuk start, `docker info`, image inspect, pull, container create), not
                // only the pull: say so, and use the local copy; a missing one fails again below, with the image name.
                Console.Error.WriteLine(
                    $"Atlas Local: failed before the container was created (image check, pull or container create) " +
                    $"for {image} ({exception.GetType().Name}: {FirstLine(exception.Message)}); using the local image " +
                    "if present; see the inner exception if it fails.");
                s_container = Build(image, pullAlways: false);
                await s_container.StartAsync().ConfigureAwait(false);
            }
        }
        catch (DockerUnavailableException exception)
        {
            throw new InvalidOperationException(MongoTestEnvironment.UnavailableMessage + $" Image: {image}.", exception);
        }
        catch (Exception exception) when (s_container is { State: TestcontainersStates.Undefined })
        {
            throw new InvalidOperationException(
                MongoTestEnvironment.UnavailableMessage +
                $" The image {image} is not available locally and the container could not be created: {FirstLine(exception.Message)}",
                exception);
        }

        MongoTestEnvironment.Uri =
            $"mongodb://{LoopbackAddress}:{s_container.GetMappedPublicPort(27017)}/?directConnection=true";
        await LogServerBuildAsync(image).ConfigureAwait(false);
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

    private static IContainer Build(string image, bool pullAlways) =>
        // Testcontainers 4.17 obsoletes the parameterless ContainerBuilder() + WithImage(...) form.
        // The container has no authentication, so publish its port on the loopback interface only.
        new ContainerBuilder(image)
            .WithImagePullPolicy(pullAlways ? PullPolicy.Always : PullPolicy.Missing)
            .WithPortBinding(27017, assignRandomHostPort: true)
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
