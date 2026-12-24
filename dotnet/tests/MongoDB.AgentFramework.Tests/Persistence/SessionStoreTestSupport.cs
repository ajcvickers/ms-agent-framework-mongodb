using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;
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

/// <summary>
/// The four reads a Session store write makes after the write conflicted or matched nothing (R-059). Each trigger seeds
/// the real collection so that its write ends in that read, then returns the write: <c>create</c> (the insert hits a
/// duplicate key; the read finds identical content and converges), <c>upsert</c> (an unconditional set collides with an
/// incompatible stored session), <c>set</c> (a compare-and-swap set with a stale expected version) and <c>delete</c> (a
/// delete with a stale expected version).
/// </summary>
internal static class SessionStoreFollowUpReads
{
    public const string SessionId = "session-x";

    public static async Task<FollowUpRead> ArrangeAsync(IMongoCollection<BsonDocument> collection, string trigger)
    {
        await new MongoDBAgentSessionStore(
                collection,
                new MongoDBAgentSessionStoreOptions { ApplicationId = "app", AgentId = "agent" })
            .CreateAsync(new(SessionId), new TestSession(), new FakeSessionAgent());
        switch (trigger)
        {
            case "create":
                return new FollowUpRead(
                    "InsertOneAsync",
                    Outcome: null,
                    (store, token) => store.CreateAsync(
                        new(SessionId), new TestSession(), new FakeSessionAgent(), cancellationToken: token));
            case "upsert":
                await collection.UpdateOneAsync(
                    FilterDefinition<BsonDocument>.Empty,
                    Builders<BsonDocument>.Update.Set("schema_version", 999));
                return new FollowUpRead(
                    "FindOneAndUpdateAsync",
                    typeof(MongoDBMappingException),
                    (store, token) => store.SetAsync(
                        new(SessionId), new TestSession(), new FakeSessionAgent(), cancellationToken: token));
            case "set":
                return new FollowUpRead(
                    "FindOneAndUpdateAsync",
                    typeof(MongoDBConcurrencyException),
                    (store, token) => store.SetAsync(
                        new(SessionId), new TestSession(), new FakeSessionAgent(), expectedVersion: "99",
                        cancellationToken: token));
            case "delete":
                return new FollowUpRead(
                    "DeleteOneAsync",
                    typeof(MongoDBConcurrencyException),
                    (store, token) => store.DeleteAsync(new(SessionId), expectedVersion: "99", cancellationToken: token));
            default:
                throw new ArgumentOutOfRangeException(nameof(trigger), trigger, "Unknown follow-up read trigger.");
        }
    }
}

/// <param name="Write">The collection method of the write that runs before the follow-up read.</param>
/// <param name="Outcome">The exception type the write ends in when the read succeeds; <see langword="null"/> when it returns.</param>
/// <param name="Run">Runs the write on a store over the arranged collection.</param>
internal sealed record FollowUpRead(
    string Write,
    Type? Outcome,
    Func<MongoDBAgentSessionStore, CancellationToken, Task> Run);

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
