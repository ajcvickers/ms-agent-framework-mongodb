using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

public sealed class ServerErrorsTests
{
    [Fact]
    public void CommandFailedWithACodeNameCarriesCodeCodeNameAndMessage()
    {
        MongoCommandException exception = ServerErrors.CommandFailed(13, "Unauthorized", "not authorized on db");

        Assert.Equal(13, exception.Code);
        Assert.Equal("Unauthorized", exception.CodeName);
        Assert.Equal("not authorized on db", exception.ErrorMessage);
    }

    [Fact]
    public void CommandFailedWithoutACodeNameLeavesTheCodeNameEmpty()
    {
        MongoCommandException exception = ServerErrors.CommandFailed(20, "IllegalOperation: x");

        Assert.Equal(20, exception.Code);
        Assert.Null(exception.CodeName);
        Assert.Equal("IllegalOperation: x", exception.ErrorMessage);
    }
}
