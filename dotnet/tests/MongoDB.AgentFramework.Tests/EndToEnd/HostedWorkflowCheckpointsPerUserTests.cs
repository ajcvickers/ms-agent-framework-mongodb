using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.EndToEnd;

/// <summary>
/// A host has one agent for every caller, but a hosted workflow binds its checkpoint manager to each session it creates or
/// restores. The wrapper here, the one the README shows, gives each of those the current user's view.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
public sealed class HostedWorkflowCheckpointsPerUserTests : IAsyncLifetime
{
    private const string CollectionName = "checkpoints";

    private RealDatabase _db = null!;
    private string _user = "alice";

    public async ValueTask InitializeAsync()
    {
        _db = await RealDatabase.ForSharedTestAsync(GetType(), CollectionName);
        await CreateStore().EnsureIndexesAsync();
    }

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    public async Task EachUsersSessionKeepsItsCheckpointsInThatUsersView()
    {
        MongoDBCheckpointStore store = CreateStore();
        AIAgent agent = PerUserAgent(store, new RecordingChatClient("one", "two", "three"));

        _user = "alice";
        AgentSession alices = await agent.CreateSessionAsync();
        AssertRan(await agent.RunAsync("first", alices));
        _user = "bob";
        AgentSession bobs = await agent.CreateSessionAsync();
        AssertRan(await agent.RunAsync("first", bobs));

        List<BsonDocument> checkpoints = await CheckpointsAsync();
        Assert.Equal(["alice", "bob"], checkpoints.Select(static d => d.GetValue("user_id", "").AsString).Distinct().Order());
    }

    [Fact]
    public async Task ASessionRestoredForItsUserCarriesOnFromItsCheckpoint()
    {
        MongoDBCheckpointStore store = CreateStore();
        var model = new RecordingChatClient("one", "two", "three");
        AIAgent agent = PerUserAgent(store, model);
        AgentSession session = await agent.CreateSessionAsync();
        AssertRan(await agent.RunAsync("first", session));
        JsonElement saved = await agent.SerializeSessionAsync(session);
        int before = (await CheckpointsAsync()).Count;

        // Another process: a new wrapper over the same database.
        AIAgent again = PerUserAgent(CreateStore(), model);
        AgentResponse response = await again.RunAsync("second", await again.DeserializeSessionAsync(saved));

        AssertRan(response);
        Assert.Contains("two", response.Text, StringComparison.Ordinal);
        List<BsonDocument> checkpoints = await CheckpointsAsync();
        Assert.True(checkpoints.Count > before);
        Assert.All(checkpoints, static document => Assert.Equal("alice", document["user_id"].AsString));
        // One hosted session, one checkpoint session id: the second turn resumed it rather than starting another.
        Assert.Single(checkpoints.Select(static d => d["session_id"].AsString).Distinct());
    }

    [Fact]
    public async Task AnotherUserCannotCarryOnASession()
    {
        MongoDBCheckpointStore store = CreateStore();
        var model = new RecordingChatClient("one", "two");
        AIAgent agent = PerUserAgent(store, model);
        AgentSession session = await agent.CreateSessionAsync();
        AssertRan(await agent.RunAsync("first", session));
        JsonElement saved = await agent.SerializeSessionAsync(session);
        int before = (await CheckpointsAsync()).Count;

        _user = "bob";
        AgentSession bobs = await agent.DeserializeSessionAsync(saved);
        // Bob's view has no checkpoint of that id, so the workflow cannot resume and does not start over.
        await Assert.ThrowsAsync<KeyNotFoundException>(() => agent.RunAsync("second", bobs));

        Assert.Equal(before, (await CheckpointsAsync()).Count);
        Assert.Single(model.Requests);
    }

