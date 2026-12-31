using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Persistence;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// The ordinary indexes of the Memory collection: without them every list and clear reads all users' memories, and
/// <see cref="MongoDBMemoryProviderOptions.Retention"/> writes an expiry that nothing acts on.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
[FreshDatabase("Its tests create, replace and list indexes.")]
public sealed class MongoDBMemoryRegularIndexTests : MemoryRealServerTestBase
{
    private const string ScopeIndex = "memory_scope";
    private const string TtlIndex = "memory_expiration_ttl";

    private static readonly string[] SessionFields = ["lsid", "txnNumber", "$db", "$clusterTime", "readConcern",
        "writeConcern", "$readPreference", "maxTimeMS"];

    [Fact]
    public async Task EnsureAndValidateIndexesRoundTripSucceeds()
    {
        MongoDBMemoryProvider provider = CreateProvider();

        await provider.EnsureIndexesAsync();
        await provider.EnsureIndexesAsync();
        await provider.ValidateIndexesAsync();

        List<BsonDocument> indexes = await (await Collection.Indexes.ListAsync()).ToListAsync();
        Assert.Equal(
            ["_id_", TtlIndex, ScopeIndex],
            indexes.Select(index => index["name"].AsString).Order(StringComparer.Ordinal));
        Assert.Equal(
            new BsonDocument { { "application_id", 1 }, { "user_id", 1 }, { "_id", 1 } },
            indexes.Single(index => index["name"] == ScopeIndex)["key"]);
        BsonDocument ttl = indexes.Single(index => index["name"] == TtlIndex);
        Assert.Equal(new BsonDocument("expires_at", 1), ttl["key"]);
        Assert.Equal(0, ttl["expireAfterSeconds"].ToInt32());
    }

    [Fact]
    public async Task ValidateIndexesSaysWhichCallToMakeWhenAnIndexIsMissing()
    {
        MongoDBMemoryProvider provider = CreateProvider();

        MongoDBIndexMissingException exception =
            await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => provider.ValidateIndexesAsync());

        Assert.Contains(ScopeIndex, exception.Message, StringComparison.Ordinal);
        Assert.Contains("EnsureIndexesAsync", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateIndexesRejectsAnIndexThatWouldNotDoItsJob()
    {
        MongoDBMemoryProvider provider = CreateProvider();
        await provider.EnsureIndexesAsync();
        IndexKeysDefinition<BsonDocument> scopeKeys =
            Builders<BsonDocument>.IndexKeys.Ascending("application_id").Ascending("user_id").Ascending("_id");
        IndexKeysDefinition<BsonDocument> ttlKeys = Builders<BsonDocument>.IndexKeys.Ascending("expires_at");
        var dates = new BsonDocument("expires_at", new BsonDocument("$type", "date"));

        await RejectsAsync("sparse", scopeKeys, new() { Name = ScopeIndex, Sparse = true });
        await RejectsAsync("unique", scopeKeys, new() { Name = ScopeIndex, Unique = true });
        await RejectsAsync(
            "keys",
            Builders<BsonDocument>.IndexKeys.Ascending("user_id").Ascending("application_id").Ascending("_id"),
            new() { Name = ScopeIndex });
        // The legacy shell creates keys as doubles: the same index.
        await AcceptsAsync(
            new BsonDocument { { "application_id", 1.0 }, { "user_id", 1.0 }, { "_id", 1.0 } }, new() { Name = ScopeIndex });
        await AcceptsAsync(scopeKeys, new() { Name = ScopeIndex });
        await RejectsAsync(
            "expireAfterSeconds", ttlKeys, new() { Name = TtlIndex, ExpireAfter = TimeSpan.FromHours(1), PartialFilterExpression = dates });
        await RejectsAsync("expireAfterSeconds", ttlKeys, new() { Name = TtlIndex, PartialFilterExpression = dates });
        // A narrower filter leaves documents that never expire.
        await RejectsAsync("partialFilterExpression", ttlKeys, new()
        {
            Name = TtlIndex,
            ExpireAfter = TimeSpan.Zero,
            PartialFilterExpression = new BsonDocument("role", "user"),
        });

        async Task RejectsAsync(
            string difference, IndexKeysDefinition<BsonDocument> keys, CreateIndexOptions<BsonDocument> options)
        {
            await Db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(keys, options));
            MongoDBIndexMismatchException exception =
                await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => provider.ValidateIndexesAsync());
            Assert.Contains($"'{options.Name}'", exception.Message, StringComparison.Ordinal);
            Assert.EndsWith($": {difference}.", exception.Message, StringComparison.Ordinal);
        }

