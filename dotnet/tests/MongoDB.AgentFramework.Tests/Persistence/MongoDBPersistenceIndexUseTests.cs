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
        MongoDBAgentSessionStore own = CreateSessionStore(collection, "own");
        await own.EnsureIndexesAsync();
        await SeedOtherSessionsAsync(collection);
        var agent = new FakeSessionAgent();
        for (int i = 0; i < OwnSessions; i++)
        {
            await own.CreateAsync($"s{i}", new TestSession(), agent);
        }

        // The second page reads limit + 1 documents at most, but only the sessions after the token exist in scope, so its
        // bound is the number remaining after the token (OwnSessions - (OwnSessions - 2)), a function of the seed.
        const int SecondPageSessions = 2;

        recorder.Clear();
        MongoDBAgentSessionPage first = await own.ListAsync(OwnSessions - 2);
        BsonDocument firstFind = recorder.Documents.Single(d => d.Contains("find"));
        recorder.Clear();
        MongoDBAgentSessionPage second = await own.ListAsync(OwnSessions - 2, first.ContinuationToken);
        BsonDocument secondFind = recorder.Documents.Single(d => d.Contains("find"));
        Assert.Equal(OwnSessions - 2, first.Items.Count);
        Assert.Equal(SecondPageSessions, second.Items.Count);

        foreach ((string name, BsonDocument command, int examinedAtMost) in new[]
                 { ("first page", firstFind, OwnSessions - 1), ("second page", secondFind, SecondPageSessions) })
        {
            await AssertBoundedByIndexAsync(name, command, "session_scope_lookup", examinedAtMost);
        }
    }

    [Fact]
    public async Task OtherSessionQueriesUseAnIndex()
    {
        var recorder = new CommandRecorder { DatabaseName = _db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        IMongoCollection<BsonDocument> collection =
            recording.GetDatabase(_db.Name).GetCollection<BsonDocument>(SessionsCollection);
        MongoDBAgentSessionStore own = CreateSessionStore(collection, "own", DefaultExpiration);
        await own.EnsureIndexesAsync();
        await SeedOtherSessionsAsync(collection);
        var agent = new FakeSessionAgent();
        await own.CreateAsync("target", new TestSession(), agent);

        var operations = new (string Name, Func<Task> Run)[]
        {
            ("get", () => own.GetAsync("target", agent)),
            ("set (upsert)", () => own.SetAsync("target", new TestSession(), agent)),
            ("set (compare and swap)", () => own.SetAsync("target", new TestSession(), agent, expectedVersion: "2")),
            ("delete", () => own.DeleteAsync("target")),
            ("create after delete", () => own.CreateAsync("target", new TestSession(), agent)),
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
                    await other.SaveCheckpointAsync(session, $"c{i}", Payload());
                }
            }
        }

        // Another session of the same scope, so session_id has to bound the scan too.
        for (int i = 0; i < 20; i++)
        {
            await own.SaveCheckpointAsync("neighbour", $"c{i}", Payload());
        }

        for (int i = 0; i < OwnCheckpoints; i++)
        {
            await own.SaveCheckpointAsync("target", $"c{i}", Payload());
        }

        var operations = new (string Name, Func<Task> Run, string? Index, int ExaminedAtMost)[]
        {
            ("latest", () => own.GetLatestCheckpointAsync("target"), "checkpoint_sequence_lookup", 1),
            ("list", () => own.ListCheckpointsAsync("target", OwnCheckpoints), "checkpoint_sequence_lookup", OwnCheckpoints),
            ("retrieve index", () => own.RetrieveIndexAsync("target").AsTask(), "checkpoint_sequence_lookup", OwnCheckpoints),
            ("load", () => own.LoadCheckpointAsync("target", "c1"), null, 1),
            ("delete", () => own.DeleteCheckpointAsync("target", "c1"), null, 1),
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

    // ListAsync's results do not depend on the index: the same sessions, order, pages and isolation as a plain scan.
    [Fact]
    public async Task SessionListKeepsOrderPagingIsolationAndExpiry()
    {
        IMongoCollection<BsonDocument> collection = _db.Collection(SessionsCollection);
        MongoDBAgentSessionStore own = CreateSessionStore(collection, "listed");
        await own.EnsureIndexesAsync();
        var agent = new FakeSessionAgent();
        foreach (string id in new[] { "d", "b", "e", "a", "c" })
        {
            await own.CreateAsync(id, new TestSession(), agent);
        }

        await own.CreateAsync("expired", new TestSession(), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(-1));
        await own.CreateAsync("later", new TestSession(), agent, expiresAt: DateTimeOffset.UtcNow.AddHours(1));
        // The same session IDs in every neighbouring scope: another tenant, application, agent and user (the listed
        // store has no user).
        foreach (MongoDBAgentSessionStoreOptions neighbour in new[]
                 {
                     Options("listed") with { TenantId = "other" },
                     Options("listed") with { ApplicationId = "other-app" },
                     Options("listed") with { AgentId = "other-agent" },
                     Options("listed") with { UserId = "other-user" },
                 })
        {
            var other = new MongoDBAgentSessionStore(collection, neighbour);
            foreach (string id in new[] { "a", "b", "c", "d", "e", "f", "z" })
            {
                await other.CreateAsync(id, new TestSession(), agent);
            }
        }

        var seen = new List<string>();
        string? token = null;
        do
        {
            MongoDBAgentSessionPage page = await own.ListAsync(2, token);
            Assert.True(page.Items.Count <= 2);
            seen.AddRange(page.Items.Select(item => item.SessionId));
            token = page.ContinuationToken;
        }
        while (token is not null);

        Assert.Equal(["a", "b", "c", "d", "e", "later"], seen);
        Assert.Equal(["a", "b", "c", "d", "e", "later"], (await own.ListAsync(10)).Items.Select(item => item.SessionId));
        Assert.Equal(["a"], (await own.ListAsync(1)).Items.Select(item => item.SessionId));
        // A neighbour that differs only in the user lists exactly its own.
        var otherUser = new MongoDBAgentSessionStore(collection, Options("listed") with { UserId = "other-user" });
        Assert.Equal(
            ["a", "b", "c", "d", "e", "f", "z"], (await otherUser.ListAsync(10)).Items.Select(item => item.SessionId));
        Assert.DoesNotContain((await own.ListAsync(10)).Items, item => item.SessionId is "f" or "z");
    }

    private static readonly TimeSpan DefaultExpiration = TimeSpan.FromDays(1);

    private async Task SeedOtherSessionsAsync(IMongoCollection<BsonDocument> collection)
    {
        var agent = new FakeSessionAgent();
        foreach (string tenant in new[] { "t1", "t2", "t3", "t4" })
        {
            MongoDBAgentSessionStore other = CreateSessionStore(collection, tenant);
            for (int i = 0; i < 30; i++)
            {
                await other.CreateAsync($"s{i}", new TestSession(), agent);
            }
        }

        // The same tenant, another user (and no user): the dimensions below the discriminator also bound the scan.
        foreach (MongoDBAgentSessionStoreOptions options in new[]
                 { Options("own") with { UserId = "u1" }, Options("own") with { UserId = "u2" } })
        {
            var other = new MongoDBAgentSessionStore(collection, options);
            for (int i = 0; i < 30; i++)
            {
                await other.CreateAsync($"s{i}", new TestSession(), agent);
            }
        }
    }

    private static MongoDBAgentSessionStoreOptions Options(string tenant, TimeSpan? defaultExpiration = null) =>
        new() { TenantId = tenant, ApplicationId = "app", AgentId = "agent", DefaultExpiration = defaultExpiration };

    private static MongoDBAgentSessionStore CreateSessionStore(
        IMongoCollection<BsonDocument> collection, string tenant, TimeSpan? defaultExpiration = null) =>
        new(collection, Options(tenant, defaultExpiration));

    private static MongoDBCheckpointStore CreateCheckpointStore(
        IMongoCollection<BsonDocument> collection, string tenant, string workflow) =>
        new(
            collection,
            new MongoDBCheckpointStoreOptions
            {
                TenantId = tenant,
                WorkflowId = workflow,
                ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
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
