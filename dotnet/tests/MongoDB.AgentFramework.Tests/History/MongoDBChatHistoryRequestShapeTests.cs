using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// The exact requests the History provider's load and its save pre-check send. The provider sits on a real collection
/// with no server behind it (<see cref="LazyCollection"/>); a <see cref="FaultInjector"/> hook captures the arguments of
/// the first <c>FindAsync</c> and fails it with <see cref="CapturedCall"/>, so nothing goes on the wire and these run in
/// the fast loop without Docker, including on <c>net472</c>, where the scope discriminator and the message identities
/// come from the polyfilled <c>SHA256.HashData</c> and <c>Convert.ToHexString</c>.
/// </summary>
public sealed class MongoDBChatHistoryRequestShapeTests
{
    private static readonly RenderArgs<BsonDocument> Args =
        new(BsonDocumentSerializer.Instance, BsonSerializer.SerializerRegistry);

    private readonly FaultInjector _injector = FaultInjector.Over(LazyCollection.Create());
    private readonly List<object?[]> _captured = [];

    [Fact]
    public async Task LoadAsksTheServerForTheLatestMessagesOfTheAuthorizedScope()
    {
        CaptureFind(1);
        await using MongoDBChatHistoryProvider provider = CreateProvider(Options() with { MaxMessages = 7 });

        await Assert.ThrowsAsync<CapturedCall>(() => provider.GetMessagesAsync(new("session")));

        (BsonDocument filter, FindOptions<BsonDocument, BsonDocument> options) = Find(0);
        Assert.Equal(
            new BsonDocument
            {
                {
                    "scope_discriminator",
                    new BsonDocument { { "$eq", Discriminator(tenantId: null, "app", "agent") }, { "$type", "string" } }
                },
                { "tenant_id", BsonNull.Value },
                { "application_id", "app" },
                { "agent_id", "agent" },
                { "user_id", BsonNull.Value },
                { "session_id", "session" },
                { "_kind", "message" },
            },
            filter);
        // The latest N, newest first (the provider reverses them), and the whole document: no projection.
        Assert.Equal(new BsonDocument("sequence", -1), options.Sort.Render(Args));
        Assert.Equal(7, options.Limit);
        Assert.Null(options.Projection);
        Assert.Null(options.Skip);
        Assert.Equal(["FindAsync"], _injector.Calls);
    }

    [Fact]
    public async Task LoadWithAMaxAgeOnlyAsksForMessagesCreatedWithinIt()
    {
        CaptureFind(1);
        TimeSpan maxAge = TimeSpan.FromHours(2);
        await using MongoDBChatHistoryProvider provider = CreateProvider(Options() with { MaxAge = maxAge });

        DateTime before = DateTime.UtcNow;
        await Assert.ThrowsAsync<CapturedCall>(() => provider.GetMessagesAsync(new("session")));
        DateTime after = DateTime.UtcNow;

        (BsonDocument filter, FindOptions<BsonDocument, BsonDocument> options) = Find(0);
        BsonDocument createdAt = filter["created_at"].AsBsonDocument;
        Assert.Equal(["$gte"], createdAt.Names);
        // BSON dates hold milliseconds, so allow the truncation below the lower bound.
        DateTime bound = createdAt["$gte"].ToUniversalTime();
        Assert.InRange(bound, before - maxAge - TimeSpan.FromMilliseconds(1), after - maxAge);
        Assert.Equal("message", filter["_kind"]);
        Assert.Equal("session", filter["session_id"]);
        Assert.Equal(100, options.Limit);
    }

    // The identity trims the tenant: " t " and "t" are one scope, so they ask for the same documents.
    [Fact]
    public async Task ATenantWithSurroundingWhitespaceLoadsTheSameScopeAsTheTrimmedTenant()
    {
        CaptureFind(1);
        CaptureFind(2);
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        await Assert.ThrowsAsync<CapturedCall>(() => provider.GetMessagesAsync(new("session", tenantId: " t ")));
        await Assert.ThrowsAsync<CapturedCall>(() => provider.GetMessagesAsync(new("session", tenantId: "t")));

        BsonDocument paddedFilter = Find(0).Filter;
        Assert.Equal(Find(1).Filter, paddedFilter);
        Assert.Equal("t", paddedFilter["tenant_id"]);
        Assert.Equal(Discriminator("t", "app", "agent"), paddedFilter["scope_discriminator"]["$eq"]);
    }

