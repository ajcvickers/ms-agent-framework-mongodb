using MongoDB.Driver;
using MongoDB.Driver.Core.Events;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

internal static class RecordingClients
{
    /// <summary>A client whose command-started events are recorded, for counting round trips.</summary>
    internal static MongoClient Create(string uri, CommandRecorder recorder)
    {
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(uri);
        settings.ClusterConfigurator = builder => builder.Subscribe<CommandStartedEvent>(recorder.Record);
        return new MongoClient(settings);
    }

    /// <summary>
    /// A client with its own cluster and server-session pool (the application name is part of the driver's cluster
    /// key), as another application instance would have. Clients built from identical settings share one pool, so a
    /// "separate" client of that kind would reuse a stranded server session, whose next transaction number aborts the
    /// stranded transaction and hides the bug.
    /// </summary>
    internal static MongoClient Unshared(bool strictApi = false)
    {
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(MongoTestEnvironment.Uri);
        settings.ApplicationName = "app-" + Guid.NewGuid().ToString("N");
        if (strictApi)
        {
            // killSessions is not part of Stable API version 1.
            settings.ServerApi = new ServerApi(ServerApiVersion.V1, strict: true);
        }

        return new MongoClient(settings);
    }
}
