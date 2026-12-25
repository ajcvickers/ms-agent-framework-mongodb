using System.Reflection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests;

/// <summary>
/// Every provider and store is created in the same way: from a database, options and an optional logger factory. None of
/// them owns anything, so none of them is disposable.
/// </summary>
public sealed class ConstructorTests
{
    private static readonly IMongoDatabase Database = LazyCollection.Create().Database;

    private static IMongoDatabase NoDatabase => null!;

    private static MongoDBChatHistoryProviderOptions History => new() { ApplicationId = "app", AgentId = "agent" };

    private static MongoDBAgentSessionStoreOptions Sessions => new() { ApplicationId = "app", AgentId = "agent" };

    private static MongoDBCheckpointStoreOptions Checkpoints => new() { WorkflowId = "workflow" };

    private static MongoDBMemoryProviderOptions Memory => new() { ApplicationId = "app" };

    private static MongoDBRAGProviderOptions Rag => new() { CollectionName = "articles" };

    [Theory]
    [InlineData(typeof(MongoDBChatHistoryProvider))]
    [InlineData(typeof(MongoDBAgentSessionStore))]
    [InlineData(typeof(MongoDBCheckpointStore))]
    [InlineData(typeof(MongoDBMemoryProvider))]
    [InlineData(typeof(MongoDBRAGProvider))]
    [InlineData(typeof(MongoDBMemoryIndexManager))]
    [InlineData(typeof(MongoDBRAGIndexManager))]
    public void ThereIsOneConstructorAndNothingToDispose(Type type)
    {
        ParameterInfo[] parameters = Assert.Single(type.GetConstructors()).GetParameters();

        Assert.Equal(typeof(IMongoDatabase), parameters[0].ParameterType);
        Assert.Equal(typeof(ILoggerFactory), parameters[^1].ParameterType);
        Assert.True(parameters[^1].IsOptional);
        Assert.False(typeof(IDisposable).IsAssignableFrom(type));
        Assert.False(typeof(IAsyncDisposable).IsAssignableFrom(type));
    }

    [Fact]
    public void ANullArgumentIsNamed()
    {
        var model = new RecordingEmbeddingGenerator();

        Assert.Equal("database", Null(() => new MongoDBChatHistoryProvider(NoDatabase, History)));
        Assert.Equal("database", Null(() => new MongoDBAgentSessionStore(NoDatabase, Sessions)));
        Assert.Equal("database", Null(() => new MongoDBCheckpointStore(NoDatabase, Checkpoints)));
        Assert.Equal("database", Null(() => new MongoDBMemoryProvider(NoDatabase, model, Memory)));
        Assert.Equal("database", Null(() => new MongoDBRAGProvider(NoDatabase, model, Rag)));
        Assert.Equal("options", Null(() => new MongoDBChatHistoryProvider(Database, null!)));
        Assert.Equal("options", Null(() => new MongoDBAgentSessionStore(Database, null!)));
        Assert.Equal("options", Null(() => new MongoDBCheckpointStore(Database, null!)));
        Assert.Equal("options", Null(() => new MongoDBMemoryProvider(Database, model, null!)));
        Assert.Equal("options", Null(() => new MongoDBRAGProvider(Database, model, null!)));
        Assert.Equal("embeddingGenerator", Null(() => new MongoDBMemoryProvider(Database, null!, Memory)));
        Assert.Equal("embeddingGenerator", Null(() => new MongoDBRAGProvider(Database, null, Rag)));
    }

    [Fact]
    public void ACollectionNameIsRequired()
    {
        var model = new RecordingEmbeddingGenerator();

        Assert.Contains("CollectionName", Invalid(() => new MongoDBChatHistoryProvider(Database, History.With(static o => o.CollectionName = " "))));
        Assert.Contains("CollectionName", Invalid(() => new MongoDBAgentSessionStore(Database, Sessions.With(static o => o.CollectionName = " "))));
        Assert.Contains("CollectionName", Invalid(() => new MongoDBCheckpointStore(Database, Checkpoints.With(static o => o.CollectionName = " "))));
        Assert.Contains("CollectionName", Invalid(() => new MongoDBMemoryProvider(Database, model, Memory.With(static o => o.CollectionName = " "))));
        // The only one without a default: nobody can guess where the documents are.
        Assert.Contains("CollectionName", Invalid(() => new MongoDBRAGProvider(Database, model, new MongoDBRAGProviderOptions())));
    }