    // A session id is opaque, so whitespace around it makes another session (as in the session store).
    [Fact]
    public async Task ASessionIdIsSentAsGiven()
    {
        CaptureFind(1);
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        await Assert.ThrowsAsync<CapturedCall>(() => provider.GetMessagesAsync(new(" session ")));

        Assert.Equal(" session ", Find(0).Filter["session_id"]);
    }

    // The user is stored and matched like the tenant. The discriminator is a literal, so the scope of stored documents
    // cannot change unnoticed.
    [Fact]
    public async Task TheUserIsPartOfTheScope()
    {
        CaptureFind(1);
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        await Assert.ThrowsAsync<CapturedCall>(() => provider.GetMessagesAsync(new("session", " alice ", "tenant")));

        BsonDocument filter = Find(0).Filter;
        Assert.Equal("alice", filter["user_id"]);
        Assert.Equal("tenant", filter["tenant_id"]);
        Assert.Equal(Discriminator("tenant", "app", "agent", "alice"), filter["scope_discriminator"]["$eq"]);
    }

    // The framework hook reads the identity from the session it is given, not from the provider.
    [Fact]
    public async Task TheFrameworkHookLoadsTheHistoryOfTheSessionsIdentity()
    {
        CaptureFind(1);
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new TestSession();
        session.SetMongoDBIdentity(new("other", "alice", "tenant"));

        await Assert.ThrowsAsync<CapturedCall>(async () => await provider.InvokingAsync(
            new ChatHistoryProvider.InvokingContext(new StubAgent(), session, [new ChatMessage(ChatRole.User, "q")]),
            default));

        BsonDocument filter = Find(0).Filter;
        Assert.Equal("other", filter["session_id"]);
        Assert.Equal("alice", filter["user_id"]);
        Assert.Equal("tenant", filter["tenant_id"]);
    }

    [Fact]
    public async Task TheSavePreCheckReadsTheBatchsScopedIdsOnly()
    {
        CaptureFind(1);
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        var first = new ChatMessage(ChatRole.User, "a") { MessageId = "m-1" };
        var second = new ChatMessage(ChatRole.Assistant, "b") { MessageId = "m-2" };
        await Assert.ThrowsAsync<CapturedCall>(() => provider.SaveMessagesAsync(
            new("session", tenantId: "tenant"),
            [first, second]));

        (BsonDocument filter, FindOptions<BsonDocument, BsonDocument> options) = Find(0);
        BsonDocument scope = Scope("tenant", "app", "agent", "session");
        Assert.Equal(
            new BsonDocument
            {
                { "_id", new BsonDocument("$in", new BsonArray { ScopedId(scope, first), ScopedId(scope, second) }) },
                { "_kind", "message" },
                {
                    "scope_discriminator",
                    new BsonDocument { { "$eq", scope["scope_discriminator"] }, { "$type", "string" } }
                },
                { "tenant_id", "tenant" },
                { "application_id", "app" },
                { "agent_id", "agent" },
                { "user_id", BsonNull.Value },
                { "session_id", "session" },
            },
            filter);
        Assert.Null(options.Limit);
        Assert.Null(options.Projection);
        // The pre-check failed, so no transaction started and nothing was written.
        Assert.Equal(["FindAsync"], _injector.Calls);
    }

