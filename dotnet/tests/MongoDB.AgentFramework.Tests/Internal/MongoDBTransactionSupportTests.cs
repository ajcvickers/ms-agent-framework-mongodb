using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Internal;

public sealed class MongoDBTransactionSupportTests
{
    [Fact]
    public void ServerCodeTwentyWithTransactionNumbersIsUnsupported() =>
        Assert.True(MongoDBTransactionSupport.IsUnsupported(
            ServerErrors.CommandFailed(20, "Transaction numbers are only allowed on a replica set member or mongos")));

    [Fact]
    public void ClientSideStandaloneNotSupportedExceptionIsUnsupported() =>
        Assert.True(MongoDBTransactionSupport.IsUnsupported(
            new NotSupportedException("Standalone servers do not support transactions.")));

    [Theory]
    [InlineData(20, "some other illegal operation")]
    [InlineData(11000, "Transaction numbers")]
    public void OtherCommandErrorsAreNot(int code, string message) =>
        Assert.False(MongoDBTransactionSupport.IsUnsupported(ServerErrors.CommandFailed(code, message)));

    [Fact]
    public void UnrelatedExceptionsAreNot()
    {
        Assert.False(MongoDBTransactionSupport.IsUnsupported(new NotSupportedException("something else")));
        Assert.False(MongoDBTransactionSupport.IsUnsupported(new InvalidOperationException("do not support transactions")));
    }
}
