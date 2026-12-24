using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Driver;
using System.Runtime.CompilerServices;
using System.Text.Json;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.Persistence;

public sealed class MongoDBAgentSessionStoreIntegrationTests : IAsyncLifetime
{
    private RealDatabase _db = null!;

    public async ValueTask InitializeAsync() =>
        _db = await RealDatabase.ForTestAsync(GetType());

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "integration-persistence")]
    [Trait("Category", "Integration")]
    [FreshDatabase("It creates the store's indexes, which the shared database's structure check would report.")]
    public async Task ExactReloadCasRetryIsolationTtlAndAuthorizedCleanup()
    {
        IMongoCollection<MongoDB.Bson.BsonDocument> collection = _db.Collection("agent_sessions");

        var store = new MongoDBAgentSessionStore(collection, new MongoDBAgentSessionStoreOptions
        {
            ApplicationId = "integration-persistence",
            AgentId = "persistence-agent",
            DefaultExpiration = TimeSpan.FromDays(1),
        });
        var identity = new MongoDBSessionIdentity("session-a", "user-a", "tenant-a");
        var agent = new IntegrationFakeAgent();
        try
        {
            await store.EnsureIndexesAsync();
            await store.ValidateIndexesAsync();

            var bag = new AgentSessionStateBag();
            bag.SetValue("greeting", "hello");
            bag.SetValue("unknown_future_field", (object)JsonDocument.Parse("""{"a":1}""").RootElement);
            MongoDBAgentSessionRecord created = await store.CreateAsync(
                identity,
                new IntegrationTestSession(bag),
                agent);

            MongoDBAgentSessionRecord? crossTenant = await store.GetAsync(new("session-a", "user-a", "tenant-b"), agent);
            Assert.Null(crossTenant);

            // Retrying an identical CreateAsync call after real elapsed time should converge (not conflict) on
            // the originally persisted default expiry, without extending it.
            await Task.Delay(TimeSpan.FromMilliseconds(50));
            MongoDBAgentSessionRecord createRetried = await store.CreateAsync(
                identity,
                new IntegrationTestSession(bag),
                agent);
            Assert.Equal(created.Version, createRetried.Version);
            Assert.Equal(created.ExpiresAt, createRetried.ExpiresAt);

            MongoDBAgentSessionRecord updated = await store.SetAsync(
                identity,
                new IntegrationTestSession(bag),
                agent,
                expectedVersion: created.Version);
            Assert.Equal("2", updated.Version);

            // Retrying the same CAS write with the stale expected version should converge, not conflict, even
            // though real elapsed time means a freshly recomputed default expiry would differ from what the
            // first successful attempt already persisted; the retry must not extend it.
            await Task.Delay(TimeSpan.FromMilliseconds(50));
            MongoDBAgentSessionRecord retried = await store.SetAsync(
                identity,
                new IntegrationTestSession(bag),
                agent,
                expectedVersion: created.Version);
            Assert.Equal(updated.Version, retried.Version);
            Assert.Equal(updated.ExpiresAt, retried.ExpiresAt);

            MongoDBAgentSessionRecord? reloaded = await store.GetAsync(identity, agent);
            Assert.NotNull(reloaded);
            Assert.Equal("hello", reloaded!.Session.StateBag.GetValue<string>("greeting"));
            Assert.NotNull(reloaded.ExpiresAt);

            MongoDBAgentSessionPage page = await store.ListAsync("user-a", "tenant-a");
            Assert.Contains(page.Items, item => item.SessionId == "session-a");

            Assert.True(await store.DeleteAsync(identity));
            Assert.Null(await store.GetAsync(identity, agent));
        }
        finally
        {
            await store.DisposeAsync();
        }
    }

    private sealed class IntegrationTestSession : AgentSession
    {
        public IntegrationTestSession()
        {
        }

        public IntegrationTestSession(AgentSessionStateBag stateBag)
            : base(stateBag)
        {
        }
    }

    private sealed class IntegrationFakeAgent : AIAgent
    {
        protected override ValueTask<AgentSession> CreateSessionCoreAsync(
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<AgentSession>(new IntegrationTestSession());

        protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
            AgentSession session,
            JsonSerializerOptions? jsonSerializerOptions,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(session.StateBag.Serialize());

        protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
            JsonElement serializedSession,
            JsonSerializerOptions? jsonSerializerOptions,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<AgentSession>(
                new IntegrationTestSession(AgentSessionStateBag.Deserialize(serializedSession)));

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
