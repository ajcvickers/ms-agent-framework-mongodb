using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// A History message is stored as one document, which MongoDB limits to 16 MiB (R-049): the limit is checked on the
/// document as it will be inserted, before any server call, and an oversized message raises a
/// <see cref="MongoDBPersistenceException"/> that leaves nothing behind.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryDocumentSizeTests : HistoryRealServerTestBase
{
    private const int Limit = 16 * 1024 * 1024;

    // Both session IDs have the same length, so the two sessions' message envelopes have the same size.
    private const string ProbeSession = "probe";
    private const string LimitSession = "limit";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADocumentOfExactly16MiBIsStoredAndOneByteMoreIsRejected(bool retention)
    {
        await PrepareAsync();
        MongoDBChatHistoryProviderOptions Sized(string session) =>
            Options() with { Retention = retention ? TimeSpan.FromDays(1) : null };

        // The size of a small message's document as the server stores it. Every message here has an ID of the same
        // length, so only the text's length differs between documents.
        var small = new ChatMessage(ChatRole.User, "a") { MessageId = "size-001" };
        await using (MongoDBChatHistoryProvider probe = CreateProvider(options: Sized(ProbeSession)))
        {
            await probe.SaveMessagesAsync(new(ProbeSession), [small]);
        }

        long smallSize = await StoredSizeAsync(ProbeSession, "size-001");
        int atLimitText = checked(1 + (int)(Limit - smallSize));
        var atLimit = new ChatMessage(ChatRole.User, new string('a', atLimitText)) { MessageId = "size-002" };

        // The same message takes a few bytes less as JSON text than as a document, so a slightly longer one still fits
        // as text (R-052). A string is its UTF-8 bytes, a length and a terminating zero byte.
        BsonValue smallPayload = JsonPayload.FromUtf8Json(LosslessMessageFixtures.ExpectedBytes(small)).Stored;
        int savedAsText = Assert.IsType<BsonDocument>(smallPayload).ToBson().Length - (4 + JsonLength(small) + 1);
        Assert.InRange(savedAsText, 1, 100);
        int longestText = atLimitText + savedAsText;
        var fitsAsText = new ChatMessage(ChatRole.User, new string('a', longestText)) { MessageId = "size-004" };

        var injector = FaultInjector.Over(Collection);
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection, Sized(LimitSession));
        var overLimit = new ChatMessage(ChatRole.User, new string('a', longestText + 1)) { MessageId = "size-003" };

        MongoDBPersistenceException rejected = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(new(LimitSession), [overLimit]));

        // Rejected by the check before the transaction (exact to the byte), not by the driver's backstop, and the
        // message names the exact size and the limit, never the content.
        Assert.Empty(injector.Calls);
        Assert.Null(rejected.InnerException);
        Assert.Contains((Limit + 1).ToString("N0", CultureInfo.InvariantCulture), rejected.Message, StringComparison.Ordinal);
        Assert.Contains(Limit.ToString("N0", CultureInfo.InvariantCulture), rejected.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("aaaa", rejected.Message, StringComparison.Ordinal);
        Assert.Empty(await SessionDocumentsAsync(LimitSession));   // no message and no sequence counter

        await provider.SaveMessagesAsync(new(LimitSession), [atLimit]);

        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"], injector.Calls);
        Assert.Equal(Limit, await StoredSizeAsync(LimitSession, "size-002"));
        BsonDocument stored = Assert.Single(
            await SessionDocumentsAsync(LimitSession), document => document["_kind"] == "message");
        Assert.Equal(1L, stored["sequence"].AsInt64);   // the rejected save moved no counter
        Assert.Equal(retention, stored.Contains("expires_at"));
        Assert.Equal("object", await StoredFormAsync("size-002"));

        await provider.SaveMessagesAsync(new(LimitSession), [fitsAsText]);

        Assert.Equal(Limit, await StoredSizeAsync(LimitSession, "size-004"));
        Assert.Equal("string", await StoredFormAsync("size-004"));
        await provider.SaveMessagesAsync(new(LimitSession), [atLimit, fitsAsText]);   // a retry converges in both forms
        Assert.Equal(2, (await SessionDocumentsAsync(LimitSession)).Count(document => document["_kind"] == "message"));
    }

    [Fact]
    public async Task AMessageWhoseJsonIsOverTheLimitOnlyForItsEscapesIsStored()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        // 1.5M emoji: 6 MB of UTF-8, which is what a document holds, but 18 MB of JSON, which escapes each one to 12 bytes.
        string text = new StringBuilder().Insert(0, "\U0001F600", 1_500_000).ToString();
        var message = new ChatMessage(ChatRole.User, text) { MessageId = "emoji" };
        Assert.True(JsonLength(message) > Limit);

        await provider.SaveMessagesAsync(new("session"), [message]);

        Assert.True(text == Assert.Single(await provider.GetMessagesAsync(new("session"))).Text);
    }

    [Fact]
    public async Task AMessageIsMeasuredInBytesNotCharacters()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        // 4.5M emoji: 9M UTF-16 characters and 18 MB of UTF-8.
        string text = new StringBuilder().Insert(0, "\U0001F600", 4_500_000).ToString();
        var message = new ChatMessage(ChatRole.User, text) { MessageId = "emoji" };
        Assert.True(text.Length < Limit);
        int utf8Length = Encoding.UTF8.GetByteCount(text);

        MongoDBPersistenceException rejected = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(new("session"), [message]));

        // Rejected by the check before the transaction, which measured the text's UTF-8 bytes.
        Assert.Null(rejected.InnerException);
        Match reported = Regex.Match(rejected.Message, "would be a ([0-9,]+)-byte document");
        Assert.True(reported.Success, rejected.Message);
        long size = long.Parse(reported.Groups[1].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture);
        Assert.InRange(size, utf8Length, utf8Length + 1024);
        Assert.DoesNotContain("\U0001F600", rejected.Message, StringComparison.Ordinal);
        Assert.Empty(await AllDocumentsAsync());
    }

    // A batch whose reserved position was taken is built again under a new lineage, and must be fitted again too (R-052).
    [Fact]
    public async Task AMessageThatFitsOnlyAsTextIsStillStoredAsTextAfterItsPositionWasTaken()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection).OnCall("InsertManyAsync", 1, async args =>
        {
            BsonDocument taken = args.OfType<IEnumerable<BsonDocument>>().First().First().DeepClone().AsBsonDocument;
            taken["message"] = new BsonDocument("role", "assistant");
            await Collection.InsertOneAsync(taken);
        });
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);
        // About 4 MB of JSON and over 16 MiB as a BSON array.
        var message = new ChatMessage(ChatRole.User, "numbers")
        {
            AdditionalProperties = new() { ["v"] = JsonSerializer.SerializeToElement(Enumerable.Repeat(1, 2_000_000).ToArray()) },
        };

        await provider.SaveMessagesAsync(new("session"), [message]);

        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal([BsonType.Document, BsonType.String], stored.Select(document => document["message"].BsonType));
    }

    [Fact]
    public async Task AnOversizedBatchIsRejectedWithoutAnyServerCall()
    {
        await PrepareAsync();
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        var injector = FaultInjector.Over(RecordingCollection(recording));
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);
        ChatMessage[] batch =
        [
            new(ChatRole.User, "small") { MessageId = "small" },
            new(ChatRole.User, new string('a', Limit)) { MessageId = "huge" },
        ];

        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.SaveMessagesAsync(new("session"), batch));

        // No pre-check read, no session or transaction, no counter, no insert.
        Assert.Empty(injector.Calls);
        Assert.Empty(recorder.Commands);
        Assert.Empty(await AllDocumentsAsync());
    }

    [Fact]
    public async Task ARejectedBatchLeavesNoPendingBatchAndTheNextSaveStartsAtSequenceOne()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new SizeTestSession();

        // No message ID: the attempt reserves a position in the session state before the size check rejects it.
        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.InvokedAsync(Invoked(session, new string('a', Limit)), default).AsTask());

        // A size failure is not retryable: neither an in-flight nor a failed attempt is left for the batch, but the
        // reservation is burned (the cursor moved past the rejected batch's one message).
        System.Text.Json.JsonElement state = session.StateBag.Serialize().GetProperty(provider.StateKeys.Single());
        Assert.Empty(state.GetProperty("batches").EnumerateObject());
        Assert.Equal(1, state.GetProperty("next").GetInt64());
        string lineage = state.GetProperty("lineage").GetString()!;
        Assert.Empty(await AllDocumentsAsync());

        await provider.InvokedAsync(Invoked(session, "next"), default);

        BsonDocument stored = Assert.Single(await MessageDocumentsAsync());
        Assert.Equal(1L, stored["sequence"].AsInt64);
        Assert.Equal(MongoDBChatHistoryProvider.PositionMessageId(lineage, 1), stored["stable_message_id"].AsString);
        Assert.Equal(["next"], (await provider.GetMessagesAsync(new("session"))).Select(m => m.Text));
        Assert.Empty(session.StateBag.Serialize().GetProperty(provider.StateKeys.Single()).GetProperty("batches")
            .EnumerateObject());
    }

    [Fact]
    public async Task ADocumentTheDriverRejectsAsOversizedIsMappedAfterTheTransactionAborts()
    {
        await PrepareAsync();
        // The hook alters the call's argument (allowed by the FaultInjector rule in AGENTS.md) to simulate a size
        // measurement slip, which the exact pre-check can't be made to produce: the document grows past the limit after
        // the check, just before the driver serializes the insert, and the real driver then rejects it with a
        // FormatException inside the transaction. Nothing fakes a success.
        var injector = FaultInjector.Over(Collection).OnCall(
            "InsertManyAsync",
            1,
            args =>
            {
                args.OfType<IEnumerable<BsonDocument>>().First().First()["padding"] =
                    new BsonBinaryData(new byte[Limit], BsonBinarySubType.Binary);
                return Task.CompletedTask;
            });
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        MongoDBPersistenceException rejected = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "small") { MessageId = "slip" }]));

        Assert.IsType<FormatException>(rejected.InnerException);
        Assert.Contains(Limit.ToString("N0", CultureInfo.InvariantCulture), rejected.Message, StringComparison.Ordinal);
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"], injector.Calls);
        Assert.Empty(await AllDocumentsAsync());   // the aborted transaction took the counter with it
    }

    [Fact]
    public async Task AnotherFormatExceptionAtTheInsertIsNotReportedAsOversized()
    {
        await PrepareAsync();
        var failure = new FormatException("injected: not a size failure");
        var injector = FaultInjector.Over(Collection).FailBefore("InsertManyAsync", 1, failure);
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        FormatException thrown = await Assert.ThrowsAsync<FormatException>(
            () => provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "small") { MessageId = "other" }]));

        Assert.Same(failure, thrown);
        Assert.Empty(await AllDocumentsAsync());
    }

    private static int JsonLength(ChatMessage message) =>
        JsonSerializer.SerializeToUtf8Bytes(message, AgentAbstractionsJsonUtilities.DefaultOptions).Length;

    private async Task<long> StoredSizeAsync(string session, string messageId) =>
        (await Collection.Aggregate()
            .Match(
                Builders<BsonDocument>.Filter.Eq("_kind", "message") &
                Builders<BsonDocument>.Filter.Eq("session_id", session) &
                Builders<BsonDocument>.Filter.Eq("message_id", messageId))
            .Project(new BsonDocument { { "_id", 0 }, { "size", new BsonDocument("$bsonSize", "$$ROOT") } })
            .SingleAsync())["size"].ToInt64();

    private async Task<string> StoredFormAsync(string messageId) =>
        (await Collection.Aggregate()
            .Match(
                Builders<BsonDocument>.Filter.Eq("_kind", "message") &
                Builders<BsonDocument>.Filter.Eq("message_id", messageId) &
                Builders<BsonDocument>.Filter.Eq("session_id", LimitSession))
            .Project(new BsonDocument { { "_id", 0 }, { "form", new BsonDocument("$type", "$message") } })
            .SingleAsync())["form"].AsString;

    private async Task<List<BsonDocument>> SessionDocumentsAsync(string session) =>
        await Collection.Find(Builders<BsonDocument>.Filter.Eq("session_id", session))
            .Project(Builders<BsonDocument>.Projection.Exclude("message"))
            .ToListAsync();

    private static ChatHistoryProvider.InvokedContext Invoked(AgentSession session, string text) =>
        new(new SizeTestAgent(), session, [new ChatMessage(ChatRole.User, text)], []);

    private sealed class SizeTestSession : AgentSession
    {
        public SizeTestSession() => this.SetMongoDBIdentity(new("session"));
    }

    // Only carried by the InvokedContext; History never calls the agent.
    private sealed class SizeTestAgent : AIAgent
    {
        protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
            AgentSession session, JsonSerializerOptions? jsonSerializerOptions, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
            JsonElement serializedSession, JsonSerializerOptions? jsonSerializerOptions, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages, AgentSession? session, AgentRunOptions? options,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
            IEnumerable<ChatMessage> messages, AgentSession? session, AgentRunOptions? options,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