        async Task AcceptsAsync(IndexKeysDefinition<BsonDocument> keys, CreateIndexOptions<BsonDocument> options)
        {
            await Db.ReplaceIndexAsync(CollectionName, new CreateIndexModel<BsonDocument>(keys, options));
            await provider.ValidateIndexesAsync();
        }
    }

    [Fact]
    public async Task ExpiredMemoriesAreDeletedAndTheOthersStay()
    {
        var scope = new MongoDBMemoryScope { ApplicationId = "app", UserId = "u" };
        await StoreAsync("short", TimeSpan.FromMilliseconds(1));
        await StoreAsync("long", TimeSpan.FromDays(1));
        await StoreAsync("permanent", retention: null);
        FilterDefinition<BsonDocument> expired = Builders<BsonDocument>.Filter.Eq("content", "short");
        // Counted before the TTL index exists, so from here on only that index can have removed it.
        Assert.Equal(1, await Collection.CountDocumentsAsync(expired));

        // Not from the provider that set a retention: an application that stops setting one still wants old memories gone.
        await CreateProvider().EnsureIndexesAsync();
        await FastTtlMonitor.WaitUntilDeletedAsync(Db.Client, Collection, expired);

        Assert.Equal(
            ["long", "permanent"],
            (await AllDocumentsAsync()).Select(document => document["content"].AsString).Order(StringComparer.Ordinal));

        async Task StoreAsync(string text, TimeSpan? retention) =>
            await CreateProvider(options: new() { ApplicationId = "app", Retention = retention })
                .StoreAsync([new ChatMessage(ChatRole.User, text)], scope);
    }

    [Fact]
    public async Task ListAndClearReadOnlyTheUsersOwnMemories()
    {
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient client = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        MongoDBMemoryProvider provider = CreateProvider(
            client.GetDatabase(Db.Name).GetCollection<BsonDocument>(CollectionName));
        await provider.EnsureIndexesAsync();
        const int own = 4;
        foreach (string user in new[] { "a", "b", "c", "d" })
        {
            await provider.StoreAsync(
                Enumerable.Range(0, own).Select(i => new ChatMessage(ChatRole.User, $"m{i}") { MessageId = $"m{i}" }),
                new MongoDBMemoryScope { ApplicationId = "app", UserId = user, SessionId = "s" });
        }

        var scope = new MongoDBMemoryScope { ApplicationId = "app", UserId = "b" };
        recorder.Clear();
        Assert.Equal(own, (await provider.ListAsync(scope)).Items.Count);
        await AssertExaminesAtMostAsync(own, "find");
        recorder.Clear();
        // Explained afterwards, against a user whose memories are still there.
        Assert.Equal(own, await provider.ClearAsync(scope.WithSession("s")));
        await provider.StoreAsync(
            Enumerable.Range(0, own).Select(i => new ChatMessage(ChatRole.User, $"m{i}") { MessageId = $"m{i}" }),
            scope.WithSession("s"));
        await AssertExaminesAtMostAsync(own, "delete");
        recorder.Clear();
        Assert.Equal(own, await provider.ClearAsync(scope));
        await provider.StoreAsync(
            Enumerable.Range(0, own).Select(i => new ChatMessage(ChatRole.User, $"m{i}") { MessageId = $"m{i}" }),
            scope.WithSession("s"));
        await AssertExaminesAtMostAsync(own, "delete");

        async Task AssertExaminesAtMostAsync(int limit, string name)
        {
            BsonDocument command = BsonSerializer.Deserialize<BsonDocument>(
                recorder.Documents.Single(document => document.Contains(name)).ToBson());
            foreach (string field in SessionFields)
            {
                command.Remove(field);
            }

            BsonDocument explain = await Db.Database.RunCommandAsync<BsonDocument>(
                new BsonDocument { { "explain", command }, { "verbosity", "executionStats" } });
            BsonDocument stats = explain["executionStats"].AsBsonDocument;
            Assert.InRange(stats["totalDocsExamined"].ToInt64(), 1, limit);
            Assert.InRange(stats["totalKeysExamined"].ToInt64(), 1, limit + 1);
        }
    }
}