    // What Retention does to a conversation that rests for longer than that.
    [Fact]
    public async Task ASessionNeedsItsLatestCheckpointAndNoOther()
    {
        var model = new RecordingChatClient("one", "two", "three");
        AIAgent agent = PerUserAgent(CreateStore(), model);
        AgentSession session = await agent.CreateSessionAsync();
        AssertRan(await agent.RunAsync("first", session));
        JsonElement saved = await agent.SerializeSessionAsync(session);
        IMongoCollection<BsonDocument> stored = _db.Collection(CollectionName);
        BsonDocument latest = (await CheckpointsAsync()).OrderBy(static checkpoint => checkpoint["sequence"].ToInt64()).Last();
        await stored.DeleteManyAsync(new BsonDocument
        {
            { "_kind", "checkpoint" }, { "_id", new BsonDocument("$ne", latest["_id"]) },
        });

        AgentResponse second = await agent.RunAsync("second", await agent.DeserializeSessionAsync(saved));

        AssertRan(second);
        Assert.Contains("two", second.Text, StringComparison.Ordinal);

        await stored.DeleteOneAsync(new BsonDocument("_id", latest["_id"]));
        KeyNotFoundException gone = await Assert.ThrowsAsync<KeyNotFoundException>(
            async () => await agent.RunAsync("third", await agent.DeserializeSessionAsync(saved)));

        Assert.Contains("Retention", gone.Message, StringComparison.Ordinal);
        Assert.Equal(2, model.Requests.Count);
    }

    [Fact]
    public async Task ARunWithoutASessionStillUsesTheUsersView()
    {
        AIAgent agent = PerUserAgent(CreateStore(), new RecordingChatClient("one", "two"));

        AssertRan(await agent.RunAsync("first"));
        var streamed = new List<AgentResponseUpdate>();
        await foreach (AgentResponseUpdate update in agent.RunStreamingAsync("second"))
        {
            streamed.Add(update);
        }

        AssertRan(streamed.ToAgentResponse());

        List<BsonDocument> checkpoints = await CheckpointsAsync();
        Assert.NotEmpty(checkpoints);
        Assert.All(checkpoints, static document => Assert.Equal("alice", document["user_id"].AsString));
    }

    // A hosted workflow reports a failure in the response; it does not throw.
    private static string Errors(AgentResponse response) =>
        string.Join(";", response.Messages.SelectMany(static m => m.Contents).OfType<ErrorContent>().Select(static e => e.Message));

    private static void AssertRan(AgentResponse response) => Assert.Empty(Errors(response));

    private MongoDBCheckpointStore CreateStore() =>
        new(_db.Database, new MongoDBCheckpointStoreOptions { CollectionName = CollectionName, WorkflowId = "support" });

    private async Task<List<BsonDocument>> CheckpointsAsync() =>
        await _db.Collection(CollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("_kind", "checkpoint"))
            .ToListAsync();

    private PerUserWorkflowAgent PerUserAgent(MongoDBCheckpointStore store, IChatClient model)
    {
        Workflow workflow = AgentWorkflowBuilder.BuildSequential(new ChatClientAgent(model, new ChatClientAgentOptions { Id = "helper", Name = "helper" }));
        return new PerUserWorkflowAgent(workflow, store, () => _user);
    }

    private sealed class PerUserWorkflowAgent(Workflow workflow, MongoDBCheckpointStore store, Func<string> currentUser)
        : DelegatingAIAgent(Host(workflow, store))
    {
        private static AIAgent Host(Workflow workflow, MongoDBCheckpointStore store) =>
            workflow.AsAIAgent(
                "support",
                "support",
                includeExceptionDetails: true,
                executionEnvironment: InProcessExecution.OffThread.WithCheckpointing(CheckpointManager.CreateJson(store)));

        private AIAgent ForCurrentUser() => Host(workflow, store.ForUser(currentUser()));

        protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken = default) =>
            ForCurrentUser().CreateSessionAsync(cancellationToken);

        protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
            JsonElement serializedState,
            JsonSerializerOptions? jsonSerializerOptions = null,
            CancellationToken cancellationToken = default) =>
            ForCurrentUser().DeserializeSessionAsync(serializedState, jsonSerializerOptions, cancellationToken);

        // Without this the hosted agent would make its own session, with the store that belongs to no user.
        protected override async Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session = null,
            AgentRunOptions? options = null,
            CancellationToken cancellationToken = default) =>
            await base.RunCoreAsync(
                messages, session ?? await CreateSessionAsync(cancellationToken), options, cancellationToken);

        protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session = null,
            AgentRunOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            session ??= await CreateSessionAsync(cancellationToken);
            await foreach (AgentResponseUpdate update in base.RunCoreStreamingAsync(
                               messages, session, options, cancellationToken))
            {
                yield return update;
            }
        }
    }
}
