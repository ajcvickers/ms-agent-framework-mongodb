using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Persistence;
using MongoDB.Bson;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.StoredFormat;

/// <summary>
/// What History, the Session store and the Checkpoint store write is what <c>Fixtures/stored</c> holds, and what it holds
/// can be read and continued. See <see cref="StoredFixture"/>; Memory is in <see cref="StoredMemoryFormatTests"/>.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
public sealed class StoredFormatTests : IAsyncLifetime
{
    private const string CollectionName = "records";

    private static readonly MongoDBSessionIdentity Identity = new("session", tenantId: "tenant", userId: "user");

    private RealDatabase _db = null!;

    public async ValueTask InitializeAsync() => _db = await RealDatabase.ForSharedTestAsync(GetType(), CollectionName);

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    public async Task HistoryWritesTheStoredFormat()
    {
        MongoDBChatHistoryProvider provider = History();

        await provider.SaveMessagesAsync(Identity, [Call(), Answer()]);

        List<BsonDocument> stored = await _db.DocumentsAsync(CollectionName);
        Assert.Equal(3, stored.Count);
        BsonDocument withoutId = stored.Single(static d => d["_kind"] == "message" && d["message_id"].IsBsonNull);
        string stableId = withoutId["stable_message_id"].AsString;
        Assert.Matches("^~id:[0-9a-f]{32}$", stableId);
        Assert.Equal(
            StoredId.Create("message", withoutId["scope_discriminator"].AsString, "session", stableId),
            withoutId["_id"].AsString);
        StoredFixture.AssertStoredAs(
            "history-message", stored.Single(static d => d["_kind"] == "message" && d["message_id"] == "call-1"),
            "created_at", "expires_at");
        StoredFixture.AssertStoredAs(
            "history-message-without-id", withoutId, "_id", "stable_message_id", "created_at", "expires_at");
        StoredFixture.AssertStoredAs("history-counter", stored.Single(static d => d["_kind"] == "sequence"), "expires_at");
    }

    [Fact]
    public async Task HistoryContinuesAStoredSession()
    {
        await InsertAsync("history-message", "history-message-without-id", "history-counter");
        MongoDBChatHistoryProvider provider = History();

        IReadOnlyList<ChatMessage> messages = await provider.GetMessagesAsync(Identity);

        Assert.Equal(["call-1", null], messages.Select(static message => message.MessageId));
        FunctionCallContent call = Assert.IsType<FunctionCallContent>(Assert.Single(messages[0].Contents));
        Assert.Equal(
            """{"count":2,"cents":5000000000,"weight":1.50}""", JsonSerializer.Serialize(call.Arguments));
        Assert.Equal("Two are on their way.", messages[1].Text);

        await provider.SaveMessagesAsync(Identity, [Call(), new(ChatRole.User, "Thanks")]);

        Assert.Equal(4, (await _db.DocumentsAsync(CollectionName)).Count);
        BsonDocument added = (await _db.DocumentsAsync(CollectionName))
            .Single(static d => d["_kind"] == "message" && d["role"] == "user");
        Assert.Equal(3L, added["sequence"].AsInt64);
    }

    [Fact]
    [FreshDatabase("GridFS creates its collections.")]
    public async Task HistoryWritesTheStoredFormatOfAMessageWithAnAttachedFile()
    {
        MongoDBChatHistoryProvider provider = History(new MongoDBGridFSAttachments(_db.Database));

        await provider.SaveMessagesAsync(Identity, [Upload()]);

        List<BsonDocument> documents = await _db.DocumentsAsync(CollectionName);
        BsonDocument stored = documents.Single(static d => d["_kind"] == "message");
        BsonDocument file = stored["attachments"].AsBsonArray.Single().AsBsonDocument;
        BsonDocument named = documents.Single(static d => d["_kind"] == "attachment_prefix");
        // Deleting unreferenced files finds them by the collection's part of the key.
        Assert.Matches("^[0-9a-f]{32}$", named["prefix"].AsString);
        Assert.Matches($"^{named["prefix"].AsString}/[0-9a-f]{{32}}$", file["key"].AsString);
        StoredFixture.AssertStoredAs("history-attachment-prefix", named, "prefix");
        file["key"] = AttachedKey;
        StoredFixture.AssertStoredAs("history-message-with-attachment", stored, "created_at", "expires_at");
    }

