using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// Retry, duplicate and version-gate behavior that depends on the stored payload being exact bytes (R-029): the
/// duplicate check compares bytes, the batch fingerprint covers them, and documents from older schemas are
/// rejected instead of being read or overwritten.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryRetryAndVersionTests : HistoryRealServerTestBase
{
    [Fact]
    public async Task ExplicitIdBatchRetriedFromANewProviderStoresOnceAfterALaterBatch()
    {
        await PrepareAsync();
        // The insert reaches the server inside the transaction and then fails; the real server aborts the
        // transaction, so nothing is stored.
        var injector = FaultInjector.Over(Collection).FailAfter("InsertManyAsync", 1, Offline());
        await using MongoDBChatHistoryProvider failing = CreateProvider(injector.Collection);
        MongoDBPersistenceException failure = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => failing.SaveMessagesAsync(new("session"), LosslessMessageFixtures.Create()));
        Assert.IsType<MongoConnectionException>(failure.InnerException);
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"], injector.Calls);
        Assert.Empty(await MessageDocumentsAsync());

        // A failed batch is atomic, so nothing was stored; a new instance has no in-memory retry state and the
        // retry is ordered after the later batch (commit order).
        await using MongoDBChatHistoryProvider recreated = CreateProvider();
        await recreated.SaveMessagesAsync(
            new("session"),
            [new ChatMessage(ChatRole.User, "later") { MessageId = "later" }]);
        await recreated.SaveMessagesAsync(new("session"), LosslessMessageFixtures.Create());

        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal(
            ["later", "numbers", "text", "call", "result", "empty"],
            stored.Select(d => d["message_id"].AsString));
        Assert.Equal([1L, 2L, 3L, 4L, 5L, 6L], stored.Select(d => d["sequence"].AsInt64));
        Assert.DoesNotContain(await AllDocumentsAsync(), d => d["_kind"] == "reservation");
    }

    [Theory]
    [InlineData("text")]
    [InlineData("number-spelling")]
    public async Task StoredBytesThatNoLongerMatchTheirIdentityAreRejectedAsIncompatibleStoredData(string variant)
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        ChatMessage first = variant == "text"
            ? new ChatMessage(ChatRole.User, "A") { MessageId = "m" }
            : new ChatMessage(ChatRole.User, "x")
            {
                MessageId = "m",
                AdditionalProperties = new AdditionalPropertiesDictionary { ["n"] = 1.50m },
            };
        ChatMessage second = variant == "text"
            ? new ChatMessage(ChatRole.User, "B") { MessageId = "m" }
            : new ChatMessage(ChatRole.User, "x")
            {
                MessageId = "m",
                AdditionalProperties = new AdditionalPropertiesDictionary { ["n"] = 1.5m },
            };
        await provider.SaveMessagesAsync(new("session"), [first]);
        // R-054: the identity includes the content, so saving different content under the same id appends a new
        // message instead of colliding. What can still collide is a stored row whose bytes no longer match its
        // identity (tampered or damaged); the retry of the original message must be rejected, not accepted.
        await UpdateStoredMessageAsync(Builders<BsonDocument>.Update.Set(
            "message",
            new BsonBinaryData(LosslessMessageFixtures.ExpectedBytes(second), BsonBinarySubType.Binary)));
        byte[] before = (await MessageDocumentsAsync()).Single()["message"].AsBsonBinaryData.Bytes.ToArray();

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(new("session"), [first]));

        Assert.Contains("incompatible stored data", exception.Message, StringComparison.Ordinal);
        Assert.Equal(before, (await MessageDocumentsAsync()).Single()["message"].AsBsonBinaryData.Bytes);
    }

    [Fact]
    public async Task PositionsAreReusedOnlyForTheByteIdenticalBatch()
    {
        await PrepareAsync();
        var failedInsert = new List<BsonDocument>();
        var injector = FaultInjector.Over(Collection)
            .OnCall("InsertManyAsync", 1, args =>
            {
                failedInsert.AddRange(
                    args.OfType<IEnumerable<BsonDocument>>().First().Select(d => d.DeepClone().AsBsonDocument));
                return Task.FromException(Offline());
            });
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);
        static ChatMessage Message(decimal n) => new(ChatRole.User, "same")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["n"] = n },
        };
        MongoDBPersistenceException failure = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(new("session"), [Message(1.50m)]));
        Assert.IsType<MongoConnectionException>(failure.InnerException);
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"], injector.Calls);
        Assert.Empty(await AllDocumentsAsync());
        string failedId = Assert.Single(failedInsert)["stable_message_id"].AsString;

        await provider.SaveMessagesAsync(new("session"), [Message(1.5m)]);
        await provider.SaveMessagesAsync(new("session"), [Message(1.50m)]);

        // Same text, different number spelling: a different batch, so it must not take over the failed batch's reserved position.
        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal(2, stored.Count);
        Assert.NotEqual(failedId, stored[0]["stable_message_id"].AsString);
        Assert.Equal(failedId, stored[1]["stable_message_id"].AsString);
    }

    [Fact]
    public async Task JsonNullPayloadIsAMappingFailure()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "t") { MessageId = "m" }]);
        await SetStoredMessageAsync(new BsonBinaryData("null"u8.ToArray(), BsonBinarySubType.Binary));

        await Assert.ThrowsAsync<MongoDBMappingException>(() => provider.GetMessagesAsync(new("session")));
    }

    [Fact]
    public async Task SavingOverAVersionTwoDocumentWithTheSameIdIsRejected()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var message = new ChatMessage(ChatRole.User, "t") { MessageId = "m" };
        await provider.SaveMessagesAsync(new("session"), [message]);
        await UpdateStoredMessageAsync(Builders<BsonDocument>.Update.Set("schema_version", 2));

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(new("session"), [message]));

        Assert.Contains("incompatible stored data", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("\"text\"")]
    public async Task NonObjectOrTruncatedPayloadIsAMappingFailure(string json)
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "t") { MessageId = "m" }]);
        await SetStoredMessageAsync(new BsonBinaryData(
            System.Text.Encoding.UTF8.GetBytes(json),
            BsonBinarySubType.Binary));

        await Assert.ThrowsAsync<MongoDBMappingException>(() => provider.GetMessagesAsync(new("session")));
    }

    [Fact]
    public async Task InvalidUtf8PayloadIsAMappingFailure()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "t") { MessageId = "m" }]);
        await SetStoredMessageAsync(new BsonBinaryData(
            [.. "{\"role\":\"user\",\"contents\":[{\"$type\":\"text\",\"text\":\""u8, 0xFF, 0xFE, .. "\"}]}"u8],
            BsonBinarySubType.Binary));

        await Assert.ThrowsAsync<MongoDBMappingException>(() => provider.GetMessagesAsync(new("session")));
    }

    [Fact]
    public async Task LoadedMessagesCanBeSavedAgainWithTheSameIdsWithoutConflict()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.SaveMessagesAsync(new("session"), LosslessMessageFixtures.Create());

        IReadOnlyList<ChatMessage> loaded = await provider.GetMessagesAsync(new("session"));
        await provider.SaveMessagesAsync(new("session"), loaded);

        Assert.Equal(loaded.Count, (await MessageDocumentsAsync()).Count);
        LosslessMessageFixtures.AssertExact(loaded, await provider.GetMessagesAsync(new("session")));
    }

    [Fact]
    public async Task ClearRemovesVersionTwoDocumentsAndTheSessionWorksAgain()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "old") { MessageId = "old" }]);
        await UpdateStoredMessageAsync(Builders<BsonDocument>.Update
            .Set("schema_version", 2)
            .Set("message", BsonDocument.Parse("""{"role":"user","contents":[{"$type":"text","text":"old"}]}""")));
        await Assert.ThrowsAsync<MongoDBMappingException>(() => provider.GetMessagesAsync(new("session")));

        await provider.ClearMessagesAsync(new("session"));
        await provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "new") { MessageId = "new" }]);

        Assert.Equal(["new"], (await provider.GetMessagesAsync(new("session"))).Select(m => m.Text));
        BsonDocument stored = (await MessageDocumentsAsync()).Single();
        Assert.Equal(1L, stored["sequence"].AsInt64);
        Assert.IsType<BsonBinaryData>(stored["message"]);
    }

    private Task SetStoredMessageAsync(BsonValue message) =>
        UpdateStoredMessageAsync(Builders<BsonDocument>.Update.Set("message", message));

    private Task UpdateStoredMessageAsync(UpdateDefinition<BsonDocument> update) =>
        Collection.UpdateOneAsync(Builders<BsonDocument>.Filter.Eq("_kind", "message"), update);

    private static MongoConnectionException Offline() =>
        new(
            new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            "offline");
}
