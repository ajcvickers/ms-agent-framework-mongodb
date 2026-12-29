using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Docker.DotNet.Models;

[assembly: AssemblyFixture(typeof(MongoDB.AgentFramework.Tests.Infrastructure.StandaloneMongoFixture))]

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// A standalone <c>mongod</c> (no replica set, so no transactions) for capability tests only, one container per test
/// process. Like <see cref="AtlasLocalFixture"/> it starts on first use (<see cref="GetUriAsync"/>), never when the
/// assembly fixture is created, and a failed start is cached and rethrown. An external deployment
/// (<c>MONGODB_URI</c>) can't be made standalone, so tests that need this skip when <see cref="MongoTestEnvironment.IsExternalDeployment"/>
/// is true (R-057).
/// </summary>
public sealed class StandaloneMongoFixture : IAsyncLifetime
{
    // Pinned by digest: the official image has no dated tags and its version tags are rebuilt in place. This is
    // MongoDB 8.0.40, the image `mongo:8.0` resolved to on 2026-12-10.
    // Check with `docker run --rm --entrypoint mongod <image> --version`.
    public const string Image =
        "mongo:8.0.40@sha256:c64925bc6136f6046740ea268a9d0e6a989121bbc4bb788c944520005c368fb6";

    private const string LoopbackAddress = "127.0.0.1";

    private static readonly Lazy<Task<string>> s_start = new(StartAsync);
    private static IContainer? s_container;

    public static Task<string> GetUriAsync() => s_start.Value;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (s_container is not null)
        {
            await s_container.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<string> StartAsync()
    {
        if (MongoTestEnvironment.IsExternalDeployment)
        {
            throw new InvalidOperationException(
                "R-057: a standalone mongod can't be created when MONGODB_URI points at an existing deployment.");
        }

        try
        {
            // The container has no authentication, so publish its port on the loopback interface only. The plain
            // mongo image has no health check, so wait for mongod's own "Waiting for connections" log line. Do not run
            // mongosh in the container to ping it: root's HOME there is /data/db, so mongosh writes lock files under
            // it as root, and the image's entrypoint chowns everything under /data/db that is not owned by mongodb
            // (under `set -e`). A lock file that mongosh removes between the entrypoint's find and its chown makes
            // the entrypoint exit with code 1 and the container never starts. That is a rare race, but it fails every
            // test that needs this container for the rest of the process.
            s_container = new ContainerBuilder(Image)
                .WithPortBinding(27017, assignRandomHostPort: true)
                .WithCreateParameterModifier(parameters =>
                {
                    parameters.HostConfig ??= new HostConfig();
                    parameters.HostConfig.PortBindings ??= new Dictionary<string, IList<PortBinding>>();
                    parameters.HostConfig.PortBindings["27017/tcp"] =
                        [new PortBinding { HostIP = LoopbackAddress, HostPort = "0" }];
                })
                .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Waiting for connections"))
                .Build();
            await s_container.StartAsync().ConfigureAwait(false);
        }
        catch (DockerUnavailableException exception)
        {
            throw new InvalidOperationException(MongoTestEnvironment.UnavailableMessage, exception);
        }

        return $"mongodb://{LoopbackAddress}:{s_container.GetMappedPublicPort(27017)}/?directConnection=true";
    }
}
