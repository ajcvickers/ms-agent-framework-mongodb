using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.IndexManagement;

/// <summary>
/// An application that never set a store up is told at its first use: without the ordinary indexes nothing is unique
/// and nothing expires.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
[FreshDatabase("Its tests need collections without indexes.")]
public sealed class FirstUseIndexCheckRealServerTests : IAsyncLifetime
{
    private static readonly MongoDBSessionIdentity Identity = new("conversation", "user");
    private static readonly MongoDBMemoryScope Scope = new("app", userId: "user");
    private static readonly ChatMessage[] Messages = [new(ChatRole.User, "hello")];

    private RealDatabase Db { get; set; } = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => Db = await RealDatabase.ForSharedTestAsync(GetType());

    public async ValueTask DisposeAsync()
    {
        if (Db is not null)
        {
            await Db.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("load")]
    [InlineData("save")]
    [InlineData("clear")]
    public Task HistoryRefusesToRunWithoutItsIndexes(string operation)
    {
        var history = new MongoDBChatHistoryProvider(
            Db.Database, new MongoDBChatHistoryProviderOptions { ApplicationId = "app", AgentId = "agent" });
        return RefusesAsync(operation switch
        {
            "load" => () => history.GetMessagesAsync(Identity, Token),
            "save" => () => history.SaveMessagesAsync(Identity, Messages, Token),
            _ => () => history.ClearMessagesAsync(Identity, Token),
        });
    }

    [Theory]
    [InlineData("get")]
    [InlineData("create")]
    [InlineData("set")]
    [InlineData("delete")]
    [InlineData("list")]
    public async Task TheSessionStoreRefusesToRunWithoutItsIndexes(string operation)
    {
        var store = new MongoDBAgentSessionStore(
            Db.Database, new MongoDBAgentSessionStoreOptions { ApplicationId = "app", AgentId = "agent" });
        AIAgent agent = new ChatClientAgent(new SilentChatClient());
        AgentSession session = await agent.CreateSessionAsync(Token);
        await RefusesAsync(operation switch
        {
            "get" => () => store.GetAsync(Identity, agent, cancellationToken: Token),
            "create" => () => store.CreateAsync(Identity, session, agent, cancellationToken: Token),
            "set" => () => store.SetAsync(Identity, session, agent, cancellationToken: Token),
            "delete" => () => store.DeleteAsync(Identity, cancellationToken: Token),
            _ => () => store.ListAsync("user", cancellationToken: Token),
        });
    }

    [Theory]
    [InlineData("save")]
    [InlineData("load")]
    [InlineData("latest")]
    [InlineData("list")]
    [InlineData("delete")]
    [InlineData("framework index")]
    public Task TheCheckpointStoreRefusesToRunWithoutItsIndexes(string operation)
    {
        var store = new MongoDBCheckpointStore(Db.Database, new MongoDBCheckpointStoreOptions { WorkflowId = "workflow" });
        using JsonDocument payload = JsonDocument.Parse("{}");
        JsonElement element = payload.RootElement.Clone();
        return RefusesAsync(operation switch
        {
            "save" => () => store.SaveCheckpointAsync("run", "one", element, cancellationToken: Token),
            "load" => () => store.LoadCheckpointAsync("run", "one", Token),
            "latest" => () => store.GetLatestCheckpointAsync("run", Token),
            "list" => () => store.ListCheckpointsAsync("run", 10, cancellationToken: Token),
            "delete" => () => store.DeleteCheckpointAsync("run", "one", Token),
            _ => async () => await store.RetrieveIndexAsync("run"),
        });
    }

    [Theory]
    [InlineData("store")]
    [InlineData("search")]
    [InlineData("delete")]
    [InlineData("clear session")]
    [InlineData("clear user")]
    [InlineData("list")]
    public Task MemoryRefusesToRunWithoutItsIndexes(string operation)
    {
        MongoDBMemoryProvider memory = Memory();
        return RefusesAsync(operation switch
        {
            "store" => () => memory.StoreAsync(Messages, Scope, Token),
            "search" => () => memory.SearchAsync("hello", Scope, cancellationToken: Token),
            "delete" => () => memory.DeleteByIdAsync("id", Scope, Token),
            "clear session" => () => memory.ClearSessionAsync("conversation", Scope, Token),
            "clear user" => () => memory.ClearUserAsync(Scope, Token),
            _ => () => memory.ListAsync(Scope, cancellationToken: Token),
        });
    }

    [Fact]
    public async Task ABadArgumentIsReportedBeforeTheMissingSetup()
    {
        MongoDBMemoryProvider memory = Memory();
        var checkpoints = new MongoDBCheckpointStore(
            Db.Database, new MongoDBCheckpointStoreOptions { WorkflowId = "workflow" });
        using JsonDocument payload = JsonDocument.Parse("{}");
        JsonElement element = payload.RootElement.Clone();

        await Assert.ThrowsAsync<ArgumentNullException>(() => memory.StoreAsync(null!, Scope, Token));
        await Assert.ThrowsAsync<MongoDBConfigurationException>(
            () => memory.ListAsync(Scope, cursor: " ", cancellationToken: Token));
        await Assert.ThrowsAsync<MongoDBConfigurationException>(
            () => checkpoints.SaveCheckpointAsync("run", " ", element, cancellationToken: Token));
    }

    [Fact]
    public async Task AnAgentRunFailsTooAlthoughMemoryFailsOpen()
    {
        AIAgent agent = new ChatClientAgent(
            new SilentChatClient(), new ChatClientAgentOptions { AIContextProviders = [Memory()] });
        AgentSession session = await agent.CreateSessionAsync(Token);
        session.SetMongoDBIdentity(Identity);

        await RefusesAsync(() => agent.RunAsync("hello", session, cancellationToken: Token));
    }

    [Fact]
    public async Task TheSameInstanceWorksOnceItIsSetUpAndLooksOnlyOnce()
    {
        MongoDBMemoryProvider memory = Memory();
        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => memory.ListAsync(Scope, cancellationToken: Token));
        // A look that failed is not remembered as one that succeeded.
        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => memory.ListAsync(Scope, cancellationToken: Token));

        // Set up by another instance, as a deployment step would.
        await Memory().EnsureIndexesAsync(new MongoDBIndexSetupOptions { WaitUntilReady = false }, Token);
        await memory.ListAsync(Scope, cancellationToken: Token);

        await Db.Collection("memories").Indexes.DropAllAsync(Token);
        await memory.ListAsync(Scope, cancellationToken: Token);
    }

    private MongoDBMemoryProvider Memory() => new(
        Db.Database,
        new RecordingEmbeddingGenerator(),
        new MongoDBMemoryProviderOptions { CollectionName = "memories", ApplicationId = "app", VectorDimensions = 3 });

    private static async Task RefusesAsync(Func<Task> operation)
    {
        MongoDBIndexMissingException missing = await Assert.ThrowsAsync<MongoDBIndexMissingException>(operation);
        Assert.Contains("run EnsureIndexesAsync", missing.Message, StringComparison.Ordinal);
    }

    private sealed class SilentChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