    [Fact]
    public void InvalidOptionsAreRefusedAtOnce()
    {
        var model = new RecordingEmbeddingGenerator();

        Assert.Contains("ApplicationId", Invalid(() => new MongoDBChatHistoryProvider(Database, new() { AgentId = "agent" })));
        Assert.Contains("AgentId", Invalid(() => new MongoDBAgentSessionStore(Database, new() { ApplicationId = "app" })));
        Assert.Contains("WorkflowId", Invalid(() => new MongoDBCheckpointStore(Database, new())));
        Assert.Contains("ApplicationId", Invalid(() => new MongoDBMemoryProvider(Database, model, new())));
        Assert.Contains("MaxResults", Invalid(() => new MongoDBRAGProvider(Database, model, Rag.With(static o => o.MaxResults = 0))));
        Assert.Contains("similarity", Invalid(
            () => new MongoDBMemoryProvider(Database, model, Memory.With(static o => o.Similarity = (MongoDBVectorSimilarity)9))));
        Assert.Contains("vectorDefinition", Invalid(() => new MongoDBRAGIndexManager(Database, "articles")));
    }

    [Fact]
    public void FullTextSearchNeedsNoEmbeddingGenerator()
    {
        var provider = new MongoDBRAGProvider(Database, null, Rag.With(static o => o.SearchMode = MongoDBSearchMode.FullText));

        Assert.NotNull(provider.CreateTextSearchProvider());
    }

    [Fact]
    public async Task TheEmbeddingGeneratorSaysHowManyDimensionsThereAreUnlessTheOptionsDo()
    {
        var reports = new RecordingEmbeddingGenerator { ReportedDimensions = 4 };
        var silent = new RecordingEmbeddingGenerator { ReportedDimensions = null };

        // The stand-in answers with three dimensions, so the error names the number that was expected.
        Assert.Contains("4", await ExpectedAsync(reports, configured: null), StringComparison.Ordinal);
        Assert.Contains("5", await ExpectedAsync(reports, configured: 5), StringComparison.Ordinal);
        Assert.Contains("5", await ExpectedAsync(silent, configured: 5), StringComparison.Ordinal);
        Assert.Contains("VectorDimensions", Invalid(() => new MongoDBMemoryProvider(Database, silent, Memory)));
        Assert.Contains("VectorDimensions", Invalid(() => new MongoDBRAGProvider(Database, silent, Rag)));
        Assert.Contains("positive", Invalid(
            () => new MongoDBMemoryProvider(Database, reports, Memory.With(static o => o.VectorDimensions = 0))));
        Assert.Contains("positive", Invalid(
            () => new MongoDBRAGProvider(Database, reports, Rag.With(static o => o.VectorDimensions = 0))));

        static async Task<string> ExpectedAsync(RecordingEmbeddingGenerator model, int? configured)
        {
            var memory = new MongoDBMemoryProvider(Database, model, Memory.With(o => o.VectorDimensions = configured));
            var rag = new MongoDBRAGProvider(Database, model, Rag.With(o => o.VectorDimensions = configured));
            string fromMemory = (await Assert.ThrowsAsync<MongoDBEmbeddingException>(
                () => memory.SearchAsync("bike", new MongoDBMemoryScope("app", userId: "user")))).Message;
            string fromRag = (await Assert.ThrowsAsync<MongoDBEmbeddingException>(() => rag.SearchAsync("bike"))).Message;
            Assert.Equal(Number(fromMemory), Number(fromRag));
            return fromMemory;
        }

        static char Number(string message) => message.Last(char.IsDigit);
    }

