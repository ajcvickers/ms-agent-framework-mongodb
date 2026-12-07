using MongoDB.AgentFramework.Tests.History;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>The checkpoint transaction pins read preference and write concern, whatever the client defaults are.</summary>
public sealed class MongoDBCheckpointStorePinningIntegrationTests : IAsyncLifetime
{
    private string? _database;
    private MongoClient _admin = null!;

    public async ValueTask InitializeAsync()
    {
        await AtlasLocalFixture.EnsureStartedAsync();
        _admin = new MongoClient(MongoTestEnvironment.Uri);
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null)
        {
            await _admin.DropDatabaseAsync(_database);
        }

        _admin.Dispose();
    }

    [Fact]
    [Trait("Category", "integration-persistence")]
    [Trait("Category", "Integration")]
    public async Task ASaveCommitsWithMajorityOnAClientDefaultingToAWeakWriteConcernAndSecondaryReads()
    {
        _database = MongoTestEnvironment.CreateDatabaseName("checkpointpin");
        var recorder = new CommandRecorder { DatabaseName = _database };
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(MongoTestEnvironment.Uri);
        settings.ReadPreference = ReadPreference.Secondary;
        settings.WriteConcern = WriteConcern.W1;
        settings.ClusterConfigurator = builder =>
            builder.Subscribe<MongoDB.Driver.Core.Events.CommandStartedEvent>(recorder.Record);
        using var client = new MongoClient(settings);
        var store = new MongoDBCheckpointStore(
            client.GetDatabase(_database).GetCollection<BsonDocument>("checkpoints"),
            new MongoDBCheckpointStoreOptions
            {
                TenantId = "tenant",
                WorkflowId = "workflow",
                ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
            });
        recorder.Clear();

        MongoDBCheckpointRecord saved = await store.SaveCheckpointAsync(
            "run", "root", JsonDocument.Parse("""{"step":1}""").RootElement);

        Assert.Equal(1L, saved.Sequence);
        IReadOnlyList<string> commands = recorder.Commands;
        int commit = commands.ToList().IndexOf("commitTransaction");
        Assert.True(commit >= 0);
        Assert.Equal("majority", recorder.Documents[commit]["writeConcern"]["w"].AsString);

        // The read that decides whether a retry already stored this checkpoint goes to the primary; a lagging
        // secondary could miss the first attempt's write and make the retry report a false conflict.
        Assert.All(
            Enumerable.Range(0, commands.Count).Where(index => commands[index] == "find"),
            index => Assert.True(
                !recorder.Documents[index].Contains("$readPreference") ||
                recorder.Documents[index]["$readPreference"]["mode"] == "primary",
                recorder.Documents[index].ToString()));
    }
}
