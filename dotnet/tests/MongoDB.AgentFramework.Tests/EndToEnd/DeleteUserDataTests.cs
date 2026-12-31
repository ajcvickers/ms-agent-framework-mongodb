using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.AgentFramework.Tests.Persistence;
using MongoDB.Bson;
using System.Text.Json;
using TestSession = MongoDB.AgentFramework.Tests.Persistence.TestSession;

namespace MongoDB.AgentFramework.Tests.EndToEnd;

/// <summary>
/// The calls the README gives for deleting a user's data, over every store: nothing that names the user is left.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
public sealed class DeleteUserDataTests : IAsyncLifetime
{
    private const string User = "user-8812";
    private const string OtherUser = "user-77";
    private const string Tenant = "tenant-1";

    private static readonly string[] Collections = ["memories", "history", "sessions", "checkpoints"];

    private RealDatabase _db = null!;

    public async ValueTask InitializeAsync() =>
        _db = await RealDatabase.ForSharedTestAsync(GetType(), Collections);

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    public async Task NothingThatNamesTheUserIsLeft()
    {
        var memory = new MongoDBMemoryProvider(
            _db.Collection("memories"),
            new RecordingEmbeddingGenerator(),
            new MongoDBMemoryProviderOptions { ApplicationId = "my-app" });
        var history = new MongoDBChatHistoryProvider(
            _db.Collection("history"),
            new MongoDBChatHistoryProviderOptions { ApplicationId = "my-app", AgentId = "assistant" });
        var sessions = new MongoDBAgentSessionStore(
            _db.Collection("sessions"),
            new MongoDBAgentSessionStoreOptions { ApplicationId = "my-app", AgentId = "assistant" });
        var checkpoints = new MongoDBCheckpointStore(
            _db.Collection("checkpoints"), new MongoDBCheckpointStoreOptions { WorkflowId = "workflow" });
        var agent = new FakeSessionAgent();

        foreach (string user in new[] { User, OtherUser })
        {
            var shared = new MongoDBMemoryScope { ApplicationId = "my-app", UserId = user, TenantId = Tenant };
            var own = new MongoDBMemoryScope
            {
                ApplicationId = "my-app",
                AgentId = "assistant",
                UserId = user,
                TenantId = Tenant,
            };
            await memory.StoreAsync([new ChatMessage(ChatRole.User, "I ride a bike")], shared);
            await memory.StoreAsync([new ChatMessage(ChatRole.User, "I like blue")], own);
            foreach (string session in new[] { "monday", "tuesday" })
            {
                var identity = new MongoDBSessionIdentity(session, user, Tenant);
                await history.SaveMessagesAsync(identity, [new ChatMessage(ChatRole.User, "hello")]);
                await sessions.CreateAsync(identity, new TestSession(), agent);
                await checkpoints.ForUser(user, Tenant)
                    .CreateCheckpointAsync(session, JsonSerializer.SerializeToElement("state"));
            }
        }

        int before = await CountMentionsAsync(User);
        int others = await CountMentionsAsync(OtherUser);

        await memory.ClearAsync(new MongoDBMemoryScope
        {
            ApplicationId = "my-app",
            UserId = User,
            TenantId = Tenant,
            AnyAgent = true,
        });
        await history.ClearUserMessagesAsync(User, Tenant);
        string? page = null;
        do
        {
            MongoDBAgentSessionPage listed = await sessions.ListAsync(User, Tenant, continuationToken: page);
            foreach (MongoDBAgentSessionSummary session in listed.Items)
            {
                await sessions.DeleteAsync(new MongoDBSessionIdentity(session.SessionId, User, Tenant));
            }

            page = listed.ContinuationToken;
        }
        while (page is not null);

        await checkpoints.ForUser(User, Tenant).DeleteAllCheckpointsAsync();

        // Two memories, two messages and two counters, two sessions, two checkpoints and two counters.
        Assert.Equal(12, before);
        Assert.Equal(0, await CountMentionsAsync(User));
        Assert.Equal(others, await CountMentionsAsync(OtherUser));
    }

    private async Task<int> CountMentionsAsync(string user)
    {
        int mentions = 0;
        foreach (string collection in Collections)
        {
            mentions += (await _db.DocumentsAsync(collection))
                .Count(document => document.ToJson().Contains(user, StringComparison.Ordinal));
        }

        return mentions;
    }
}
