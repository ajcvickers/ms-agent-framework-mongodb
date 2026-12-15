using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// Server error replies a real deployment can't be made to produce on demand (for example look-alikes of the
/// "transactions unsupported" reply), for tests that inject them through <see cref="FaultInjector"/>.
/// </summary>
internal static class ServerErrors
{
    /// <summary>Builds a <see cref="MongoCommandException"/> whose exception message is the literal "insert" (the command document is empty); the server code and errmsg come from the result document.</summary>
    public static MongoCommandException CommandFailed(int code, string message) =>
        new(
            new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            "insert",
            new BsonDocument(),
            new BsonDocument { { "ok", 0 }, { "code", code }, { "errmsg", message } });

    /// <summary>Like <see cref="CommandFailed(int, string)"/>, with the <c>codeName</c> in the result document too.</summary>
    public static MongoCommandException CommandFailed(int code, string codeName, string message) =>
        new(
            new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            "command failed",
            new BsonDocument(),
            new BsonDocument { { "ok", 0 }, { "code", code }, { "codeName", codeName }, { "errmsg", message } });
}
