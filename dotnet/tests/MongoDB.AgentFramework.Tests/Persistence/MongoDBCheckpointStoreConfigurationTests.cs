using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Persistence;

public sealed class MongoDBCheckpointStoreConfigurationTests
{
    // A store with valid minimal options over a collection that has no server behind it.
    private static MongoDBCheckpointStore LazyStore() =>
        new(
            LazyCollection.Create(),
            new MongoDBCheckpointStoreOptions
            {
                WorkflowId = "workflow",
            });

    [Fact]
    public void ValidateAcceptsMinimalRequiredScope()
    {
        var options = new MongoDBCheckpointStoreOptions
        {
            WorkflowId = "workflow",
        };

        options.Validate();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void ValidateRejectsMissingWorkflowId(string workflowId)
    {
        var options = new MongoDBCheckpointStoreOptions
        {
            WorkflowId = workflowId,
        };

        Assert.Throws<MongoDBConfigurationException>(options.Validate);
    }

    [Fact]
    public void ValidateRejectsBlankOptionalTenantId()
    {
        var options = new MongoDBCheckpointStoreOptions
        {
            WorkflowId = "workflow",
            TenantId = " ",
        };

        Assert.Throws<MongoDBConfigurationException>(options.Validate);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ValidateRejectsNonPositiveDurations(int seconds)
    {
        var duration = TimeSpan.FromSeconds(seconds);
        Assert.Throws<MongoDBConfigurationException>(() =>
            new MongoDBCheckpointStoreOptions
            {
                WorkflowId = "workflow",
                Retention = duration,
            }.Validate());
        Assert.Throws<MongoDBConfigurationException>(() =>
            new MongoDBCheckpointStoreOptions
            {
                WorkflowId = "workflow",
                RetrievalTimeout = duration,
            }.Validate());
        Assert.Throws<MongoDBConfigurationException>(() =>
            new MongoDBCheckpointStoreOptions
            {
                WorkflowId = "workflow",
                PersistenceTimeout = duration,
            }.Validate());
    }

    // The test below fails before the store's first server call. Over LazyCollection a regression that reached the
    // server first would fail with a server-selection timeout instead of the expected exception.

    [Fact]
    public async Task CreateCheckpointAsyncRejectsAnUndefinedPayload()
    {
        MongoDBCheckpointStore store = LazyStore();

        MongoDBMappingException exception = await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            store.CreateCheckpointAsync("session", default(System.Text.Json.JsonElement)).AsTask());

        Assert.IsType<InvalidOperationException>(exception.InnerException);
    }
}
