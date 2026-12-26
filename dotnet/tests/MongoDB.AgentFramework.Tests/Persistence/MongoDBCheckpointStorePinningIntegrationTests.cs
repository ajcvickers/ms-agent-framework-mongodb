using MongoDB.AgentFramework.Tests.History;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>The checkpoint transaction pins read preference and write concern, whatever the client defaults are.</summary>
public sealed class MongoDBCheckpointStorePinningIntegrationTests : IAsyncLifetime
{
    private const string CollectionName = "checkpoints";

    private RealDatabase _db = null!;

    public async ValueTask InitializeAsync() =>
        _db = await RealDatabase.ForSharedTestAsync(GetType(), CollectionName);

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "integration-persistence")]
    [Trait("Category", "Integration")]
    public async Task ASaveCommitsWithMajorityOnAClientDefaultingToAWeakWriteConcernAndSecondaryReads()
    {
        var recorder = new CommandRecorder { DatabaseName = _db.Name };
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(MongoTestEnvironment.Uri);
        settings.ReadPreference = ReadPreference.Secondary;
        settings.WriteConcern = WriteConcern.W1;
        settings.ClusterConfigurator = builder =>
            builder.Subscribe<MongoDB.Driver.Core.Events.CommandStartedEvent>(recorder.Record);
        using var client = new MongoClient(settings);
        var store = new MongoDBCheckpointStore(
            client.GetDatabase(_db.Name).GetCollection<BsonDocument>(CollectionName),
            new MongoDBCheckpointStoreOptions
            {
                TenantId = "tenant",
                WorkflowId = "workflow",
            });
        recorder.Clear();

        await store.CreateCheckpointAsync("run", JsonDocument.Parse("""{"step":1}""").RootElement);

        IReadOnlyList<string> commands = recorder.Commands;
        int commit = commands.ToList().IndexOf("commitTransaction");
        Assert.True(commit >= 0);
        Assert.Equal("majority", recorder.Documents[commit]["writeConcern"]["w"].AsString);

    }
}
