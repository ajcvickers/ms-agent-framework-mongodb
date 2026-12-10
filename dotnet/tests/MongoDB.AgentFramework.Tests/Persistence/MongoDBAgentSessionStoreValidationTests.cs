using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using System.Runtime.CompilerServices;
using System.Text.Json;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>
/// Input the store rejects before its first server call. The store sits on a real collection with no server behind
/// it (<see cref="LazyCollection"/>), so these run in the fast loop without Docker; a regression that reached the
/// server first would fail with a server-selection timeout instead of the expected exception. One test is the exception:
/// <c>GetAsyncPropagatesCancellation</c>, where the driver itself honours an already-cancelled token.
/// </summary>
public sealed class MongoDBAgentSessionStoreValidationTests
{
    private readonly MongoDBAgentSessionStore _store = new(
        LazyCollection.Create(),
        new MongoDBAgentSessionStoreOptions { ApplicationId = "app", AgentId = "agent" });

    [Fact]
    public async Task ListAsyncRejectsOutOfRangeLimit()
    {
        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => _store.ListAsync(0));
        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => _store.ListAsync(10_001));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t")]
    [InlineData(null)]
    public async Task WhitespaceOnlyOrNullSessionIdIsRejected(string? sessionId)
    {
        await Assert.ThrowsAsync<MongoDBConfigurationException>(() =>
            _store.CreateAsync(sessionId!, new TestSession(), new FakeSessionAgent()));
    }

    // An already-cancelled token is honoured by the driver itself, so this only proves the store doesn't swallow
    // or wrap the cancellation; it is not a test of the store's own cancellation checks.
    [Fact]
    public async Task GetAsyncPropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            _store.GetAsync("session-15", new FakeSessionAgent(), cancellationToken: cts.Token));
    }

    [Fact]
    public async Task InvalidExpectedVersionTokenIsRejected()
    {
        await Assert.ThrowsAsync<MongoDBConfigurationException>(() =>
            _store.SetAsync("session-16", new TestSession(), new FakeSessionAgent(), expectedVersion: "not-a-number"));
    }

    [Fact]
    public async Task ASessionThatDoesNotSerializeToAJsonObjectIsRejected()
    {
        var agent = new NonObjectSessionAgent();

        await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            _store.CreateAsync("session-17", new TestSession(), agent));
        await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            _store.SetAsync("session-17", new TestSession(), agent));
    }

    /// <summary>An agent whose session serializer returns a JSON string instead of an object.</summary>
    private sealed class NonObjectSessionAgent : AIAgent
    {
        protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<AgentSession>(new TestSession());

        protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
            AgentSession session,
            JsonSerializerOptions? jsonSerializerOptions,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(JsonSerializer.SerializeToElement("not an object"));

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
