using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.Bson;
using MongoDB.Driver;

#pragma warning disable MAAI001 // The hook's context constructor is experimental.

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// An identity that came back with a stored session says whose data to read, so it is used only when the application set
/// it in this process, or says it trusts where its sessions are stored.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class RestoredIdentityTests : HistoryRealServerTestBase
{
    private static readonly MongoDBSessionIdentity Identity = new("conversation", "alice", "tenant");

    [Fact]
    public async Task ASessionRestoredByTheAgentIsRefused()
    {
        await PrepareAsync();
        ChatClientAgent agent = Agent(CreateProvider());
        AgentSession restored = await RestoreAsync(agent, await SessionAsync(agent));

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.RunAsync("hello", restored));

        Assert.Contains("SetMongoDBIdentity", exception.Message, StringComparison.Ordinal);
        Assert.Contains("TrustStoredIdentity", exception.Message, StringComparison.Ordinal);
        Assert.Empty(await CreateProvider().GetMessagesAsync(Identity));
        // Reading it is still allowed: the application can look at it and decide.
        Assert.Equal(Identity, restored.GetMongoDBIdentity());
    }

    [Fact]
    public async Task ARestoredSessionIsNotStoredToEither()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
        ChatClientAgent agent = Agent(provider);
        AgentSession restored = await RestoreAsync(agent, await SessionAsync(agent));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.InvokedAsync(
                new ChatHistoryProvider.InvokedContext(
                    agent, restored, [new ChatMessage(ChatRole.User, "said")], []),
                default).AsTask());

        Assert.Empty(await provider.GetMessagesAsync(Identity));
    }

    [Fact]
    public async Task SettingTheIdentityAgainMakesARestoredSessionUsable()
    {
        await PrepareAsync();
        ChatClientAgent agent = Agent(CreateProvider());
        AgentSession restored = await RestoreAsync(agent, await SessionAsync(agent));

        restored.SetMongoDBIdentity(Identity);
        await agent.RunAsync("hello", restored);

        Assert.Equal(2, (await CreateProvider().GetMessagesAsync(Identity)).Count);
    }

    [Fact]
    public async Task SerializingASessionDoesNotStopItBeingUsed()
    {
        await PrepareAsync();
        ChatClientAgent agent = Agent(CreateProvider());
        AgentSession session = await SessionAsync(agent);

        await agent.SerializeSessionAsync(session);
        await agent.RunAsync("hello", session);

        Assert.Equal(2, (await CreateProvider().GetMessagesAsync(Identity)).Count);
    }

    [Fact]
    public async Task TrustStoredIdentityAcceptsARestoredSession()
    {
        await PrepareAsync();
        ChatClientAgent agent = Agent(Trusting());
        AgentSession restored = await RestoreAsync(agent, await SessionAsync(agent));

        await agent.RunAsync("hello", restored);

        Assert.Equal(2, (await CreateProvider().GetMessagesAsync(Identity)).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [FreshDatabase("It adds a Memory collection and a vector search index.")]
    public async Task MemoryFollowsTheSameRule(bool trusts)
    {
        var provider = new MongoDBMemoryProvider(
            Db.Database,
            new RecordingEmbeddingGenerator(),
            new MongoDBMemoryProviderOptions
            {
                CollectionName = "memories",
                ApplicationId = "app",
                VectorDimensions = 3,
                TrustStoredIdentity = trusts,
            });
        await provider.EnsureIndexesAsync(new MongoDBIndexSetupOptions { WaitUntilReady = false });
        var agent = new ChatClientAgent(
            new RecordingChatClient("one"), new ChatClientAgentOptions { AIContextProviders = [provider] });
        AgentSession restored = await RestoreAsync(agent, await SessionAsync(agent));

        Task Run() => agent.RunAsync("my bike", restored);

        if (trusts)
        {
            await Run();
        }
        else
        {
            InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(Run);
            Assert.Contains("TrustStoredIdentity", exception.Message, StringComparison.Ordinal);
        }

        Assert.Equal(trusts ? 1 : 0, await Db.Collection("memories").CountDocumentsAsync(Builders<BsonDocument>.Filter.Empty));
    }

    [Fact]
    [FreshDatabase("It adds the Session Store's collection and indexes.")]
    public async Task ASessionTheSessionStoreLoadsNeedsNoSetting()
    {
        await PrepareAsync();
        var store = new MongoDBAgentSessionStore(
            Db.Database, new MongoDBAgentSessionStoreOptions { ApplicationId = "app", AgentId = "agent" });
        await store.EnsureIndexesAsync();
        ChatClientAgent agent = Agent(CreateProvider());
        AgentSessionStoreKey key = new AgentSessionStoreKey(Identity.SessionId).WithPartition("isolation", "alice");
        AgentSession session = await store.GetOrCreateSessionAsync(agent, key);
        await agent.RunAsync("first", session);
        await store.SaveSessionAsync(agent, key, session);

        await agent.RunAsync("second", await store.GetOrCreateSessionAsync(agent, key));

        Assert.Equal(4, (await CreateProvider().GetMessagesAsync(new(Identity.SessionId, "alice"))).Count);
    }

    // The framework creates and restores a hosted agent's session itself, so an application reaches it through its agent.
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task AWorkflowResumedFromACheckpoint(bool setsOnRestore, bool trusts, bool succeeds)
    {
        await PrepareAsync();
        AIAgent agent = new IdentifyingAgent(Agent(trusts ? Trusting() : CreateProvider()), Identity, setsOnRestore);
        Workflow workflow = AgentWorkflowBuilder.BuildSequential(agent);
        CheckpointManager checkpoints = CheckpointManager.CreateInMemory();
        CheckpointInfo last;
        await using (StreamingRun run = await InProcessExecution.RunStreamingAsync(
                         workflow, new List<ChatMessage> { new(ChatRole.User, "first") }, checkpoints))
        {
            (Exception? failure, CheckpointInfo? checkpoint) = await DriveAsync(run);
            Assert.Null(failure);
            last = checkpoint!;
        }

        await using StreamingRun resumed = await InProcessExecution.ResumeStreamingAsync(workflow, last, checkpoints);
        await resumed.TrySendMessageAsync(new List<ChatMessage> { new(ChatRole.User, "second") });
        (Exception? error, _) = await DriveAsync(resumed);

        IReadOnlyList<ChatMessage> stored = await CreateProvider().GetMessagesAsync(Identity);
        Assert.Equal(succeeds, stored.Any(static message => message.Text == "second"));
        if (succeeds)
        {
            Assert.Null(error);
        }
        else
        {
            Assert.Contains("SetMongoDBIdentity", error!.ToString(), StringComparison.Ordinal);
        }
    }

    private static async Task<(Exception? Failure, CheckpointInfo? Last)> DriveAsync(StreamingRun run)
    {
        Exception? failure = null;
        CheckpointInfo? last = null;
        await run.TrySendMessageAsync(new TurnToken(emitEvents: true));
        await foreach (WorkflowEvent workflowEvent in run.WatchStreamAsync())
        {
            if (workflowEvent is SuperStepCompletedEvent { CompletionInfo.Checkpoint: { } checkpoint })
            {
                last = checkpoint;
            }

            failure ??= workflowEvent switch
            {
                WorkflowErrorEvent error => error.Exception,
                ExecutorFailedEvent failed => failed.Data,
                _ => null,
            };
        }

        return (failure, last);
    }

    private MongoDBChatHistoryProvider Trusting()
    {
        MongoDBChatHistoryProviderOptions options = Options();
        options.TrustStoredIdentity = true;
        return CreateProvider(options: options);
    }

    private static ChatClientAgent Agent(MongoDBChatHistoryProvider provider) =>
        new(
            new RecordingChatClient("one", "two", "three"),
            new ChatClientAgentOptions { Id = "agent", Name = "agent", ChatHistoryProvider = provider });

    private static async Task<AgentSession> SessionAsync(AIAgent agent)
    {
        AgentSession session = await agent.CreateSessionAsync();
        session.SetMongoDBIdentity(Identity);
        return session;
    }

    private static async Task<AgentSession> RestoreAsync(AIAgent agent, AgentSession session) =>
        await agent.DeserializeSessionAsync(await agent.SerializeSessionAsync(session));

    private sealed class IdentifyingAgent(AIAgent inner, MongoDBSessionIdentity identity, bool onRestore)
        : DelegatingAIAgent(inner)
    {
        protected override async ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken = default)
        {
            AgentSession session = await base.CreateSessionCoreAsync(cancellationToken);
            session.SetMongoDBIdentity(identity);
            return session;
        }

        protected override async ValueTask<AgentSession> DeserializeSessionCoreAsync(
            JsonElement serializedState,
            JsonSerializerOptions? jsonSerializerOptions = null,
            CancellationToken cancellationToken = default)
        {
            AgentSession session = await base.DeserializeSessionCoreAsync(
                serializedState, jsonSerializerOptions, cancellationToken);
            if (onRestore)
            {
                session.SetMongoDBIdentity(identity);
            }

            return session;
        }
    }
}
