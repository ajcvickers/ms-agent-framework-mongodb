using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// The History indexes are partial ({ _kind: "message", scope_discriminator: { $type: "string" } }). The planner uses a
/// partial index only when it can prove the query implies the partial filter, and an equality on scope_discriminator
/// does not imply { $type: "string" } to it, so without an explicit $type term every load, clear and counter repair
/// scans the whole collection (every session's documents).
/// </summary>
public sealed class MongoDBChatHistoryIndexUseTests : IAsyncLifetime
{
    private static readonly string[] SessionFields = ["lsid", "txnNumber", "startTransaction", "autocommit", "$db",
        "$clusterTime", "readConcern", "writeConcern", "$readPreference", "maxTimeMS"];

    private MongoClient _client = null!;
    private readonly List<string> _databases = [];

    public async ValueTask InitializeAsync()
    {
        await AtlasLocalFixture.EnsureStartedAsync();
        _client = new MongoClient(MongoTestEnvironment.Uri);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (string database in _databases)
        {
            await _client.DropDatabaseAsync(database);
        }

        _client?.Dispose();
    }

    [Fact]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    public async Task LoadsClearsAndCounterRepairsUseTheSessionIndexes()
    {
        string database = MongoTestEnvironment.CreateDatabaseName(nameof(MongoDBChatHistoryIndexUseTests));
        _databases.Add(database);
        var recorder = new CommandRecorder { DatabaseName = database };
        using MongoClient recording = TransactionTestInfrastructure.CreateRecordingClient(
            MongoTestEnvironment.Uri, recorder);
        IMongoCollection<BsonDocument> collection =
            recording.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        var options = new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "index", AgentId = "index", SessionId = "s",
        };
        await using var provider = new MongoDBChatHistoryProvider(collection, options);
        await provider.EnsureIndexesAsync();
        // Other sessions' messages, so a collection scan is visible in docsExamined.
        foreach (string other in new[] { "o1", "o2", "o3" })
        {
            await using var neighbour = new MongoDBChatHistoryProvider(collection, options with { SessionId = other });
            await neighbour.SaveMessagesAsync(other, Enumerable.Range(0, 20)
                .Select(i => new ChatMessage(ChatRole.User, $"m{i}") { MessageId = $"m{i}" }).ToArray());
        }

        await provider.SaveMessagesAsync("s", [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        await collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_kind", "sequence") & Builders<BsonDocument>.Filter.Eq("session_id", "s"),
            Builders<BsonDocument>.Update.Set("sequence", 0L));

        recorder.Clear();
        await provider.SaveMessagesAsync("s", [new ChatMessage(ChatRole.User, "b") { MessageId = "b" }]); // repairs
        BsonDocument repairFind = recorder.Documents.Single(d => d.Contains("find") && d.Contains("sort"));
        recorder.Clear();
        await provider.GetMessagesAsync("s");
        BsonDocument load = recorder.Documents.Single(d => d.Contains("find"));
        recorder.Clear();
        await provider.ClearMessagesAsync("s");
        BsonDocument messageDelete = recorder.Documents.Where(d => d.Contains("delete")).ElementAt(1);

        foreach ((string name, BsonDocument command) in new[]
                 { ("repair", repairFind), ("load", load), ("clear", messageDelete) })
        {
            BsonDocument explainable = MongoDB.Bson.Serialization.BsonSerializer.Deserialize<BsonDocument>(command.ToBson());
            foreach (string field in SessionFields)
            {
                explainable.Remove(field);
            }

            BsonDocument explain = await _client.GetDatabase(database).RunCommandAsync<BsonDocument>(
                new BsonDocument { { "explain", explainable }, { "verbosity", "executionStats" } });
            BsonDocument stats = explain["executionStats"].AsBsonDocument;
            Assert.True(
                stats["totalDocsExamined"].ToInt64() <= 2,
                $"{name} examined {stats["totalDocsExamined"]} documents: {explain["queryPlanner"]["winningPlan"]}");
        }
    }
}
