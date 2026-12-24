using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryIntegrationTests : IAsyncLifetime
{
    private const string CollectionName = "chat_history";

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
    public async Task ExactReloadRetryIsolationAndAuthorizedCleanup()
    {
        IMongoCollection<MongoDB.Bson.BsonDocument> collection = _db.Collection(CollectionName);

        static MongoDBChatHistoryProviderOptions Options() =>
            new()
            {
                ApplicationId = "integration-history",
                AgentId = "history-agent",
                MaxMessages = 3,
                Retention = TimeSpan.FromDays(1),
            };

        var provider = new MongoDBChatHistoryProvider(collection, Options());
        var reloaded = new MongoDBChatHistoryProvider(collection, Options());
        var otherTenant = new MongoDBChatHistoryProvider(collection, Options());
        var tenantA = new MongoDBSessionIdentity("session-a", tenantId: "tenant-a");
        var tenantB = new MongoDBSessionIdentity("session-a", tenantId: "tenant-b");
        try
        {
            await provider.EnsureIndexesAsync();
            await provider.ValidateIndexesAsync();
            ChatMessage[] firstBatch =
            [
                new(
                    ChatRole.User,
                    [
                        new TextContent("weather"),
                        new UriContent("https://example.invalid/radar.png", "image/png"),
                    ])
                {
                    MessageId = "input-1",
                    AdditionalProperties = new AdditionalPropertiesDictionary
                    {
                        ["fixture"] = new Dictionary<string, object?> { ["lossless"] = true },
                    },
                },
                new(
                    ChatRole.Assistant,
                    [new FunctionCallContent(
                        "weather-1",
                        "weather",
                        new Dictionary<string, object?> { ["city"] = "London" })])
                {
                    MessageId = "call-1",
                },
                new(
                    ChatRole.Tool,
                    [new FunctionResultContent(
                        "weather-1",
                        new Dictionary<string, object?> { ["temperature"] = 19 })])
                {
                    MessageId = "result-1",
                },
            ];
            await provider.SaveMessagesAsync(tenantA, firstBatch);
            await provider.SaveMessagesAsync(tenantA, firstBatch);
            await otherTenant.SaveMessagesAsync(
                tenantB,
                [new ChatMessage(ChatRole.User, "isolated") { MessageId = "other-1" }]);
            await reloaded.SaveMessagesAsync(
                tenantA,
                [new ChatMessage(ChatRole.Assistant, "It is 19 C.") { MessageId = "answer-1" }]);

            IReadOnlyList<ChatMessage> restored = await reloaded.GetMessagesAsync(tenantA);

            Assert.Equal(["call-1", "result-1", "answer-1"], restored.Select(m => m.MessageId));
            Assert.IsType<FunctionCallContent>(restored[0].Contents.Single());
            Assert.IsType<FunctionResultContent>(restored[1].Contents.Single());
            Assert.Equal(4, await reloaded.ClearMessagesAsync(tenantA));
            Assert.Equal(
                ["other-1"],
                (await otherTenant.GetMessagesAsync(tenantB)).Select(m => m.MessageId));
            Assert.Equal(1, await otherTenant.ClearMessagesAsync(tenantB));
        }
        finally
        {
            await provider.DisposeAsync();
            await reloaded.DisposeAsync();
            await otherTenant.DisposeAsync();
        }
    }

    [Fact]
    public async Task NumbersAndTextReadBackExactlyFromARealServer()
    {
        IMongoCollection<MongoDB.Bson.BsonDocument> collection = _db.Collection(CollectionName);
        var options = new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "integration-history",
            AgentId = "history-agent",
            MaxMessages = 50,
            Retention = TimeSpan.FromDays(1),
        };
        var writer = new MongoDBChatHistoryProvider(collection, options);
        var reader = new MongoDBChatHistoryProvider(collection, options);
        try
        {
            await writer.EnsureIndexesAsync();
            ChatMessage[] messages = LosslessMessageFixtures.Create();
            await writer.SaveMessagesAsync(new("session-exact"), messages);
            await writer.SaveMessagesAsync(new("session-exact"), LosslessMessageFixtures.Create());

            IReadOnlyList<ChatMessage> restored = await reader.GetMessagesAsync(new("session-exact"));

            LosslessMessageFixtures.AssertExact(messages, restored);
            List<MongoDB.Bson.BsonDocument> stored = await collection
                .Find(MongoDB.Driver.Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("_kind", "message"))
                .ToListAsync();
            Assert.Equal(messages.Length, stored.Count);
            // The bytes survive a real BSON round trip untouched.
            foreach (ChatMessage message in messages)
            {
                MongoDB.Bson.BsonDocument document = stored.Single(d => d["message_id"] == message.MessageId);
                MongoDB.Bson.BsonBinaryData payload = Assert.IsType<MongoDB.Bson.BsonBinaryData>(document["message"]);
                Assert.Equal(MongoDB.Bson.BsonBinarySubType.Binary, payload.SubType);
                Assert.Equal(LosslessMessageFixtures.ExpectedBytes(message), payload.Bytes);
            }

            Assert.Equal([1L, 2, 3, 4, 5], stored.Select(d => d["sequence"].ToInt64()).Order());
            Assert.Equal(0, await collection.CountDocumentsAsync(
                MongoDB.Driver.Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("_kind", "reservation")));
        }
        finally
        {
            await writer.DisposeAsync();
            await reader.DisposeAsync();
        }
    }

    [Fact]
    public async Task LatestWindowOfBinaryPayloadsIsReturnedChronologically()
    {
        IMongoCollection<MongoDB.Bson.BsonDocument> collection = _db.Collection(CollectionName);
        await using var writer = new MongoDBChatHistoryProvider(collection, RealOptions(maxMessages: 50));
        await using var reader = new MongoDBChatHistoryProvider(collection, RealOptions(maxMessages: 2));
        await writer.EnsureIndexesAsync();
        ChatMessage[] messages = LosslessMessageFixtures.Create();
        await writer.SaveMessagesAsync(new("window"), messages);

        IReadOnlyList<ChatMessage> restored = await reader.GetMessagesAsync(new("window"));

        LosslessMessageFixtures.AssertExact(messages.Skip(messages.Length - 2).ToArray(), restored);
    }

    [Fact]
    public async Task VersionTwoDocumentsInARealCollectionAreRejectedAndClearable()
    {
        IMongoCollection<MongoDB.Bson.BsonDocument> collection = _db.Collection(CollectionName);
        await using var provider = new MongoDBChatHistoryProvider(collection, RealOptions(maxMessages: 2));
        await provider.EnsureIndexesAsync();
        var legacy = new ChatMessage(ChatRole.User, "legacy") { MessageId = "legacy" };
        await provider.SaveMessagesAsync(new("legacy"), [legacy]);
        // Rewrite it the way schema version 2 stored it: a BSON document payload.
        await collection.UpdateOneAsync(
            new MongoDB.Bson.BsonDocument("message_id", "legacy"),
            new MongoDB.Bson.BsonDocument("$set", new MongoDB.Bson.BsonDocument
            {
                { "schema_version", 2 },
                { "message", MongoDB.Bson.BsonDocument.Parse("""{"role":"user","contents":[{"$type":"text","text":"legacy"}]}""") },
            }));

        MongoDBMappingException read = await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.GetMessagesAsync(new("legacy")));
        Assert.Contains("migration", read.Message, StringComparison.OrdinalIgnoreCase);
        MongoDBPersistenceException duplicate = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(new("legacy"), [legacy]));
        Assert.Contains("incompatible stored data", duplicate.Message, StringComparison.Ordinal);

        Assert.Equal(1, await provider.ClearMessagesAsync(new("legacy")));
        await provider.SaveMessagesAsync(new("legacy"), [new ChatMessage(ChatRole.User, "fresh") { MessageId = "fresh" }]);

        Assert.Equal(["fresh"], (await provider.GetMessagesAsync(new("legacy"))).Select(m => m.Text));
        MongoDB.Bson.BsonDocument stored = await collection
            .Find(new MongoDB.Bson.BsonDocument("message_id", "fresh")).SingleAsync();
        Assert.Equal(1L, stored["sequence"].ToInt64());
        Assert.IsType<MongoDB.Bson.BsonBinaryData>(stored["message"]);
    }

    [Theory]
    [InlineData("document")]
    [InlineData("truncated-bytes")]
    public async Task CorruptVersionThreePayloadInARealCollectionIsAMappingFailure(string shape)
    {
        IMongoCollection<MongoDB.Bson.BsonDocument> collection = _db.Collection(CollectionName);
        await using var provider = new MongoDBChatHistoryProvider(collection, RealOptions());
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync(new("corrupt"), [new ChatMessage(ChatRole.User, "x") { MessageId = "m" }]);
        MongoDB.Bson.BsonValue payload = shape switch
        {
            "document" => new MongoDB.Bson.BsonDocument("role", "user"),
            "truncated-bytes" => new MongoDB.Bson.BsonBinaryData(
                "{\"role\":"u8.ToArray(),
                MongoDB.Bson.BsonBinarySubType.Binary),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
        };
        await collection.UpdateOneAsync(
            new MongoDB.Bson.BsonDocument("message_id", "m"),
            new MongoDB.Bson.BsonDocument("$set", new MongoDB.Bson.BsonDocument("message", payload)));

        await Assert.ThrowsAsync<MongoDBMappingException>(() => provider.GetMessagesAsync(new("corrupt")));
    }

    [Fact]
    public async Task MessageNearTheDocumentSizeLimitRoundTripsAndResavesIdempotently()
    {
        IMongoCollection<MongoDB.Bson.BsonDocument> collection = _db.Collection(CollectionName);
        await using var provider = new MongoDBChatHistoryProvider(collection, RealOptions());
        await provider.EnsureIndexesAsync();
        var message = new ChatMessage(ChatRole.User, new string('a', 16 * 1024 * 1024 - 4096)) { MessageId = "big" };

        await provider.SaveMessagesAsync(new("big"), [message]);
        await provider.SaveMessagesAsync(new("big"), [message]);

        Assert.Equal(1, await CountAsync(collection, "message"));
        Assert.Equal(message.Text, Assert.Single(await provider.GetMessagesAsync(new("big"))).Text);
    }

    private static MongoDBChatHistoryProviderOptions RealOptions(int maxMessages = 50) =>
        new()
        {
            ApplicationId = "integration-history",
            AgentId = "history-agent",
            MaxMessages = maxMessages,
            Retention = TimeSpan.FromDays(1),
        };

    private static Task<long> CountAsync(IMongoCollection<MongoDB.Bson.BsonDocument> collection, string kind) =>
        collection.CountDocumentsAsync(MongoDB.Driver.Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("_kind", kind));
}