    [Fact]
    [FreshDatabase("GridFS creates its collections.")]
    public async Task HistoryReadsAStoredMessageWithAnAttachedFile()
    {
        var files = new MongoDBGridFSAttachments(_db.Database);
        await files.SaveAsync(AttachedKey, new byte[] { 1, 2, 3 }, "image/png");
        await InsertAsync("history-message-with-attachment");

        ChatMessage message = Assert.Single(await History(files).GetMessagesAsync(Identity));

        DataContent photo = Assert.IsType<DataContent>(Assert.Single(message.Contents));
        Assert.Equal([1, 2, 3], photo.Data.ToArray());
        Assert.Equal("wheel.png", photo.Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSessionStoreWritesTheStoredFormat(bool set)
    {
        MongoDBAgentSessionStore store = Sessions();

        await (set
            ? store.SetAsync(Identity, Session(), new FakeSessionAgent())
            : store.CreateAsync(Identity, Session(), new FakeSessionAgent()));

        StoredFixture.AssertStoredAs(
            "session", Assert.Single(await _db.DocumentsAsync(CollectionName)),
            "save_id", "created_at", "updated_at", "expires_at");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [FreshDatabase("GridFS creates its collections.")]
    public async Task TheSessionStoreWritesTheStoredFormatOfASessionWithAFile(bool set)
    {
        MongoDBAgentSessionStore store = Sessions(new MongoDBGridFSAttachments(_db.Database));

        await (set
            ? store.SetAsync(Identity, SessionWithFile(), new FakeSessionAgent())
            : store.CreateAsync(Identity, SessionWithFile(), new FakeSessionAgent()));

        List<BsonDocument> documents = await _db.DocumentsAsync(CollectionName);
        BsonDocument named = documents.Single(static d => d["_id"] == "session-attachment-prefix");
        BsonDocument stored = documents.Single(static d => d["_id"] != "session-attachment-prefix");
        BsonDocument file = stored["attachments"].AsBsonArray.Single().AsBsonDocument;
        Assert.Matches($"^{named["prefix"].AsString}/[0-9a-f]{{32}}$", file["key"].AsString);
        file["key"] = AttachedKey;
        StoredFixture.AssertStoredAs("session-attachment-prefix", named, "prefix");
        StoredFixture.AssertStoredAs(
            "session-with-attachment", stored, "save_id", "created_at", "updated_at", "expires_at");
    }

    [Fact]
    [FreshDatabase("GridFS creates its collections.")]
    public async Task TheSessionStoreContinuesAStoredSessionWithAFile()
    {
        var files = new MongoDBGridFSAttachments(_db.Database);
        await files.SaveAsync(AttachedKey, new byte[] { 1, 2, 3 }, "image/png");
        await InsertAsync("session-with-attachment");
        MongoDBAgentSessionStore store = Sessions(files);

        MongoDBAgentSessionRecord record = (await store.GetAsync(Identity, new FakeSessionAgent()))!;

        Assert.Equal("data:image/png;base64,AQID", record.Session.StateBag.GetValue<string>("photo"));
        // The same content is recognized by its hash, and the other version by its number.
        Assert.Equal(record.Version, (await store.CreateAsync(
            Identity, SessionWithFile(), new FakeSessionAgent(), expiresAt: record.ExpiresAt)).Version);
        await store.SetAsync(Identity, record.Session, new FakeSessionAgent(), expectedVersion: record.Version);
        Assert.Equal(
            2L, (await _db.DocumentsAsync(CollectionName)).Single(static d => d.Contains("version"))["version"].AsInt64);
    }

    [Fact]
    public async Task TheSessionStoreContinuesAStoredSession()
    {
        await InsertAsync("session");
        MongoDBAgentSessionStore store = Sessions();

        MongoDBAgentSessionRecord? record = await store.GetAsync(Identity, new FakeSessionAgent());

        Assert.NotNull(record);
        Assert.StartsWith("1.", record!.Version, StringComparison.Ordinal);
        Assert.Equal(new Cart("lamp", 2, 1.50m), record.Session.StateBag.GetValue<Cart>("cart"));

        await store.SetAsync(Identity, record.Session, new FakeSessionAgent(), expectedVersion: record.Version);

        Assert.Equal(2L, Assert.Single(await _db.DocumentsAsync(CollectionName))["version"].AsInt64);
    }

    [Fact]
    public async Task TheCheckpointStoreWritesTheStoredFormat()
    {
        await Checkpoints().CreateCheckpointAsync("session", CheckpointPayload());

        List<BsonDocument> stored = await _db.DocumentsAsync(CollectionName);
        Assert.Equal(2, stored.Count);
        StoredFixture.AssertStoredAs(
            "checkpoint", stored.Single(static d => d["_kind"] == "checkpoint"),
            "_id", "checkpoint_id", "created_at", "expires_at");
        StoredFixture.AssertStoredAs("checkpoint-counter", stored.Single(static d => d["_kind"] != "checkpoint"));
    }

    [Fact]
    public async Task TheCheckpointStoreContinuesAStoredSession()
    {
        await InsertAsync("checkpoint", "checkpoint-counter");
        MongoDBCheckpointStore store = Checkpoints();

        var first = new CheckpointInfo("session", "checkpoint-1");
        JsonElement loaded = await store.RetrieveCheckpointAsync("session", first);

        Assert.Equal(CheckpointPayload().GetRawText(), loaded.GetRawText());

        CheckpointInfo next = await store.CreateCheckpointAsync("session", CheckpointPayload(), first);

        Assert.Equal([first, next], await store.RetrieveIndexAsync("session"));
        Assert.Equal(3, (await _db.DocumentsAsync(CollectionName)).Count);
    }

    [Fact]
    [FreshDatabase("GridFS creates its collections.")]
    public async Task TheCheckpointStoreWritesTheStoredFormatOfACheckpointWithAFile()
    {
        await Checkpoints(new MongoDBGridFSAttachments(_db.Database)).CreateCheckpointAsync("session", PayloadWithFile());

        List<BsonDocument> documents = await _db.DocumentsAsync(CollectionName);
        BsonDocument named = documents.Single(static d => d["_kind"] == "attachment_prefix");
        BsonDocument stored = documents.Single(static d => d["_kind"] == "checkpoint");
        BsonDocument file = stored["attachments"].AsBsonArray.Single().AsBsonDocument;
        Assert.Matches($"^{named["prefix"].AsString}/[0-9a-f]{{32}}$", file["key"].AsString);
        file["key"] = AttachedKey;
        StoredFixture.AssertStoredAs("checkpoint-attachment-prefix", named, "prefix");
        StoredFixture.AssertStoredAs(
            "checkpoint-with-attachment", stored, "_id", "checkpoint_id", "created_at", "expires_at");
    }

    [Fact]
    [FreshDatabase("GridFS creates its collections.")]
    public async Task TheCheckpointStoreReadsAStoredCheckpointWithAFile()
    {
        var files = new MongoDBGridFSAttachments(_db.Database);
        await files.SaveAsync(AttachedKey, new byte[] { 1, 2, 3 }, "image/png");
        await InsertAsync("checkpoint-with-attachment");

        JsonElement loaded = await Checkpoints(files).RetrieveCheckpointAsync(
            "session", new CheckpointInfo("session", "checkpoint-1"));

        Assert.Equal(PayloadWithFile().GetRawText(), loaded.GetRawText());
    }

    private static TestSession SessionWithFile()
    {
        var session = new TestSession();
        session.StateBag.SetValue("photo", "data:image/png;base64,AQID");
        return session;
    }

    private static JsonElement PayloadWithFile()
    {
        using JsonDocument payload = JsonDocument.Parse("""{"step":3,"pending":[{"photo":"data:image/png;base64,AQID"}]}""");
        return payload.RootElement.Clone();
    }

    private static ChatMessage Call() =>
        new(
            ChatRole.Assistant,
            [
                new FunctionCallContent(
                    "tool-1",
                    "order",
                    new Dictionary<string, object?> { ["count"] = 2, ["cents"] = 5_000_000_000L, ["weight"] = 1.50m }),
            ])
        {
            MessageId = "call-1",
            AuthorName = "Ada",
            CreatedAt = new DateTimeOffset(2026, 12, 25, 9, 30, 0, TimeSpan.Zero),
        };

    private static ChatMessage Answer() => new(ChatRole.Assistant, "Two are on their way.");

    private const string AttachedKey = "collection/file";

    private static ChatMessage Upload() =>
        new(ChatRole.User, [new DataContent(new byte[] { 1, 2, 3 }, "image/png") { Name = "wheel.png" }])
        {
            MessageId = "photo-1",
        };

    private static TestSession Session()
    {
        var session = new TestSession();
        session.StateBag.SetValue("cart", new Cart("lamp", 2, 1.50m));
        return session;
    }

    private static JsonElement CheckpointPayload()
    {
        using JsonDocument payload = JsonDocument.Parse(
            """{"step":3,"big":9007199254740993,"ratio":1.50,"pending":[{"id":"r1","done":false}],"none":null}""");
        return payload.RootElement.Clone();
    }

    private MongoDBChatHistoryProvider History(MongoDBAttachmentStore? attachments = null) =>
        new(
            _db.Collection(CollectionName),
            new MongoDBChatHistoryProviderOptions
            {
                ApplicationId = "app",
                AgentId = "agent",
                Retention = TimeSpan.FromDays(1),
                Attachments = attachments,
                MaxInlineAttachmentBytes = 0,
            });

    private MongoDBAgentSessionStore Sessions(MongoDBAttachmentStore? attachments = null) =>
        new(
            _db.Collection(CollectionName),
            new MongoDBAgentSessionStoreOptions
            {
                Attachments = attachments,
                MaxInlineAttachmentBytes = 0,
                ApplicationId = "app",
                AgentId = "agent",
                Retention = TimeSpan.FromDays(1),
            });

    private MongoDBCheckpointStore Checkpoints(MongoDBAttachmentStore? attachments = null) =>
        new(
            _db.Collection(CollectionName),
            new MongoDBCheckpointStoreOptions
            {
                Attachments = attachments,
                MaxInlineAttachmentBytes = 0,
                TenantId = "tenant",
                WorkflowId = "workflow",
                Retention = TimeSpan.FromDays(1),
            });

    private Task InsertAsync(params string[] names) =>
        _db.Collection(CollectionName).InsertManyAsync(names.Select(StoredFixture.Read));

    private sealed record Cart(string Item, int Count, decimal Price);
}
