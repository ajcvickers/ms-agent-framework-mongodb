using MongoDB.AgentFramework.Internal;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;

namespace MongoDB.AgentFramework.Tests.Internal;

public sealed class MongoDBTransactionSupportTests
{
    [Fact]
    public void ServerCodeTwentyWithTransactionNumbersIsUnsupported() =>
        Assert.True(MongoDBTransactionSupport.IsUnsupported(
            Command(20, "Transaction numbers are only allowed on a replica set member or mongos")));

    [Fact]
    public void ClientSideStandaloneNotSupportedExceptionIsUnsupported() =>
        Assert.True(MongoDBTransactionSupport.IsUnsupported(
            new NotSupportedException("Standalone servers do not support transactions.")));

    [Theory]
    [InlineData(20, "some other illegal operation")]
    [InlineData(11000, "Transaction numbers")]
    public void OtherCommandErrorsAreNot(int code, string message) =>
        Assert.False(MongoDBTransactionSupport.IsUnsupported(Command(code, message)));

    [Fact]
    public void UnrelatedExceptionsAreNot()
    {
        Assert.False(MongoDBTransactionSupport.IsUnsupported(new NotSupportedException("something else")));
        Assert.False(MongoDBTransactionSupport.IsUnsupported(new InvalidOperationException("do not support transactions")));
    }

    private static MongoCommandException Command(int code, string message) =>
        new(
            new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            "insert",
            new BsonDocument(),
            new BsonDocument { { "ok", 0 }, { "code", code }, { "errmsg", message } });
}
