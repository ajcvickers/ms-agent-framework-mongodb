using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Text.Json;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>
/// The Session and Checkpoint queries must be bounded by an index, not scan every other tenant's, user's and workflow's
/// documents. The Session list once filtered on the four scope dimensions, which no index has as keys (the index is
/// <c>{ scope_discriminator, session_id }</c>), so every list scanned the whole collection and sorted in memory. Each test
/// records the commands an operation really sends and explains them against a collection that holds many other scopes'
/// documents.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
[FreshDatabase("It creates the stores' indexes, which the shared database's structure check would report.")]
public sealed class MongoDBPersistenceIndexUseTests : IAsyncLifetime
{
    private const string SessionsCollection = "sessions";
    private const string CheckpointsCollection = "checkpoints";
    private const int OwnSessions = 6;
    private const int OwnCheckpoints = 5;

    private static readonly string[] SessionFields = ["lsid", "txnNumber", "startTransaction", "autocommit", "$db",
        "$clusterTime", "readConcern", "writeConcern", "$readPreference", "maxTimeMS", "comment"];

    private static readonly HashSet<string> Explainable = ["find", "update", "delete", "findAndModify"];

    private RealDatabase _db = null!;

    public async ValueTask InitializeAsync() =>
        _db = await RealDatabase.ForSharedTestAsync(GetType(), SessionsCollection, CheckpointsCollection);

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    public async Task SessionListUsesTheScopeIndexAndExaminesOnlyTheListedSessions()
    {
        var recorder = new CommandRecorder { DatabaseName = _db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        IMongoCollection<BsonDocument> collection =
            recording.GetDatabase(_db.Name).GetCollection<BsonDocument>(SessionsCollection);
        // Each session gets its own time: a tie with the session that ended the first page is one more to examine.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        MongoDBAgentSessionStore own = new(collection, Options(), () => now);
        await own.EnsureIndexesAsync();
        await SeedOtherSessionsAsync(collection);
        var agent = new FakeSessionAgent();
        for (int i = 0; i < OwnSessions; i++)
        {
            await own.CreateAsync(new($"s{i}", tenantId: "own"), new TestSession(), agent);
            now += TimeSpan.FromSeconds(1);
        }

        // The second page reads the sessions left after the first, and the one the first ended with: its range starts at
        // that session's updated_at, because others may have been saved in the same millisecond.
        const int SecondPageSessions = 2;

        recorder.Clear();
        MongoDBAgentSessionPage first = await own.ListAsync(null, "own", limit: OwnSessions - 2);
        BsonDocument firstFind = recorder.Documents.Single(d => d.Contains("find"));
        recorder.Clear();
        MongoDBAgentSessionPage second = await own.ListAsync(null, "own", limit: OwnSessions - 2, continuationToken: first.ContinuationToken);
        BsonDocument secondFind = recorder.Documents.Single(d => d.Contains("find"));
        Assert.Equal(OwnSessions - 2, first.Items.Count);
        Assert.Equal(SecondPageSessions, second.Items.Count);

        foreach ((string name, BsonDocument command, int examinedAtMost) in new[]
                 { ("first page", firstFind, OwnSessions - 1), ("second page", secondFind, SecondPageSessions + 1) })
        {
            await AssertBoundedByIndexAsync(name, command, "session_recent", examinedAtMost);
            // The conversations themselves, which can be megabytes each, never leave the server for a listing.
            Assert.Equal(
                new BsonDocument { { "session", 0 }, { "attachments", 0 } }, command["projection"].AsBsonDocument);
        }
    }

    [Fact]
    public async Task OtherSessionQueriesUseAnIndex()
    {
        var recorder = new CommandRecorder { DatabaseName = _db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        IMongoCollection<BsonDocument> collection =
            recording.GetDatabase(_db.Name).GetCollection<BsonDocument>(SessionsCollection);
        MongoDBAgentSessionStore own = new(collection, Options(Retention));
        await own.EnsureIndexesAsync();
        await SeedOtherSessionsAsync(collection);
        var agent = new FakeSessionAgent();
        await own.CreateAsync(new("target", tenantId: "own"), new TestSession(), agent);

        string? current = null;
        var operations = new (string Name, Func<Task> Run)[]
        {
            ("get", () => own.GetAsync(new("target", tenantId: "own"), agent)),
            ("set (upsert)", async () =>
                current = (await own.SetAsync(new("target", tenantId: "own"), new TestSession(), agent)).Version),
            ("set (compare and swap)", () => own.SetAsync(new("target", tenantId: "own"), new TestSession(), agent, expectedVersion: current)),
            ("delete", () => own.DeleteAsync(new("target", tenantId: "own"))),
            ("create after delete", () => own.CreateAsync(new("target", tenantId: "own"), new TestSession(), agent)),
        };
        foreach ((string name, Func<Task> run) in operations)
        {
            recorder.Clear();
            await run();
            BsonDocument[] commands = recorder.Documents.Where(d => Explainable.Contains(d.GetElement(0).Name)).ToArray();
            // Every operation sends at least one explainable command; a dropped one must not pass unnoticed. The create
            // after the delete is an insert, which cannot be explained.
            if (name != "create after delete")
            {
                Assert.True(commands.Length > 0, $"{name} sent no explainable command");
            }

            foreach (BsonDocument command in commands)
            {
                await AssertBoundedByIndexAsync(name, command, indexName: null, examinedAtMost: 1);
            }
        }
    }

    [Fact]
    public async Task CheckpointQueriesUseTheirIndexes()
    {
        var recorder = new CommandRecorder { DatabaseName = _db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        IMongoCollection<BsonDocument> collection =
            recording.GetDatabase(_db.Name).GetCollection<BsonDocument>(CheckpointsCollection);
        MongoDBCheckpointStore own = CreateCheckpointStore(collection, "own", "workflow");
        await own.EnsureIndexesAsync();
        foreach ((string tenant, string workflow) in new[] { ("t1", "workflow"), ("t2", "workflow"), ("own", "other") })
        {
            MongoDBCheckpointStore other = CreateCheckpointStore(collection, tenant, workflow);
            foreach (string session in new[] { "a", "b", "c", "d" })
            {
                for (int i = 0; i < 10; i++)
                {
                    await other.CreateCheckpointAsync(session, Payload());
                }
            }
        }

        // Another session of the same scope, so session_id has to bound the scan too.
        for (int i = 0; i < 20; i++)
        {
            await own.CreateCheckpointAsync("neighbour", Payload());
        }

        var saved = new List<CheckpointInfo>();
        for (int i = 0; i < OwnCheckpoints; i++)
        {
            saved.Add(await own.CreateCheckpointAsync("target", Payload()));
        }

        var operations = new (string Name, Func<Task> Run, string? Index, int ExaminedAtMost)[]
        {
            ("retrieve index", () => own.RetrieveIndexAsync("target").AsTask(), "checkpoint_sequence_lookup", OwnCheckpoints),
            ("load", () => own.RetrieveCheckpointAsync("target", saved[1]).AsTask(), null, 1),
            ("delete", () => own.DeleteCheckpointsAsync("target"), null, OwnCheckpoints),
        };
        foreach ((string name, Func<Task> run, string? index, int examinedAtMost) in operations)
        {
            recorder.Clear();
            await run();
            BsonDocument[] commands = recorder.Documents.Where(d => Explainable.Contains(d.GetElement(0).Name)).ToArray();
            Assert.NotEmpty(commands);
            foreach (BsonDocument command in commands)
            {
                await AssertBoundedByIndexAsync(name, command, index, examinedAtMost);
            }
        }
    }

    [Fact]
    public async Task DeletingAllOfAUsersCheckpointsExaminesOnlyThatUsers()
    {
        var recorder = new CommandRecorder { DatabaseName = _db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        IMongoCollection<BsonDocument> collection =
            recording.GetDatabase(_db.Name).GetCollection<BsonDocument>(CheckpointsCollection);
        MongoDBCheckpointStore own = CreateCheckpointStore(collection, "own", "workflow");
        await own.EnsureIndexesAsync();
        foreach (MongoDBCheckpointStore other in new[] { own, own.ForUser("bob"), own.ForUser("carol") })
        {
            for (int i = 0; i < 20; i++)
            {
                await other.CreateCheckpointAsync($"s{i % 4}", Payload());
            }
        }

        MongoDBCheckpointStore alice = own.ForUser("alice");
        for (int i = 0; i < 4; i++)
        {
            await alice.CreateCheckpointAsync($"s{i % 2}", Payload());
        }

        recorder.Clear();
        await alice.DeleteAllCheckpointsAsync();

        BsonDocument[] commands = recorder.Documents.Where(d => Explainable.Contains(d.GetElement(0).Name)).ToArray();
        // The checkpoints, then the counters.
        Assert.Equal(2, commands.Length);
        foreach (BsonDocument command in commands)
        {
            // Explained after the delete, so what it examines now is at most what is left of the user's.
            await AssertBoundedByIndexAsync("delete all", command, "checkpoint_user_lookup", examinedAtMost: 6);
        }
    }

    // ListAsync's results do not depend on the index: the same sessions, order, pages and isolation as a plain scan.
    [Fact]
    public async Task SessionListKeepsOrderPagingIsolationAndExpiry()
    {
        IMongoCollection<BsonDocument> collection = _db.Collection(SessionsCollection);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var own = new MongoDBAgentSessionStore(collection, Options(), () => now);
        await own.EnsureIndexesAsync();
        var agent = new FakeSessionAgent();
        foreach (string id in new[] { "d", "b", "e", "a", "c" })
        {
            await own.CreateAsync(new(id, tenantId: "listed"), new TestSession(), agent);
            now += TimeSpan.FromSeconds(1);
        }

        await own.CreateAsync(
            new("expired", tenantId: "listed"), new TestSession(), agent, expiresAt: now.AddHours(-1));
        await own.CreateAsync(new("later", tenantId: "listed"), new TestSession(), agent, expiresAt: now.AddHours(1));
        // The same session IDs in every neighbouring scope: another tenant, user, application and agent.
        string[] neighbours = ["a", "b", "c", "d", "e", "f", "z"];
        var otherApplication =
            new MongoDBAgentSessionStore(collection, Options().With(o => o.ApplicationId = "other-app"));
        var otherAgent = new MongoDBAgentSessionStore(collection, Options().With(o => o.AgentId = "other-agent"));
        foreach (string id in neighbours)
        {
            await own.CreateAsync(new(id, tenantId: "other"), new TestSession(), agent);
            await own.CreateAsync(new(id, "other-user", "listed"), new TestSession(), agent);
            await otherApplication.CreateAsync(new(id, tenantId: "listed"), new TestSession(), agent);
            await otherAgent.CreateAsync(new(id, tenantId: "listed"), new TestSession(), agent);
            now += TimeSpan.FromSeconds(1);
        }

        var seen = new List<string>();
        string? token = null;
        do
        {
            MongoDBAgentSessionPage page =
                await own.ListAsync(null, "listed", limit: 2, continuationToken: token);
            Assert.True(page.Items.Count <= 2);
            List<string> ids = page.Items.Select(item => item.SessionId).ToList();
            // A page that brings nothing new would make this loop endless.
            Assert.NotEmpty(ids);
            Assert.Empty(ids.Intersect(seen));
            seen.AddRange(ids);
            token = page.ContinuationToken;
        }
        while (token is not null);

        Assert.Equal(["later", "c", "a", "e", "b", "d"], seen);
        Assert.Equal(seen, (await own.ListAsync(null, "listed")).Items.Select(item => item.SessionId));
        Assert.Equal(["later"], (await own.ListAsync(null, "listed", limit: 1)).Items.Select(item => item.SessionId));
        // A neighbour that differs only in the user lists exactly its own.
        Assert.Equal(
            Enumerable.Reverse(neighbours),
            (await own.ListAsync("other-user", "listed")).Items.Select(item => item.SessionId));
    }

    private static readonly TimeSpan Retention = TimeSpan.FromDays(1);

    // The same session ids as the tests' own, for other tenants and for other users of the same tenant.
    private static async Task SeedOtherSessionsAsync(IMongoCollection<BsonDocument> collection)
    {
        var agent = new FakeSessionAgent();
        var store = new MongoDBAgentSessionStore(collection, Options());
        foreach ((string? user, string tenant) in new[]
                 { (null, "t1"), (null, "t2"), (null, "t3"), (null, "t4"), ("u1", "own"), ("u2", "own") })
        {
            for (int i = 0; i < 30; i++)
            {
                await store.CreateAsync(new($"s{i}", user, tenant), new TestSession(), agent);
            }
        }
    }

    private static MongoDBAgentSessionStoreOptions Options(TimeSpan? defaultExpiration = null) =>
        new() { ApplicationId = "app", AgentId = "agent", Retention = defaultExpiration };

    private static MongoDBCheckpointStore CreateCheckpointStore(
        IMongoCollection<BsonDocument> collection, string tenant, string workflow) =>
        new(
            collection,
            new MongoDBCheckpointStoreOptions
            {
                TenantId = tenant,
                WorkflowId = workflow,
            });

    private static JsonElement Payload() => JsonSerializer.SerializeToElement("payload");

    private async Task AssertBoundedByIndexAsync(string name, BsonDocument command, string? indexName, int examinedAtMost)
    {
        BsonDocument explainable = MongoDB.Bson.Serialization.BsonSerializer.Deserialize<BsonDocument>(command.ToBson());
        foreach (string field in SessionFields)
        {
            explainable.Remove(field);
        }

        BsonDocument explain = await _db.Database.RunCommandAsync<BsonDocument>(
            new BsonDocument { { "explain", explainable }, { "verbosity", "executionStats" } });
        BsonDocument stats = explain["executionStats"].AsBsonDocument;
        var stages = new List<string>();
        var indexes = new List<string>();
        Collect(explain["queryPlanner"]["winningPlan"], stages, indexes);
        string plan = $"{name}: stages [{string.Join(", ", stages)}], indexes [{string.Join(", ", indexes)}], " +
            $"keysExamined {stats.GetValue("totalKeysExamined", -1)}, docsExamined {stats["totalDocsExamined"]}";
        Assert.False(stages.Contains("COLLSCAN"), plan);
        Assert.True(indexes.Count > 0 && stages.Contains("IXSCAN"), plan);
        if (indexName is not null)
        {
            Assert.Contains(indexName, indexes);
        }

        Assert.False(stages.Contains("SORT"), plan);
        Assert.True(stats["totalDocsExamined"].ToInt64() <= examinedAtMost, plan);
    }

    private static void Collect(BsonValue value, List<string> stages, List<string> indexes)
    {
        switch (value)
        {
            case BsonDocument document:
                foreach (BsonElement element in document)
                {
                    if (element is { Name: "stage", Value.IsString: true })
                    {
                        stages.Add(element.Value.AsString);
                    }
                    else if (element is { Name: "indexName", Value.IsString: true })
                    {
                        indexes.Add(element.Value.AsString);
                    }

                    Collect(element.Value, stages, indexes);
                }

                break;
            case BsonArray array:
                foreach (BsonValue item in array)
                {
                    Collect(item, stages, indexes);
                }

                break;
        }
    }
}
