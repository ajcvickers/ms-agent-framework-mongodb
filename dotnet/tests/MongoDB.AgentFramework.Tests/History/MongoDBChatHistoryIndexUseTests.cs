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
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryIndexUseTests : IAsyncLifetime
{
    private static readonly string[] SessionFields = ["lsid", "txnNumber", "startTransaction", "autocommit", "$db",
        "$clusterTime", "readConcern", "writeConcern", "$readPreference", "maxTimeMS"];

    private RealDatabase _db = null!;

    public async ValueTask InitializeAsync() =>
        _db = await HistoryRealServerTestBase.OpenSharedAsync(GetType());

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    public async Task LoadsClearsAndCounterRepairsUseTheSessionIndexes()
    {
        string database = _db.Name;
        var recorder = new CommandRecorder { DatabaseName = database };
        using MongoClient recording = RecordingClients.Create(
            MongoTestEnvironment.Uri, recorder);
        IMongoCollection<BsonDocument> collection =
            recording.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        var options = new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "index", AgentId = "index",
        };
        await using var provider = new MongoDBChatHistoryProvider(collection, options);
        await provider.EnsureIndexesAsync();
        // Other sessions' messages, so a collection scan is visible in docsExamined.
        foreach (string other in new[] { "o1", "o2", "o3" })
        {
            await provider.SaveMessagesAsync(new(other), Enumerable.Range(0, 20)
                .Select(i => new ChatMessage(ChatRole.User, $"m{i}") { MessageId = $"m{i}" }).ToArray());
        }

        await provider.SaveMessagesAsync(new("s"), [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        await collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_kind", "sequence") & Builders<BsonDocument>.Filter.Eq("session_id", "s"),
            Builders<BsonDocument>.Update.Set("sequence", 0L));

        recorder.Clear();
        await provider.SaveMessagesAsync(new("s"), [new ChatMessage(ChatRole.User, "b") { MessageId = "b" }]); // repairs
        BsonDocument repairFind = recorder.Documents.Single(d => d.Contains("find") && d.Contains("sort"));
        recorder.Clear();
        await provider.GetMessagesAsync(new("s"));
        BsonDocument load = recorder.Documents.Single(d => d.Contains("find"));
        recorder.Clear();
        await provider.ClearMessagesAsync(new("s"));
        BsonDocument messageDelete = recorder.Documents.Where(d => d.Contains("delete")).ElementAt(1);

        foreach ((string name, BsonDocument command) in new[]
                 { ("repair", repairFind), ("load", load), ("clear", messageDelete) })
        {
            BsonDocument explainable = MongoDB.Bson.Serialization.BsonSerializer.Deserialize<BsonDocument>(command.ToBson());
            foreach (string field in SessionFields)
            {
                explainable.Remove(field);
            }

            BsonDocument explain = await _db.Database.RunCommandAsync<BsonDocument>(
                new BsonDocument { { "explain", explainable }, { "verbosity", "executionStats" } });
            BsonDocument stats = explain["executionStats"].AsBsonDocument;
            Assert.True(
                stats["totalDocsExamined"].ToInt64() <= 2,
                $"{name} examined {stats["totalDocsExamined"]} documents: {explain["queryPlanner"]["winningPlan"]}");
        }
    }

    /// <summary>
    /// Every command a clear sends, on both paths (one transaction; batches outside a transaction, then one), uses the
    /// session's indexes: none is a collection scan and none examines more than the cleared session's own documents,
    /// though the collection also holds other sessions' and other tenants' documents. A clear sends no command that this
    /// test cannot explain other than cursor and transaction control.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(5)]
    [InlineData(MongoDBChatHistoryProvider.ClearBatchSize + 5)]
    public async Task EveryCommandAClearSendsUsesTheSessionIndexes(int messages)
    {
        string database = _db.Name;
        IMongoCollection<BsonDocument> raw = _db.Collection("chat_history");
        var recorder = new CommandRecorder { DatabaseName = database };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        IMongoCollection<BsonDocument> collection =
            recording.GetDatabase(database).GetCollection<BsonDocument>("chat_history");
        var options = new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "index", AgentId = "index",
        };
        await using var provider = new MongoDBChatHistoryProvider(collection, options);
        await provider.EnsureIndexesAsync();
        // Other sessions of the same agent, and the same session id under another user, tenant and agent.
        (string AgentId, MongoDBSessionIdentity Identity)[] neighbours =
        [
            (options.AgentId, new("o1")),
            (options.AgentId, new("o2")),
            (options.AgentId, new("s", userId: "other-user")),
            (options.AgentId, new("s", tenantId: "other-tenant")),
            ("other-agent", new("s")),
        ];
        foreach ((string agentId, MongoDBSessionIdentity identity) in neighbours)
        {
            await using var neighbour = new MongoDBChatHistoryProvider(collection, options with { AgentId = agentId });
            await neighbour.SaveMessagesAsync(identity, Enumerable.Range(0, 20)
                .Select(i => new ChatMessage(ChatRole.User, $"m{i}") { MessageId = $"m{i}" }).ToArray());
        }

        await provider.SaveMessagesAsync(new("s"), [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        FilterDefinition<BsonDocument> own =
            Builders<BsonDocument>.Filter.Eq("tenant_id", BsonNull.Value) &
            Builders<BsonDocument>.Filter.Eq("application_id", "index") &
            Builders<BsonDocument>.Filter.Eq("agent_id", "index") &
            Builders<BsonDocument>.Filter.Eq("user_id", BsonNull.Value) &
            Builders<BsonDocument>.Filter.Eq("session_id", "s");
        BsonDocument first = await raw.Find(own & Builders<BsonDocument>.Filter.Eq("_kind", "message")).SingleAsync();
        await LargeHistory.InsertAsync(raw, LargeHistory.Copies(first, messages));
        await raw.UpdateOneAsync(
            own & Builders<BsonDocument>.Filter.Eq("_kind", "sequence"),
            Builders<BsonDocument>.Update.Set("sequence", (long)messages));

        List<BsonDocument> before = await _db.DocumentsAsync("chat_history");
        recorder.Clear();
        long cleared = await provider.ClearMessagesAsync(new("s"));
        IReadOnlyList<BsonDocument> commands = recorder.Documents;
        // The large row takes the batched path: one full batch is deleted outside a transaction, the small row none.
        Assert.Equal(
            messages / MongoDBChatHistoryProvider.ClearBatchSize,
            HistoryRealServerTestBase.NonTransactionalDeletes(recorder));
        List<BsonDocument> after = await _db.DocumentsAsync("chat_history");

        Assert.Equal(messages, cleared);
        // The clear removed the session's messages and its counter, and nothing of the neighbours.
        long sessionDocuments = before.Count - after.Count;
        Assert.Equal(messages + 1L, sessionDocuments);
        Assert.Equal(neighbours.Length * 21, after.Count);

        // Put the session back as it was before the clear, so each command is explained against at least as many
        // documents as it saw (conservative: the commands after the first batch delete ran against fewer).
        await raw.DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);
        await LargeHistory.InsertAsync(raw, before);

        string[] control = ["getMore", "killCursors", "commitTransaction", "abortTransaction"];
        string[] explainable = ["find", "delete", "update", "findAndModify", "aggregate", "count", "distinct"];
        var findings = new List<string>();
        var explained = new List<string>();
        foreach (BsonDocument command in commands)
        {
            string name = command.GetElement(0).Name;
            if (control.Contains(name))
            {
                continue;
            }

            Assert.True(explainable.Contains(name), $"A clear sent a '{name}' command, which this test does not explain.");
            BsonDocument explainableCommand =
                MongoDB.Bson.Serialization.BsonSerializer.Deserialize<BsonDocument>(command.ToBson());
            foreach (string field in SessionFields)
            {
                explainableCommand.Remove(field);
            }

            BsonDocument explain = await _db.Database.RunCommandAsync<BsonDocument>(
                new BsonDocument { { "explain", explainableCommand }, { "verbosity", "executionStats" } });
            BsonValue winningPlan = explain["queryPlanner"]["winningPlan"];
            BsonDocument stats = explain["executionStats"].AsBsonDocument;
            long examined = stats["totalDocsExamined"].ToInt64();
            bool scans = HasStage(winningPlan, "COLLSCAN") || HasStage(stats, "COLLSCAN");
            string summary = $"{name} {Filter(command)}: stages {string.Join(" > ", Stages(winningPlan))}, " +
                $"docsExamined {examined} (session documents {sessionDocuments}, collection {before.Count})";
            explained.Add(summary);
            if (scans || examined > sessionDocuments)
            {
                findings.Add(summary);
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(string.Join(Environment.NewLine, explained));
        // The read of the first batch, the counter delete and the message delete, at least.
        Assert.True(explained.Count >= 3, string.Join(Environment.NewLine, explained));
        Assert.True(findings.Count == 0, "Scans: " + string.Join(Environment.NewLine, findings));
    }

    private static bool HasStage(BsonValue value, string stage) => value switch
    {
        BsonDocument document =>
            (document.TryGetValue("stage", out BsonValue name) && name == stage) ||
            document.Values.Any(child => HasStage(child, stage)),
        BsonArray array => array.Any(child => HasStage(child, stage)),
        _ => false,
    };

    private static IEnumerable<string> Stages(BsonValue value) => value switch
    {
        BsonDocument document =>
            (document.TryGetValue("stage", out BsonValue name) && name.IsString ? [name.AsString] : Array.Empty<string>())
                .Concat(document.Values.SelectMany(Stages)),
        BsonArray array => array.SelectMany(Stages),
        _ => [],
    };

    // The filter of a find or of the single statement of a delete or update, without a long $in list.
    private static string Filter(BsonDocument command)
    {
        BsonValue filter = command.GetElement(0).Name switch
        {
            "find" => command.GetValue("filter", new BsonDocument()),
            "delete" => command["deletes"][0]["q"],
            "update" => command["updates"][0]["q"],
            _ => command.GetValue("query", new BsonDocument()),
        };
        string json = filter.ToJson();
        return json.Length > 300 ? json.Substring(0, 300) + "..." : json;
    }
}
