using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using System.Runtime.CompilerServices;
using System.Text.Json;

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
        var provider = new MongoDBChatHistoryProvider(injector.Collection, Options());

        AgentSession? session = withSession ? new TestSession(new AgentSessionStateBag()) : null;

        InvalidOperationException load = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await provider.InvokingAsync(
                new ChatHistoryProvider.InvokingContext(new StubAgent(), session, [new ChatMessage(ChatRole.User, "q")]),
                default));
        InvalidOperationException store = await Assert.ThrowsAsync<InvalidOperationException>(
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
        MongoDBChatHistoryProvider provider = CreateProvider();

        await Assert.ThrowsAsync<ArgumentNullException>(() => provider.GetMessagesAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => provider.SaveMessagesAsync(null!, [new ChatMessage(ChatRole.User, "no")]));
        await Assert.ThrowsAsync<ArgumentNullException>(() => provider.ClearMessagesAsync(null!));

        Assert.Empty(_injector.Calls);
    }

    // A failed agent run (the framework's InvokedContext with an exception and no response messages) stores nothing and
    // leaves the session state alone: the framework skips StoreChatHistoryAsync for it, and the provider doesn't
    // override that.
    [Fact]
    public async Task AFailedAgentRunStoresNothingAndLeavesSessionStateUntouched()
    {
        MongoDBChatHistoryProvider provider = CreateProvider();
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
    public async Task UnserializableMessagesFailWithAMappingExceptionOnEveryStorePath()
    {
        // R-047: a value System.Text.Json cannot write must surface as the package's mapping exception, not as a raw
        // InvalidCastException, both for a direct save and when the default filter is opted out of.
        var unserializable = new ChatMessage(ChatRole.User, "question")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["raw"] = new BsonDocument("a", 1) },
        };
        MongoDBChatHistoryProvider provider = CreateProvider();

        await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.SaveMessagesAsync(new("session"), [unserializable]));

        MongoDBChatHistoryProvider optedOut = CreateProvider(
            Options().With(o => o.StorageInputRequestMessageFilter = static messages => messages));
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
        MongoDBChatHistoryProvider provider = CreateProvider();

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
        MongoDBChatHistoryProvider provider = CreateProvider();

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
        MongoDBChatHistoryProvider provider = CreateProvider();

        await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.SaveMessagesAsync(
                new("session"),
                [new ChatMessage(ChatRole.User, "ok") { MessageId = "ok" }, null!]));

        // Nothing was sent, so nothing was written.
        Assert.Empty(_injector.Calls);
    }

    // ABX-113: the app has to know what to change, so the error names the part, never what it holds.
    [Theory]
    [InlineData("message", "additionalProperties[\"trace\"]")]
    [InlineData("content", "contents[1].additionalProperties[\"trace\"]")]
    [InlineData("argument", "contents[0].arguments[\"trace\"]")]
    [InlineData("result", "contents[0].result")]
    [InlineData("type", "contents[0] (PrivateContent)")]
    public async Task AnUnserializableMessageNamesThePartThatCannotBeStored(string where, string part)
    {
        var bad = new ThrowsWhenRead();
        ChatMessage message = where switch
        {
            "message" => new ChatMessage(ChatRole.User, "t")
            {
                AdditionalProperties = new() { ["fine"] = 1, ["trace"] = bad },
            },
            "content" => new ChatMessage(
                ChatRole.User,
                [new TextContent("a"), new TextContent("b") { AdditionalProperties = new() { ["trace"] = bad } }]),
            "argument" => new ChatMessage(
                ChatRole.Assistant,
                [new FunctionCallContent("call", "tool", new Dictionary<string, object?> { ["trace"] = bad })]),
            "result" => new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call", bad)]),
            "type" => new ChatMessage(ChatRole.User, [new PrivateContent()]),
            _ => throw new ArgumentOutOfRangeException(nameof(where), where, null),
        };
        MongoDBChatHistoryProvider provider = CreateProvider();

        MongoDBMappingException exception = await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.SaveMessagesAsync(new("session"), [message]));

        Assert.Contains(part, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("swordfish", exception.Message, StringComparison.Ordinal);
        Assert.NotNull(exception.InnerException);
        Assert.Empty(_injector.Calls);
    }

    [Fact]
    public async Task BatchOfOnlyInjectedMessagesStoresNothingAndLeavesSessionStateUntouched()
    {
        MongoDBChatHistoryProvider provider = CreateProvider();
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

    private sealed class PrivateContent : AIContent;

    private sealed class ThrowsWhenRead
    {
        public string Value => throw new InvalidOperationException("the password is swordfish");
    }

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
