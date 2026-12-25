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
        await using MongoDBChatHistoryProvider provider = History();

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
        StoredFixture.AssertStoredAs("history-counter", stored.Single(static d => d["_kind"] == "sequence"));
    }

    [Fact]
    public async Task HistoryContinuesAStoredSession()
    {
        await InsertAsync("history-message", "history-message-without-id", "history-counter");
        await using MongoDBChatHistoryProvider provider = History();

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

    [Fact]
    public async Task TheSessionStoreContinuesAStoredSession()
    {
        await InsertAsync("session");
        MongoDBAgentSessionStore store = Sessions();

        MongoDBAgentSessionRecord? record = await store.GetAsync(Identity, new FakeSessionAgent());

        Assert.NotNull(record);
        Assert.Equal("1", record!.Version);
        Assert.Equal(new Cart("lamp", 2, 1.50m), record.Session.StateBag.GetValue<Cart>("cart"));

        await store.SetAsync(Identity, record.Session, new FakeSessionAgent(), expectedVersion: record.Version);

        Assert.Equal(2L, Assert.Single(await _db.DocumentsAsync(CollectionName))["version"].AsInt64);
    }

    [Fact]
    public async Task TheCheckpointStoreWritesTheStoredFormat()
    {
        await Checkpoints().SaveCheckpointAsync("session", "checkpoint-1", CheckpointPayload());

        List<BsonDocument> stored = await _db.DocumentsAsync(CollectionName);
        Assert.Equal(2, stored.Count);
        StoredFixture.AssertStoredAs(
            "checkpoint", stored.Single(static d => d["doc_type"] == "checkpoint"), "created_at", "expires_at");
        StoredFixture.AssertStoredAs("checkpoint-counter", stored.Single(static d => d["doc_type"] != "checkpoint"));
    }

    [Fact]
    public async Task TheCheckpointStoreContinuesAStoredSession()
    {
        await InsertAsync("checkpoint", "checkpoint-counter");
        MongoDBCheckpointStore store = Checkpoints();

        MongoDBCheckpointRecord? loaded = await store.LoadCheckpointAsync("session", "checkpoint-1");

        Assert.Equal(CheckpointPayload().GetRawText(), loaded?.Payload.GetRawText());

        MongoDBCheckpointRecord again = await store.SaveCheckpointAsync("session", "checkpoint-1", CheckpointPayload());
        MongoDBCheckpointRecord next = await store.SaveCheckpointAsync(
            "session", "checkpoint-2", CheckpointPayload(), parentCheckpointId: "checkpoint-1");

        Assert.Equal(1L, again.Sequence);
        Assert.Equal(2L, next.Sequence);
        Assert.Equal(3, (await _db.DocumentsAsync(CollectionName)).Count);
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

    private MongoDBChatHistoryProvider History() =>
        new(
            _db.Collection(CollectionName),
            new MongoDBChatHistoryProviderOptions
            {
                ApplicationId = "app",
                AgentId = "agent",
                Retention = TimeSpan.FromDays(1),
            });

    private MongoDBAgentSessionStore Sessions() =>
        new(
            _db.Collection(CollectionName),
            new MongoDBAgentSessionStoreOptions
            {
                ApplicationId = "app",
                AgentId = "agent",
                DefaultExpiration = TimeSpan.FromDays(1),
            });

    private MongoDBCheckpointStore Checkpoints() =>
        new(
            _db.Collection(CollectionName),
            new MongoDBCheckpointStoreOptions
            {
                TenantId = "tenant",
                WorkflowId = "workflow",
                DefaultExpiration = TimeSpan.FromDays(1),
                ContinuationTokenSigningKey = CheckpointStoreTestSigningKey.Bytes,
            });

    private Task InsertAsync(params string[] names) =>
        _db.Collection(CollectionName).InsertManyAsync(names.Select(StoredFixture.Read));

    private sealed record Cart(string Item, int Count, decimal Price);
}
