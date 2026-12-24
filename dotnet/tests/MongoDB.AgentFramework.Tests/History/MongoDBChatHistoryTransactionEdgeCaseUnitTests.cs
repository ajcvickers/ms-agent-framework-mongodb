using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>Edge cases of the transactional History save path.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryTransactionEdgeCaseUnitTests : HistoryRealServerTestBase
{
    // a duplicate-key error from the counter findAndModify must not enter message convergence: it is an
    // ordinary retryable persistence failure (the failed attempt keeps its reserved position), per the spec's "distinguish by the failing operation".
    [Fact]
    public async Task DuplicateKeyFromTheCounterIsARetryableFailureNotConvergence()
    {
        await PrepareAsync();
        // Just before the first counter upsert, another writer stores a document under the counter's _id that the
        // upsert's scoped filter does not match, so the upsert's insert is a real duplicate key on _id.
        var injector = FaultInjector.Over(Collection).OnCall("FindOneAndUpdateAsync", 1, args =>
            Collection.InsertOneAsync(new BsonDocument { { "_id", CounterIdOf(args) }, { "_kind", "blocker" } }));
        await using var provider = new MongoDBChatHistoryProvider(injector.Collection, Options());
        var session = new MongoDBChatHistoryTransactionEdgeCaseTests.EdgeCaseSession("session");

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.InvokedAsync(Invoked(session), default).AsTask());

        Assert.Equal("MongoDB History persistence failed.", exception.Message);
        MongoCommandException duplicate = Assert.IsType<MongoCommandException>(exception.InnerException);
        Assert.Equal(11000, duplicate.Code);
        // Retryable: the failed attempt stays pending with its reserved position (base 0) for the retry.
        System.Text.Json.JsonElement failedState =
            session.StateBag.Serialize().GetProperty(provider.StateKeys.Single());
        string lineage = failedState.GetProperty("lineage").GetString()!;
        Assert.Equal(1L, failedState.GetProperty("next").GetInt64());
        System.Text.Json.JsonElement failedAttempts = Assert.Single(
            failedState.GetProperty("batches").EnumerateObject()).Value.GetProperty("failed");
        Assert.Equal(0L, Assert.Single(failedAttempts.EnumerateArray()).GetProperty("base").GetInt64());
        // The insert was never reached, and no convergence read followed the failure.
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync"], injector.Calls);
        Assert.Empty(await MessageDocumentsAsync());

        await Collection.DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("_kind", "blocker"));
        await provider.InvokedAsync(Invoked(session), default);
        Assert.Equal(2, session.StateBag.Count);
        Assert.Empty(session.StateBag.Serialize().GetProperty(provider.StateKeys.Single()).GetProperty("batches")
            .EnumerateObject());
        Assert.Equal(
            MongoDBChatHistoryProvider.PositionMessageId(lineage, 0),
            Assert.Single(await MessageDocumentsAsync())["stable_message_id"].AsString);
    }

    // in a fully stored multi-message batch, an incompatible message that is not the first is still rejected.
    [Fact]
    public async Task IncompatibleLaterMessageInAFullyStoredBatchIsRejected()
    {
        await PrepareAsync();
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        await using var provider = new MongoDBChatHistoryProvider(
            recording.GetDatabase(Db.Name).GetCollection<BsonDocument>(CollectionName),
            Options());
        ChatMessage[] batch =
        [
            new(ChatRole.User, "a") { MessageId = "a" },
            new(ChatRole.Assistant, "b") { MessageId = "b" },
        ];
        await provider.SaveMessagesAsync(new("session"), batch);
        await Collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_kind", "message") & Builders<BsonDocument>.Filter.Eq("message_id", "b"),
            Builders<BsonDocument>.Update.Set(
                "message",
                new BsonBinaryData(
                    System.Text.Encoding.UTF8.GetBytes("""{"role":"assistant","contents":[]}"""),
                    BsonBinarySubType.Binary)));
        recorder.Clear();

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(new("session"), batch));

        Assert.Contains("incompatible stored data", exception.Message, StringComparison.Ordinal);
        // Rejected by the pre-check's read: no transaction was started.
        Assert.Equal(["find"], recorder.Commands);
        Assert.Equal(2, (await MessageDocumentsAsync()).Count);
    }

    // The counter's _id from the filter of the counter upsert that is about to be sent.
    private static BsonValue CounterIdOf(object?[] args) =>
        args.OfType<FilterDefinition<BsonDocument>>().Single()
            .Render(new RenderArgs<BsonDocument>(BsonDocumentSerializer.Instance, BsonSerializer.SerializerRegistry))["_id"];

    private static ChatHistoryProvider.InvokedContext Invoked(AgentSession session) =>
        new(new MongoDBChatHistoryTransactionEdgeCaseTests.EdgeCaseAgent(), session, [new ChatMessage(ChatRole.User, "no id")], []);
}