    [Fact]
    public async Task ChangingTheOptionsLaterChangesNothing()
    {
        MongoDBMemoryProviderOptions options = Memory.With(static o => o.VectorDimensions = 4);
        var provider = new MongoDBMemoryProvider(Database, new RecordingEmbeddingGenerator(), options);

        options.VectorDimensions = 3;
        options.MaxResults = 0;

        MongoDBEmbeddingException exception = await Assert.ThrowsAsync<MongoDBEmbeddingException>(
            () => provider.SearchAsync("bike", new MongoDBMemoryScope("app", userId: "user")));
        Assert.Contains("4", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheLoggerFactoryCreatesALoggerForEachType()
    {
        var factory = new RecordingLoggerFactory();
        var model = new RecordingEmbeddingGenerator();

        _ = new MongoDBChatHistoryProvider(Database, History, factory);
        _ = new MongoDBAgentSessionStore(Database, Sessions, factory);
        _ = new MongoDBCheckpointStore(Database, Checkpoints, factory);
        _ = new MongoDBMemoryProvider(Database, model, Memory, factory);
        _ = new MongoDBRAGProvider(Database, model, Rag, factory);

        Assert.Equal(
            [
                typeof(MongoDBChatHistoryProvider).FullName!, typeof(MongoDBAgentSessionStore).FullName!,
                typeof(MongoDBCheckpointStore).FullName!, typeof(MongoDBMemoryProvider).FullName!, typeof(MongoDBRAGProvider).FullName!,
            ],
            factory.Categories);
    }

    private static string? Null(Func<object> create) => Assert.Throws<ArgumentNullException>(create).ParamName;

    private static string Invalid(Func<object> create) => Assert.Throws<MongoDBConfigurationException>(create).Message;

    private sealed class RecordingLoggerFactory : ILoggerFactory
    {
        public List<string> Categories { get; } = [];

        public ILogger CreateLogger(string categoryName)
        {
            Categories.Add(categoryName);
            return NullLogger.Instance;
        }

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }
}

/// <summary>What the public constructors make writes to the collection that the options name.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
[FreshDatabase("Its test creates collections of its own.")]
public sealed class ConstructorCollectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheOptionsNameTheCollection(bool named)
    {
        await using RealDatabase db = await RealDatabase.ForTestAsync(GetType());
        var history = new MongoDBChatHistoryProviderOptions { ApplicationId = "app", AgentId = "agent" };
        var sessions = new MongoDBAgentSessionStoreOptions { ApplicationId = "app", AgentId = "agent" };
        var checkpoints = new MongoDBCheckpointStoreOptions { WorkflowId = "workflow" };
        var memories = new MongoDBMemoryProviderOptions { ApplicationId = "app" };
        string[] expected = ["agent_chat_history", "agent_memories", "agent_sessions", "workflow_checkpoints"];
        if (named)
        {
            expected = ["a", "b", "c", "d"];
            (history.CollectionName, memories.CollectionName, sessions.CollectionName, checkpoints.CollectionName) = ("a", "b", "c", "d");
        }

        await new MongoDBChatHistoryProvider(db.Database, history).SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "hello")]);
        await new MongoDBMemoryProvider(db.Database, new RecordingEmbeddingGenerator(), memories)
            .StoreAsync([new ChatMessage(ChatRole.User, "hello")], new MongoDBMemoryScope("app", userId: "user"));
        await new MongoDBAgentSessionStore(db.Database, sessions).CreateAsync(new("session"), new Persistence.TestSession(), new Persistence.FakeSessionAgent());
        await new MongoDBCheckpointStore(db.Database, checkpoints)
            .SaveCheckpointAsync("session", "checkpoint", System.Text.Json.JsonSerializer.SerializeToElement("value"));

        List<string> names = await (await db.Database.ListCollectionNamesAsync()).ToListAsync();
        Assert.Equal(expected, names.Order(StringComparer.Ordinal));
    }
}
