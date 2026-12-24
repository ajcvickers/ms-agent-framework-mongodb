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
        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => _store.ListAsync(null, limit: 0));
        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => _store.ListAsync(null, limit: 10_001));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task ListAsyncRejectsABlankUserOrTenant(string blank)
    {
        // A blank value is a mistake, not "no user": it must not list the sessions stored without one.
        MongoDBConfigurationException user =
            await Assert.ThrowsAsync<MongoDBConfigurationException>(() => _store.ListAsync(blank));
        MongoDBConfigurationException tenant =
            await Assert.ThrowsAsync<MongoDBConfigurationException>(() => _store.ListAsync("user", blank));

        Assert.Contains("userId", user.Message, StringComparison.Ordinal);
        Assert.Contains("tenantId", tenant.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("session-1")] // Not base64.
    [InlineData("bm8tc2VwYXJhdG9y")] // "no-separator"
    [InlineData("eDpzZXNzaW9u")] // "x:session"
    [InlineData("MTIzOg==")] // "123:"
    [InlineData("MTr/")] // "1:" and an id that is not UTF-8.
    public async Task ListAsyncRejectsATokenItDidNotReturn(string token)
    {
        MongoDBConfigurationException exception = await Assert.ThrowsAsync<MongoDBConfigurationException>(() =>
            _store.ListAsync("user", continuationToken: token));

        Assert.Contains("continuationToken", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANullIdentityIsRejected()
    {
        var agent = new FakeSessionAgent();

        await Assert.ThrowsAsync<ArgumentNullException>("identity", () => _store.GetAsync(null!, agent));
        await Assert.ThrowsAsync<ArgumentNullException>(
            "identity", () => _store.CreateAsync(null!, new TestSession(), agent));
        await Assert.ThrowsAsync<ArgumentNullException>(
            "identity", () => _store.SetAsync(null!, new TestSession(), agent));
        await Assert.ThrowsAsync<ArgumentNullException>("identity", () => _store.DeleteAsync(null!));
    }

    // An already-cancelled token is honoured by the driver itself, so this only proves the store doesn't swallow
    // or wrap the cancellation; it is not a test of the store's own cancellation checks.
    [Fact]
    public async Task GetAsyncPropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            _store.GetAsync(new("session-15"), new FakeSessionAgent(), cancellationToken: cts.Token));
    }

    [Fact]
    public async Task InvalidExpectedVersionTokenIsRejected()
    {
        await Assert.ThrowsAsync<MongoDBConfigurationException>(() =>
            _store.SetAsync(new("session-16"), new TestSession(), new FakeSessionAgent(), expectedVersion: "not-a-number"));
    }

    [Fact]
    public async Task ASessionThatDoesNotSerializeToAJsonObjectIsRejected()
    {
        var agent = new NonObjectSessionAgent();

        await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            _store.CreateAsync(new("session-17"), new TestSession(), agent));
        await Assert.ThrowsAsync<MongoDBMappingException>(() =>
            _store.SetAsync(new("session-17"), new TestSession(), agent));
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
