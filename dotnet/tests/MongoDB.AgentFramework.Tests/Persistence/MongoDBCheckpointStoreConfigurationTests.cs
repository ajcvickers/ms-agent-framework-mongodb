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
                ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
            });

    [Fact]
    public void ValidateAcceptsMinimalRequiredScope()
    {
        var options = new MongoDBCheckpointStoreOptions
        {
            WorkflowId = "workflow",
            ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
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
            ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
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
            ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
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
                DefaultExpiration = duration,
                ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
            }.Validate());
        Assert.Throws<MongoDBConfigurationException>(() =>
            new MongoDBCheckpointStoreOptions
            {
                WorkflowId = "workflow",
                RetrievalTimeout = duration,
                ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
            }.Validate());
        Assert.Throws<MongoDBConfigurationException>(() =>
            new MongoDBCheckpointStoreOptions
            {
                WorkflowId = "workflow",
                PersistenceTimeout = duration,
                ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
            }.Validate());
    }

    [Fact]
    public void ValidateRejectsAContinuationTokenSigningKeyShorterThanTheMinimumLength()
    {
        var options = new MongoDBCheckpointStoreOptions
        {
            WorkflowId = "workflow",
            ContinuationTokenSigningKey = new byte[MongoDBCheckpointStoreOptions.MinimumContinuationTokenSigningKeyLength - 1],
        };

        Assert.Throws<MongoDBConfigurationException>(options.Validate);
    }

    [Fact]
    public void ValidateAcceptsAContinuationTokenSigningKeyAtExactlyTheMinimumLength()
    {
        var options = new MongoDBCheckpointStoreOptions
        {
            WorkflowId = "workflow",
            ContinuationTokenSigningKey = new byte[MongoDBCheckpointStoreOptions.MinimumContinuationTokenSigningKeyLength],
        };

        options.Validate();
    }

    [Fact]
    public void ValidateRejectsANullContinuationTokenSigningKey()
    {
        var options = new MongoDBCheckpointStoreOptions
        {
            WorkflowId = "workflow",
            ContinuationTokenSigningKey = null!,
        };

        Assert.Throws<MongoDBConfigurationException>(options.Validate);
    }

    [Fact]
    public void ToStringRedactsTheContinuationTokenSigningKey()
    {
        var options = new MongoDBCheckpointStoreOptions
        {
            WorkflowId = "workflow",
            ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
        };

        string rendered = options.ToString() ?? string.Empty;

        Assert.DoesNotContain(Convert.ToBase64String(CheckpointStoreTestSigningKey.Bytes), rendered);
        Assert.Contains("redacted", rendered, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ConstructorTrimsScopeIdentifiers()
    {
        var options = new MongoDBCheckpointStoreOptions
        {
            TenantId = " tenant ",
            WorkflowId = " workflow ",
            ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
        };

        var store = new MongoDBCheckpointStore(LazyCollection.Create(), options);

        Assert.False(store.OwnsClient);
    }

    [Fact]
    public void ConstructorRejectsNullOptions()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new MongoDBCheckpointStore(LazyCollection.Create(), null!));
    }

    [Fact]
    public void ConstructorRejectsNullCollection()
    {
        var options = new MongoDBCheckpointStoreOptions
        {
            WorkflowId = "workflow",
            ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
        };
        Assert.Throws<ArgumentNullException>(() =>
            new MongoDBCheckpointStore((IMongoCollection<BsonDocument>)null!, options));
    }

    [Fact]
    public async Task DisposeAsyncIsIdempotentWhenClientIsCallerOwned()
    {
        MongoDBCheckpointStore store = LazyStore();

        await store.DisposeAsync();
        await store.DisposeAsync();

        Assert.False(store.OwnsClient);
    }

    // The two tests below fail before the store's first server call. Over LazyCollection a regression that reached the
    // server first would fail with a server-selection timeout instead of the expected exception.

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(10_001)]
    public async Task ListCheckpointsAsyncRejectsAnOutOfRangeLimit(int limit)
    {
        MongoDBCheckpointStore store = LazyStore();

        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => store.ListCheckpointsAsync("session", limit));
    }

    [Fact]
    public async Task SaveCheckpointAsyncRejectsAnUndefinedPayload()
    {
        MongoDBCheckpointStore store = LazyStore();

        MongoDBMappingException exception = await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            store.SaveCheckpointAsync("session", "cp-1", default(System.Text.Json.JsonElement)));

        Assert.IsType<InvalidOperationException>(exception.InnerException);
    }
}