    // The fixture is shared with Python (python/tests/contracts/fixtures/history_contract.json). Its scope
    // discriminator is the cross-language value; the stable ids below are .NET-only literals, not part of the cross-language contract (Python's schema differs),
    // computed by a Python program and pinned so a net472 polyfill can't change the identity of every stored
    // message. The Integration MongoDBChatHistoryContractTests checks the rest of the fixture on a real server.
    [Fact]
    public async Task TheContractFixturesScopeDiscriminatorIsWhatTheProviderSendsAndItsMessageIdsArePinned()
    {
        using JsonDocument fixture = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "history_contract.json")));
        JsonElement root = fixture.RootElement;
        JsonElement scope = root.GetProperty("scope");
        string sessionId = scope.GetProperty("session_id").GetString()!;
        var identity = new MongoDBSessionIdentity(
            sessionId,
            scope.GetProperty("user_id").GetString(),
            scope.GetProperty("tenant_id").GetString());
        string expectedDiscriminator = root.GetProperty("expected_scope_discriminator").GetString()!;
        CaptureFind(1);
        CaptureFind(2);
        await using MongoDBChatHistoryProvider provider = CreateProvider(
            new MongoDBChatHistoryProviderOptions
            {
                ApplicationId = scope.GetProperty("application_id").GetString()!,
                AgentId = scope.GetProperty("agent_id").GetString()!,
                MaxMessages = root.GetProperty("max_messages").GetInt32(),
            });
        ChatMessage[] messages = root.GetProperty("messages").EnumerateArray().Select(item =>
            new ChatMessage(new ChatRole(item.GetProperty("role").GetString()!), item.GetProperty("text").GetString())
            {
                MessageId = item.GetProperty("message_id").GetString(),
            }).ToArray();

        await Assert.ThrowsAsync<CapturedCall>(() => provider.GetMessagesAsync(identity));
        await Assert.ThrowsAsync<CapturedCall>(() => provider.SaveMessagesAsync(identity, messages));

        (BsonDocument load, FindOptions<BsonDocument, BsonDocument> loadOptions) = Find(0);
        Assert.Equal(expectedDiscriminator, load["scope_discriminator"]["$eq"]);
        Assert.Equal(scope.GetProperty("tenant_id").GetString(), load["tenant_id"]);
        Assert.Equal(scope.GetProperty("application_id").GetString(), load["application_id"]);
        Assert.Equal(scope.GetProperty("agent_id").GetString(), load["agent_id"]);
        Assert.Equal(BsonNull.Value, load["user_id"]);
        Assert.Equal(root.GetProperty("max_messages").GetInt32(), loadOptions.Limit);
        // The test's own SHA-256 of the canonical scope JSON agrees with the fixture.
        Assert.Equal(
            expectedDiscriminator,
            Discriminator(
                scope.GetProperty("tenant_id").GetString(),
                scope.GetProperty("application_id").GetString()!,
                scope.GetProperty("agent_id").GetString()!));

        BsonDocument save = Find(1).Filter;
        Assert.Equal(expectedDiscriminator, save["scope_discriminator"]["$eq"]);
        string[] stableIds =
        [
            "4a62ee5449333380dc398e4758f1950a250b5f795f8efaf4c0844a7f6222af9c",
            "ef62c23a1d1efd6cd39579858d78f055c7b87db27a81f9a1be3eb4240ba14359",
            "aee75495141b07ee1899c9e3392f7d5a8d5a09dce1318f8beb15232448d4ab35",
        ];
        Assert.Equal(new BsonArray(stableIds), save["_id"]["$in"]);
        // And computed here without the library.
        BsonDocument scopeDocument = Scope(
            scope.GetProperty("tenant_id").GetString(),
            scope.GetProperty("application_id").GetString()!,
            scope.GetProperty("agent_id").GetString()!,
            sessionId);
        Assert.Equal(stableIds, messages.Select(message => ScopedId(scopeDocument, message)));
    }

    // A framework run stores the request and the response messages, under the session's identity. Pinned at the
    // pre-check, which lists every candidate message.
    [Fact]
    public async Task AFrameworkRunSavesTheRequestAndResponseMessages()
    {
        CaptureFind(1);
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var question = new ChatMessage(ChatRole.User, "question") { MessageId = "q" };
        var answer = new ChatMessage(ChatRole.Assistant, "answer") { MessageId = "a" };

        await Assert.ThrowsAsync<CapturedCall>(async () => await provider.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                new StubAgent(),
                new TestSession(),
                [question],
                [answer]),
            default));

        BsonDocument scope = Scope(tenantId: null, "app", "agent", "session");
        Assert.Equal(new BsonArray { ScopedId(scope, question), ScopedId(scope, answer) }, Find(0).Filter["_id"]["$in"]);
    }

    // The framework's default InvokedCoreAsync never hands StoreChatHistoryAsync a failed run's context (which has no
    // response messages), but the provider is sealed, so only the framework's base InvokedCoreAsync could pass null
    // ResponseMessages; the provider then stores the request messages alone. Called through reflection because the
    // method is protected on a sealed type.
    [Fact]
    public async Task StoringAContextWithoutResponseMessagesSavesTheRequestMessagesOnly()
    {
        CaptureFind(1);
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var question = new ChatMessage(ChatRole.User, "question") { MessageId = "q" };
        var context = new ChatHistoryProvider.InvokedContext(
            new StubAgent(),
            new TestSession(),
            [question],
            new InvalidOperationException("the agent run failed"));
        Assert.Null(context.ResponseMessages);
        MethodInfo? store = typeof(MongoDBChatHistoryProvider).GetMethod(
            "StoreChatHistoryAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(
            store is not null,
            "StoreChatHistoryAsync was renamed or removed: the provider is sealed and the framework's base class is its only caller, so update this reflection lookup.");

        await Assert.ThrowsAsync<CapturedCall>(
            () => ((ValueTask)store!.Invoke(provider, [context, CancellationToken.None])!).AsTask());

        BsonDocument scope = Scope(tenantId: null, "app", "agent", "session");
        Assert.Equal(new BsonArray { ScopedId(scope, question) }, Find(0).Filter["_id"]["$in"]);
    }

    private void CaptureFind(int nth) =>
        _injector.OnCall("FindAsync", nth, args =>
        {
            lock (_captured)
            {
                _captured.Add(args);
            }

            return Task.FromException(new CapturedCall());
        });

    private (BsonDocument Filter, FindOptions<BsonDocument, BsonDocument> Options) Find(int index)
    {
        object?[] args = _captured[index];
        return (((FilterDefinition<BsonDocument>)args[0]!).Render(Args), (FindOptions<BsonDocument, BsonDocument>)args[1]!);
    }

    private MongoDBChatHistoryProvider CreateProvider(MongoDBChatHistoryProviderOptions? options = null) =>
        new(_injector.Collection, options ?? Options());

    private static MongoDBChatHistoryProviderOptions Options() =>
        new() { ApplicationId = "app", AgentId = "agent" };

    // The scope fields, in the order the provider stores them.
    private static BsonDocument Scope(string? tenantId, string applicationId, string agentId, string sessionId) =>
        new()
        {
            { "scope_discriminator", Discriminator(tenantId, applicationId, agentId) },
            { "tenant_id", tenantId is null ? BsonNull.Value : tenantId },
            { "application_id", applicationId },
            { "agent_id", agentId },
            { "user_id", BsonNull.Value },
            { "session_id", sessionId },
        };

    // The cross-language canonical scope: sorted keys, no whitespace, version 1, SHA-256 as lowercase hex. Computed
    // here with the plain BCL (no polyfill), so on net472 it checks the library's polyfilled hashing.
    private static string Discriminator(
        string? tenantId, string applicationId, string agentId, string? userId = null) =>
        Sha256Hex(
            "{\"dimensions\":{\"agent_id\":" + JsonSerializer.Serialize(agentId) +
            ",\"application_id\":" + JsonSerializer.Serialize(applicationId) +
            ",\"tenant_id\":" + (tenantId is null ? "null" : JsonSerializer.Serialize(tenantId)) +
            ",\"user_id\":" + (userId is null ? "null" : JsonSerializer.Serialize(userId)) +
            "},\"version\":1}");

    // The _id hashes "message", the discriminator, the session id and the message's identity, each after its UTF-8 length
    // (four bytes, big-endian). The identity is "<message id>#<SHA-256 of its payload bytes>" (R-054). Computed here
    // without the library's helpers.
    private static string ScopedId(BsonDocument scope, ChatMessage message)
    {
        string identity = $"{message.MessageId}#{Sha256Hex(LosslessMessageFixtures.ExpectedBytes(message))}";
        string[] values = ["message", scope["scope_discriminator"].AsString, scope["session_id"].AsString, identity];
        return Sha256Hex([.. values.SelectMany(static value =>
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            return new[] { (byte)(bytes.Length >> 24), (byte)(bytes.Length >> 16), (byte)(bytes.Length >> 8), (byte)bytes.Length }.Concat(bytes);
        })]);
    }

    private static string Sha256Hex(string value) => Sha256Hex(Encoding.UTF8.GetBytes(value));

    private static string Sha256Hex(byte[] value)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(value))
            .Replace("-", string.Empty)
            .ToLowerInvariant();
    }

    /// <summary>Stands in for the server's reply: the hook throws it instead of forwarding the call.</summary>
    private sealed class CapturedCall : Exception
    {
        public CapturedCall()
            : base("The find was captured and not sent.")
        {
        }
    }

    private sealed class TestSession : AgentSession
    {
        public TestSession() => this.SetMongoDBIdentity(new("session"));
    }

    private sealed class StubAgent : AIAgent
    {
        protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
            AgentSession session,
            JsonSerializerOptions? jsonSerializerOptions,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
            JsonElement serializedSession,
            JsonSerializerOptions? jsonSerializerOptions,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session,
            AgentRunOptions? options,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session,
            AgentRunOptions? options,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
