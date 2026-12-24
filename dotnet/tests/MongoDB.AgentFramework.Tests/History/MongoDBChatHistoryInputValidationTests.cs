using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// Input the History provider rejects before its first server call. The provider sits on a real collection with no
/// server behind it (<see cref="LazyCollection"/>), seen through a <see cref="FaultInjector"/> whose call log proves
/// nothing was sent, so these run in the fast loop without Docker. A regression that reached the server first would
/// fail with a server-selection timeout instead of the expected exception.
/// </summary>
public sealed class MongoDBChatHistoryInputValidationTests
{
    private readonly FaultInjector _injector = FaultInjector.Over(LazyCollection.Create());

    [Theory]
    [InlineData(99, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    public async Task FrameworkRejectsUnsupportedOrMalformedRetryState(
        int version,
        bool malformed)
    {
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new TestSession();
        session.StateBag.SetValue(
            provider.StateKeys.Single(),
            malformed
                ? new { Version = version, Batches = new[] { "invalid" } }
                : (object)new { Version = version, Batches = new { } });
        session = new TestSession(
            AgentSessionStateBag.Deserialize(session.StateBag.Serialize()));

        MongoDBConfigurationException exception =
            await Assert.ThrowsAsync<MongoDBConfigurationException>(
                async () => await provider.InvokedAsync(
                    Invoked(session, "retry me"),
                    default));

        Assert.Contains("migration", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, session.StateBag.Count);
        Assert.Empty(_injector.Calls);
    }

    [Fact]
    public async Task FrameworkRejectsAmbiguousVersionOneRetryState()
    {
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new TestSession();
        session.StateBag.SetValue(
            provider.StateKeys.Single(),
            new
            {
                Version = 1,
                Batches = new Dictionary<string, object>(),
            });
        session = new TestSession(
            AgentSessionStateBag.Deserialize(session.StateBag.Serialize()));

        MongoDBConfigurationException exception =
            await Assert.ThrowsAsync<MongoDBConfigurationException>(
                async () => await provider.InvokedAsync(
                    Invoked(session, "retry me"),
                    default));

        Assert.Contains("migration", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, session.StateBag.Count);
        Assert.Empty(_injector.Calls);
    }

    // Nothing is guessed: a run whose session has no identity, or that has no session, fails with what to call.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFrameworkRunWithoutAnIdentityIsRejectedBeforeMongoDbAccess(bool withSession)
    {
        // The collection's client is disposed, so reaching the client in any way before the identity check (starting a
        // session, selecting a server, any operation) fails with ObjectDisposedException instead of the expected
        // exception; the call log alone sees only collection calls, not Database.Client.StartSessionAsync.
        var injector = FaultInjector.Over(LazyCollection.CreateOverDisposedClient());
        await using var provider = new MongoDBChatHistoryProvider(injector.Collection, Options());

        AgentSession? session = withSession ? new TestSession(new AgentSessionStateBag()) : null;

        MongoDBConfigurationException load = await Assert.ThrowsAsync<MongoDBConfigurationException>(
            async () => await provider.InvokingAsync(
                new ChatHistoryProvider.InvokingContext(new StubAgent(), session, [new ChatMessage(ChatRole.User, "q")]),
                default));
        MongoDBConfigurationException store = await Assert.ThrowsAsync<MongoDBConfigurationException>(
            async () => await provider.InvokedAsync(
                new ChatHistoryProvider.InvokedContext(
                    new StubAgent(), session, [new ChatMessage(ChatRole.User, "q")], []),
                default));

        Assert.Contains("SetMongoDBIdentity", load.Message, StringComparison.Ordinal);
        Assert.Contains("SetMongoDBIdentity", store.Message, StringComparison.Ordinal);
        Assert.Empty(injector.Calls);
    }

    [Fact]
    public async Task TheDirectMethodsRejectANullIdentity()
    {
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        await Assert.ThrowsAsync<ArgumentNullException>(() => provider.GetMessagesAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => provider.SaveMessagesAsync(null!, [new ChatMessage(ChatRole.User, "no")]));
        await Assert.ThrowsAsync<ArgumentNullException>(() => provider.ClearMessagesAsync(null!));

        Assert.Empty(_injector.Calls);
    }

    // The retry state an older or tampered session carries is validated before the save's first server call; each
    // malformed shape is a configuration failure with migration guidance, never a NullReferenceException or a written
    // message with an empty identity. The state goes in as raw JSON because the state bag drops null properties.
    [Theory]
    [InlineData("""{"version":3,"batches":{"fp":null}}""", "a batch has an invalid shape")]
    [InlineData("""{"version":3,"batches":{"fp":{"failed":null,"inFlight":{}}}}""", "a batch has an invalid shape")]
    [InlineData("""{"version":3,"batches":{"fp":{"failed":[],"inFlight":null}}}""", "a batch has an invalid shape")]
    [InlineData("""{"version":3,"batches":{" ":{"failed":[],"inFlight":{}}}}""", "a batch has an invalid shape")]
    [InlineData("""{"version":3,"batches":{"fp":{"failed":[],"inFlight":{"":{}}}}}""", "an in-flight attempt ID is empty")]
    [InlineData("""{"version":3,"lineage":"l","next":1,"batches":{"fp":{"failed":[{"lineage":"l","base":0}],"inFlight":{"":{}}}}}""", "an in-flight attempt ID is empty")]
    [InlineData("""{"version":3,"lineage":"l","next":1,"batches":{"fp":{"failed":[],"inFlight":{"a":{"lineage":"l","base":-1}}}}}""", "in-flight attempt contains an invalid position")]
    [InlineData("""{"version":3,"lineage":"l","next":1,"batches":{"fp":{"failed":[{"lineage":"l","base":-1}],"inFlight":{}}}}""", "failed attempt contains an invalid position")]
    [InlineData("""{"version":3,"batches":{"fp":{"failed":[null],"inFlight":{}}}}""", "failed attempt contains an invalid position")]
    [InlineData("""{"version":3,"batches":null}""", "the version is unsupported or required fields are missing")]
    [InlineData("""{"version":3,"lineage":" ","batches":{}}""", "the position cursor is invalid")]
    [InlineData("""{"version":3,"next":-1,"lineage":"l","batches":{}}""", "the position cursor is invalid")]
    [InlineData("""{"version":3,"next":5,"batches":{}}""", "the position cursor is invalid")]
    [InlineData("""{"version":3,"lineage":"l","next":1,"batches":{"fp":{"failed":[{"lineage":"l","base":1}],"inFlight":{}}}}""", "an attempt reserves a position beyond the cursor")]
    [InlineData("""{"version":3,"lineage":"l","next":1,"batches":{"fp":{"failed":[],"inFlight":{"a":{"lineage":"l","base":1}}}}}""", "an attempt reserves a position beyond the cursor")]
    [InlineData("""{"version":3,"lineage":"l","next":1,"batches":{"fp":{"failed":[{"base":0}],"inFlight":{}}}}""", "failed attempt contains an invalid position")]
    [InlineData("""{"version":3,"lineage":"l","next":1,"batches":{"fp":{"failed":[{"lineage":" ","base":0}],"inFlight":{}}}}""", "failed attempt contains an invalid position")]
    [InlineData("""{"version":3,"lineage":"l","next":1,"batches":{"fp":{"failed":[],"inFlight":{"a":{"lineage":"l"}}}}}""", "in-flight attempt contains an invalid position")]
    public async Task FrameworkRejectsAMalformedVersionThreeRetryState(string state, string detail)
    {
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new TestSession();
        session.StateBag.SetValue(provider.StateKeys.Single(), JsonNode.Parse(state));
        session = new TestSession(AgentSessionStateBag.Deserialize(session.StateBag.Serialize()));

        MongoDBConfigurationException exception = await Assert.ThrowsAsync<MongoDBConfigurationException>(
            async () => await provider.InvokedAsync(Invoked(session, "retry me"), default));

        Assert.Contains("Migration guidance", exception.Message, StringComparison.Ordinal);
        Assert.Contains($"Detail: {detail}.", exception.Message, StringComparison.Ordinal);
        // The rejected state is kept (not dropped or replaced), and nothing was sent.
        Assert.Equal(2, session.StateBag.Count);
        Assert.Empty(_injector.Calls);
    }

    // A failed agent run (the framework's InvokedContext with an exception and no response messages) stores nothing and
    // leaves the session state alone: the framework skips StoreChatHistoryAsync for it, and the provider doesn't
    // override that.
    [Fact]
    public async Task AFailedAgentRunStoresNothingAndLeavesSessionStateUntouched()
    {
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new TestSession();
        var context = new ChatHistoryProvider.InvokedContext(
            new StubAgent(),
            session,
            [new ChatMessage(ChatRole.User, "question") { MessageId = "q" }],
            new InvalidOperationException("the agent run failed"));

        await provider.InvokedAsync(context, default);

        Assert.Null(context.ResponseMessages);
        Assert.Empty(_injector.Calls);
        Assert.Equal(1, session.StateBag.Count);
    }

    [Fact]
    public async Task ConnectionStringClientIsOwnedAndInjectedCollectionIsNot()
    {
        MongoDBChatHistoryProvider injected = CreateProvider();
        var owned = new MongoDBChatHistoryProvider(
            LazyCollection.UnreachableConnectionString("history-owned"),
            "history_test",
            "messages",
            Options());

        Assert.False(injected.OwnsClient);
        Assert.True(owned.OwnsClient);
        await injected.DisposeAsync();
        await owned.DisposeAsync();
        await owned.DisposeAsync();
    }

    [Fact]
    public async Task UnserializableMessagesFailWithAMappingExceptionOnEveryStorePath()
    {
        // R-047: a value System.Text.Json cannot write must surface as the package's mapping exception, not as a raw
        // InvalidCastException, both for a direct save and when the default filter is opted out of.
        var unserializable = new ChatMessage(ChatRole.User, "question")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["raw"] = new BsonDocument("a", 1) },
        };
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.SaveMessagesAsync(new("session"), [unserializable]));

