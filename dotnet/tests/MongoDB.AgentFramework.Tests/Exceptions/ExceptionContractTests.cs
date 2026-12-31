using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.AgentFramework.Tests.Persistence;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Exceptions;

/// <summary>What a caller can catch: few types, one for an unreachable server, and .NET's own for bad arguments.</summary>
public sealed class ExceptionContractTests
{
    [Fact]
    public void ThereAreSixPublicExceptionTypes()
    {
        string[] types =
        [
            .. typeof(MongoDBAgentFrameworkException).Assembly.GetExportedTypes()
                .Where(type => typeof(Exception).IsAssignableFrom(type))
                .Select(type => type.Name)
                .OrderBy(name => name, StringComparer.Ordinal),
        ];

        Assert.Equal(
            [
                "MongoDBAgentFrameworkException", "MongoDBCapabilityException", "MongoDBConcurrencyException",
                "MongoDBConfigurationException", "MongoDBIndexException", "MongoDBUnavailableException",
            ],
            types);
    }

    [Fact]
    public async Task AnUnreachableServerIsOneExceptionForEveryOperation()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var client = new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=200");
        IMongoDatabase database = client.GetDatabase("unreachable");
        var identity = new MongoDBSessionIdentity("session", "user");
        var history = new MongoDBChatHistoryProvider(
            database, new MongoDBChatHistoryProviderOptions { ApplicationId = "app", AgentId = "agent" });
        var memory = new MongoDBMemoryProvider(
            database, new RecordingEmbeddingGenerator(), new MongoDBMemoryProviderOptions { ApplicationId = "app" });
        var retriever = new MongoDBRetriever(
            database, new RecordingEmbeddingGenerator(), new MongoDBRetrieverOptions { CollectionName = "c" });
        var checkpoints = new MongoDBCheckpointStore(database, new MongoDBCheckpointStoreOptions { WorkflowId = "w" });
        var scope = new MongoDBMemoryScope { ApplicationId = "app", UserId = "user" };
        Func<Task>[] calls =
        [
            () => history.GetMessagesAsync(identity, token),
            () => history.SaveMessagesAsync(identity, [new ChatMessage(ChatRole.User, "hello")], token),
            () => history.EnsureIndexesAsync(cancellationToken: token),
            () => memory.SearchAsync("query", scope, cancellationToken: token),
            () => memory.EnsureIndexesAsync(cancellationToken: token),
            () => retriever.SearchAsync("query", token),
            async () => await checkpoints.RetrieveIndexAsync("session"),
        ];

        Exception?[] failures = await Task.WhenAll(calls.Select(async call => await Record.ExceptionAsync(call)));

        Assert.All(failures, failure =>
        {
            MongoDBUnavailableException unavailable = Assert.IsAssignableFrom<MongoDBUnavailableException>(failure);
            Assert.True(unavailable.IsTransient);
        });
    }

    [Fact]
    public void BadArgumentsAreArgumentExceptions()
    {
        Assert.Throws<ArgumentException>("sessionId", () => new MongoDBSessionIdentity(""));
        Assert.Throws<ArgumentNullException>("sessionId", () => new MongoDBSessionIdentity(null!));
        Assert.Throws<ArgumentException>("userId", () => new MongoDBSessionIdentity("session", " "));
        Assert.Throws<ArgumentException>(() => new MongoDBMemoryProvider.State(new MongoDBMemoryScope()));
        Assert.Throws<ArgumentException>("fieldPath", () => MongoDBSearchFilter.Equal("a..b", 1));
        Assert.Throws<ArgumentException>(() => MongoDBSearchFilter.In("field", []));
        Assert.Throws<ArgumentException>(() => MongoDBSearchFilter.And());
    }

    [Fact]
    public async Task BadCallArgumentsAreArgumentExceptions()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var memory = new MongoDBMemoryProvider(
            LazyCollection.Create(), new RecordingEmbeddingGenerator(),
            new MongoDBMemoryProviderOptions { ApplicationId = "app" });
        var scope = new MongoDBMemoryScope { ApplicationId = "app", UserId = "user" };

        await Assert.ThrowsAsync<ArgumentException>("query", () => memory.SearchAsync(" ", scope, cancellationToken: token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            "maxResults", () => memory.SearchAsync("q", scope, maxResults: 0, cancellationToken: token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            "limit", () => memory.ListAsync(scope, limit: 0, cancellationToken: token));
    }

    [Fact]
    public void AnOptionThatIsWrongIsStillAConfigurationException()
    {
        var failure = Assert.Throws<MongoDBConfigurationException>(() => new MongoDBChatHistoryProvider(
            LazyCollection.Create(), new MongoDBChatHistoryProviderOptions { AgentId = "agent" }));

        Assert.False(failure.IsTransient);
    }

    [Fact]
    public async Task ARunThatDoesNotSayWhoseConversationItIsIsAnInvalidOperation()
    {
        var history = new MongoDBChatHistoryProvider(
            LazyCollection.Create(), new MongoDBChatHistoryProviderOptions { ApplicationId = "app", AgentId = "agent" });
#pragma warning disable MAAI001 // The hook's context is an evaluation-purposes-only API in this package version.
        var context = new ChatHistoryProvider.InvokingContext(new FakeSessionAgent(), null, []);
#pragma warning restore MAAI001

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await history.InvokingAsync(context, TestContext.Current.CancellationToken));
    }
}
