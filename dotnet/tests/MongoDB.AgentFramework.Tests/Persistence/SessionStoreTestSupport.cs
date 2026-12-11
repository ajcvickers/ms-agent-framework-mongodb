using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using System.Runtime.CompilerServices;
using System.Text.Json;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.Persistence;

// Shared by the Session store's Behavior (Integration) tests and the fast-loop validation and telemetry tests, so
// those classes don't depend on the Integration class.

internal sealed class TestSession : AgentSession
{
    public TestSession()
    {
    }

    public TestSession(AgentSessionStateBag stateBag)
        : base(stateBag)
    {
    }
}

internal sealed class FakeSessionAgent : AIAgent
{
    /// <summary>When set, <see cref="AIAgent.DeserializeSessionAsync"/> throws it (a custom agent's own failure).</summary>
    public Exception? DeserializeFailure { get; init; }

    protected override ValueTask<AgentSession> CreateSessionCoreAsync(
        CancellationToken cancellationToken) =>
        ValueTask.FromResult<AgentSession>(new TestSession());

    protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
        AgentSession session,
        JsonSerializerOptions? jsonSerializerOptions,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(session.StateBag.Serialize());

    protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
        JsonElement serializedSession,
        JsonSerializerOptions? jsonSerializerOptions,
        CancellationToken cancellationToken) =>
        DeserializeFailure is { } failure
            ? throw failure
            : ValueTask.FromResult<AgentSession>(new TestSession(AgentSessionStateBag.Deserialize(serializedSession)));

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