        await using MongoDBChatHistoryProvider optedOut = CreateProvider(
            Options() with { StoreInputRequestMessageFilter = static messages => messages });
        await Assert.ThrowsAsync<MongoDBMappingException>(
            async () => await optedOut.InvokedAsync(
                new ChatHistoryProvider.InvokedContext(new StubAgent(), new TestSession(), [unserializable], []),
                default));
        // Nothing was sent, so nothing was written.
        Assert.Empty(_injector.Calls);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task NonFiniteNumbersFailWithAMappingException(double value)
    {
        // System.Text.Json refuses NaN and infinity with an ArgumentException, which must not escape raw.
        var message = new ChatMessage(ChatRole.User, "question")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["p"] = value },
        };
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.SaveMessagesAsync(new("session"), [message]));

        Assert.Empty(_injector.Calls);
    }

    [Theory]
    [InlineData("type")]
    [InlineData("intptr")]
    [InlineData("stream")]
    public async Task UnserializableValuesAreMappingFailuresBeforeAnyWrite(string kind)
    {
        object value = kind switch
        {
            "type" => typeof(string),
            "intptr" => new IntPtr(1),
            "stream" => new MemoryStream(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.SaveMessagesAsync(
                new("session"),
                [new ChatMessage(ChatRole.User, "t")
                {
                    AdditionalProperties = new AdditionalPropertiesDictionary { ["p"] = value },
                }]));

        Assert.Empty(_injector.Calls);
    }

    [Fact]
    public async Task NullMessageInADirectBatchIsAMappingFailureBeforeAnyWrite()
    {
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.SaveMessagesAsync(
                new("session"),
                [new ChatMessage(ChatRole.User, "ok") { MessageId = "ok" }, null!]));

        // Nothing was sent, so nothing was written.
        Assert.Empty(_injector.Calls);
    }

    [Fact]
    public async Task DuplicateMessageIdsInOneBatchAreRejectedBeforeAnyWrite()
    {
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(
                new("session"),
                [new ChatMessage(ChatRole.User, "a") { MessageId = "dup" }, new ChatMessage(ChatRole.User, "a") { MessageId = "dup" }]));

        Assert.Contains("duplicate message ID", exception.Message, StringComparison.OrdinalIgnoreCase);
        // No read, no transaction, no write.
        Assert.Empty(_injector.Calls);
    }

    // R-054: the identity is the id and the content, so one id with different content is not a duplicate. The batch
    // passes the check and reaches the (absent) server, which fails it for another reason.
    [Fact]
    public async Task SameIdWithDifferentContentInOneBatchIsNotADuplicate()
    {
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        Exception? thrown = await Record.ExceptionAsync(() => provider.SaveMessagesAsync(
            new("session"),
            [new ChatMessage(ChatRole.User, "a") { MessageId = "dup" }, new ChatMessage(ChatRole.User, "b") { MessageId = "dup" }],
            cancelled.Token));

        Assert.DoesNotContain("duplicate message ID", thrown?.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        // The batch got past the duplicate check and reached the (absent) server.
        Assert.NotEmpty(_injector.Calls);
    }

    [Fact]
    public async Task BatchOfOnlyInjectedMessagesStoresNothingAndLeavesSessionStateUntouched()
    {
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new TestSession();

        await provider.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                new StubAgent(),
                session,
                [
                    new ChatMessage(ChatRole.User, "injected context")
                        .WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider, "rag"),
                ],
                []),
            default);

        Assert.Empty(_injector.Calls);
        Assert.Equal(1, session.StateBag.Count);
    }

    private MongoDBChatHistoryProvider CreateProvider(MongoDBChatHistoryProviderOptions? options = null) =>
        new(_injector.Collection, options ?? Options());

    private static MongoDBChatHistoryProviderOptions Options() =>
        new() { ApplicationId = "app", AgentId = "agent" };

    private static ChatHistoryProvider.InvokedContext Invoked(
        AgentSession session,
        string text) =>
        new(
            new StubAgent(),
            session,
            [new ChatMessage(ChatRole.User, text)],
            []);

    private sealed class TestSession : AgentSession
    {
        public TestSession() => this.SetMongoDBIdentity(new("session"));

        public TestSession(AgentSessionStateBag stateBag)
            : base(stateBag)
        {
        }
    }

    private sealed class StubAgent : AIAgent
    {
        protected override ValueTask<AgentSession> CreateSessionCoreAsync(
            CancellationToken cancellationToken) =>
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
