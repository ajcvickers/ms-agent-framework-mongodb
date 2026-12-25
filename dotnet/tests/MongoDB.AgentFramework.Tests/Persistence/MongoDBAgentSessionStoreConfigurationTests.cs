using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Persistence;

public sealed class MongoDBAgentSessionStoreConfigurationTests
{
    [Fact]
    public void ValidateAcceptsMinimalRequiredScope()
    {
        var options = new MongoDBAgentSessionStoreOptions
        {
            ApplicationId = "app",
            AgentId = "agent",
        };

        options.Validate();
    }

    [Theory]
    [InlineData("", "agent")]
    [InlineData(" ", "agent")]
    [InlineData(null, "agent")]
    public void ValidateRejectsMissingApplicationId(string? applicationId, string agentId)
    {
        var options = new MongoDBAgentSessionStoreOptions
        {
            ApplicationId = applicationId!,
            AgentId = agentId,
        };

        Assert.Throws<MongoDBConfigurationException>(options.Validate);
    }

    [Fact]
    public void ValidateRejectsMissingAgentId()
    {
        var options = new MongoDBAgentSessionStoreOptions { ApplicationId = "app", AgentId = " " };

        Assert.Throws<MongoDBConfigurationException>(options.Validate);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ValidateRejectsNonPositiveDurations(int seconds)
    {
        var duration = TimeSpan.FromSeconds(seconds);
        Assert.Throws<MongoDBConfigurationException>(() =>
            new MongoDBAgentSessionStoreOptions
            {
                ApplicationId = "app",
                AgentId = "agent",
                Retention = duration,
            }.Validate());
        Assert.Throws<MongoDBConfigurationException>(() =>
            new MongoDBAgentSessionStoreOptions
            {
                ApplicationId = "app",
                AgentId = "agent",
                RetrievalTimeout = duration,
            }.Validate());
        Assert.Throws<MongoDBConfigurationException>(() =>
            new MongoDBAgentSessionStoreOptions
            {
                ApplicationId = "app",
                AgentId = "agent",
                PersistenceTimeout = duration,
            }.Validate());
    }
}
