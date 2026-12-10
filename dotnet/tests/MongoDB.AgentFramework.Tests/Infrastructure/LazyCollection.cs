using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// A real collection whose client has no server behind it, so tests of constructors, options and lifecycle need no
/// Docker and no double. The store itself issues no operation, but <c>new MongoClient(...)</c> starts the cluster's
/// background monitors, which try to connect to 127.0.0.1:1 at once and fail. The driver shares a cluster per process
/// by settings key, so every <see cref="Create"/> call shares one; any operation fails after the short
/// server-selection timeout.
/// </summary>
public static class LazyCollection
{
    private const string Unreachable = "mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=500";

    public static IMongoCollection<BsonDocument> Create() =>
        new MongoClient(Unreachable)
            .GetDatabase("lazy")
            .GetCollection<BsonDocument>("lazy");

    /// <summary>
    /// An unreachable connection string with a unique application name, which gives its client its own driver
    /// cluster, so disposing one test's client can't affect another's.
    /// </summary>
    public static string UnreachableConnectionString(string appPrefix) =>
        $"{Unreachable}&appName={appPrefix}-{Guid.NewGuid():N}";
}
