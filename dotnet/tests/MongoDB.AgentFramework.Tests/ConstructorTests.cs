using System.Reflection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests;

/// <summary>
/// Every provider and store is created in the same way: from a database, options and an optional logger factory. None of
/// them owns anything, so none of them is disposable.
/// </summary>
public sealed class ConstructorTests
{
    private static readonly IMongoDatabase Database = LazyCollection.Create().Database;
    private static readonly IMongoCollection<BsonDocument> MemoryCollection = Database.GetCollection<BsonDocument>("memories");

    private static IMongoDatabase NoDatabase => null!;

    private static MongoDBChatHistoryProviderOptions History => new() { ApplicationId = "app", AgentId = "agent" };

    private static MongoDBAgentSessionStoreOptions Sessions => new() { ApplicationId = "app", AgentId = "agent" };

    private static MongoDBCheckpointStoreOptions Checkpoints => new() { WorkflowId = "workflow" };

    private static MongoDBMemoryProviderOptions Memory => new() { ApplicationId = "app" };

    private static MongoDBRetrieverOptions Rag => new() { CollectionName = "articles" };

    [Theory]
    [InlineData(typeof(MongoDBChatHistoryProvider))]
    [InlineData(typeof(MongoDBAgentSessionStore))]
    [InlineData(typeof(MongoDBCheckpointStore))]
    [InlineData(typeof(MongoDBMemoryProvider))]
    [InlineData(typeof(MongoDBRetriever))]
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
        Assert.Equal("database", Null(() => new MongoDBRetriever(NoDatabase, model, Rag)));
        Assert.Equal("options", Null(() => new MongoDBChatHistoryProvider(Database, null!)));
        Assert.Equal("options", Null(() => new MongoDBAgentSessionStore(Database, null!)));
        Assert.Equal("options", Null(() => new MongoDBCheckpointStore(Database, null!)));
        Assert.Equal("options", Null(() => new MongoDBMemoryProvider(Database, model, null!)));
        Assert.Equal("options", Null(() => new MongoDBRetriever(Database, model, null!)));
        Assert.Equal("embeddingGenerator", Null(() => new MongoDBMemoryProvider(Database, null!, Memory)));
        Assert.Equal("embeddingGenerator", Null(() => new MongoDBRetriever(Database, null, Rag)));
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
        Assert.Contains("CollectionName", Invalid(() => new MongoDBRetriever(Database, model, new MongoDBRetrieverOptions())));
    }

    [Fact]
    public void InvalidOptionsAreRefusedAtOnce()
    {
        var model = new RecordingEmbeddingGenerator();

        Assert.Contains("ApplicationId", Invalid(() => new MongoDBChatHistoryProvider(Database, new() { AgentId = "agent" })));
        Assert.Contains("AgentId", Invalid(() => new MongoDBAgentSessionStore(Database, new() { ApplicationId = "app" })));
        Assert.Contains("WorkflowId", Invalid(() => new MongoDBCheckpointStore(Database, new())));
        Assert.Contains("ApplicationId", Invalid(() => new MongoDBMemoryProvider(Database, model, new())));
        Assert.Contains("MaxResults", Invalid(() => new MongoDBRetriever(Database, model, Rag.With(static o => o.MaxResults = 0))));
        Assert.Contains("similarity", Invalid(
            () => new MongoDBMemoryProvider(Database, model, Memory.With(static o => o.Similarity = (MongoDBVectorSimilarity)9))));
    }

    [Fact]
    public void FullTextSearchNeedsNoEmbeddingGenerator()
    {
        var provider = new MongoDBRetriever(Database, null, Rag.With(static o => o.SearchMode = MongoDBSearchMode.FullText));

        Assert.NotNull(provider.CreateTextSearchProvider());
    }

    [Fact]
    public void AutomatedEmbeddingNeedsNoEmbeddingGenerator()
    {
        _ = new MongoDBMemoryProvider(Database, null, Memory.With(static o => o.AutoEmbedModel = "voyage-4"));
        _ = new MongoDBRetriever(Database, null, Rag.With(static o => o.AutoEmbedModel = "voyage-4"));

        Assert.Contains("AutoEmbedModel", Invalid(
            () => new MongoDBMemoryProvider(Database, null, Memory.With(static o => o.AutoEmbedModel = " "))));
        Assert.Contains("AutoEmbedModel", Invalid(
            () => new MongoDBRetriever(Database, null, Rag.With(static o => o.AutoEmbedModel = " "))));
        Assert.Contains("positive", Invalid(() => new MongoDBMemoryProvider(
            Database, null, Memory.With(static o => { o.AutoEmbedModel = "voyage-4"; o.VectorDimensions = 0; }))));
        // There is no vector to search.
        Assert.Contains("AutoEmbedModel", Invalid(() => new MongoDBRetriever(
            Database, null, Rag.With(static o => { o.AutoEmbedModel = "voyage-4"; o.SearchMode = MongoDBSearchMode.FullText; }))));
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
        Assert.Contains("VectorDimensions", Invalid(() => new MongoDBRetriever(Database, silent, Rag)));
        Assert.Contains("positive", Invalid(
            () => new MongoDBMemoryProvider(Database, reports, Memory.With(static o => o.VectorDimensions = 0))));
        Assert.Contains("positive", Invalid(
            () => new MongoDBRetriever(Database, reports, Rag.With(static o => o.VectorDimensions = 0))));

        static async Task<string> ExpectedAsync(RecordingEmbeddingGenerator model, int? configured)
        {
            // The internal constructor: the public one first looks for the indexes, and there is no server here.
            var memory = new MongoDBMemoryProvider(MemoryCollection, model, Memory.With(o => o.VectorDimensions = configured));
            var rag = new MongoDBRetriever(Database, model, Rag.With(o => o.VectorDimensions = configured));
            string fromMemory = (await Assert.ThrowsAsync<MongoDBEmbeddingException>(
                () => memory.SearchAsync("bike", new MongoDBMemoryScope { ApplicationId = "app", UserId = "user" }))).Message;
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
        var provider = new MongoDBMemoryProvider(MemoryCollection, new RecordingEmbeddingGenerator(), options);

        MongoDBRetrieverOptions ragOptions = Rag.With(static o => o.VectorDimensions = 4);
        var rag = new MongoDBRetriever(Database, new RecordingEmbeddingGenerator(), ragOptions);

        options.VectorDimensions = 3;
        options.MaxResults = 0;
        ragOptions.SearchMode = (MongoDBSearchMode)9;

        MongoDBEmbeddingException exception = await Assert.ThrowsAsync<MongoDBEmbeddingException>(
            () => provider.SearchAsync("bike", new MongoDBMemoryScope { ApplicationId = "app", UserId = "user" }));
        Assert.Contains("4", exception.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<MongoDBEmbeddingException>(() => rag.SearchAsync("bike"));
    }

    [Fact]
    public void EveryOptionIsCopied()
    {
        Func<IEnumerable<ChatMessage>, IEnumerable<ChatMessage>> a = static m => m, b = static m => m, c = static m => m;
        TimeSpan first = TimeSpan.FromMinutes(1), second = TimeSpan.FromMinutes(2), third = TimeSpan.FromMinutes(3);

        AllCopied(static o => o.Copy(), new MongoDBChatHistoryProviderOptions
        {
            CollectionName = "c", ApplicationId = "app", AgentId = "agent", MaxMessages = 7, MaxAge = TimeSpan.FromHours(1),
            Retention = first, RetrievalTimeout = second, PersistenceTimeout = third,
            ProvideOutputMessageFilter = a, StorageInputRequestMessageFilter = b, StorageInputResponseMessageFilter = c,
            TrustStoredIdentity = true,
            Attachments = new MongoDBGridFSAttachments(new MongoClient("mongodb://localhost").GetDatabase("d")),
            MaxInlineAttachmentBytes = 9,
        });
        AllCopied(static o => o.Copy(), new MongoDBAgentSessionStoreOptions
        {
            CollectionName = "c", ApplicationId = "app", AgentId = "agent",
            Retention = first, RetrievalTimeout = second, PersistenceTimeout = third,
            MapSessionKey = static _ => new MongoDBSessionIdentity("session"),
            AllowSessionsWithoutUser = true,
            Attachments = new MongoDBGridFSAttachments(new MongoClient("mongodb://localhost").GetDatabase("d")),
            MaxInlineAttachmentBytes = 9,
        });
        AllCopied(static o => o.Copy(), new MongoDBCheckpointStoreOptions
        {
            CollectionName = "c", TenantId = "tenant", ApplicationId = "app", WorkflowId = "workflow",
            Retention = first, RetrievalTimeout = second, PersistenceTimeout = third,
            Attachments = new MongoDBGridFSAttachments(new MongoClient("mongodb://localhost").GetDatabase("d")),
            MaxInlineAttachmentBytes = 9,
        });
        // StateFactory and the ids exclude each other, so it takes two to set everything.
        AllCopied(
            static o => o.Copy(),
            new MongoDBMemoryProviderOptions
            {
                ApplicationId = "app", AgentId = "agent", CollectionName = "c", VectorIndexName = "i", VectorFieldName = "f",
                AutoEmbedModel = "voyage-4",
                VectorDimensions = 4, MaxResults = 7, NumCandidates = 70, MinScore = 0.5, MaxMessageLength = 9, Exact = true,
                Similarity = MongoDBVectorSimilarity.Euclidean, ContextPrompt = "p", IncludeCurrentSession = true,
                SearchInputMessageFilter = a, StorageInputRequestMessageFilter = b, StorageInputResponseMessageFilter = c,
                PersistenceFailFast = true, Retention = first, RetrievalTimeout = second, PersistenceTimeout = third,
                TrustStoredIdentity = true,
                DiagnoseEmptySearch = false,
            },
            new MongoDBMemoryProviderOptions { StateFactory = static _ => new(new MongoDBMemoryScope { ApplicationId = "app" }) });
        AllCopied(static o => o.Copy(), new MongoDBRetrieverOptions
        {
            CollectionName = "c", SearchMode = MongoDBSearchMode.HybridRrf, VectorIndexName = "v", SearchIndexName = "s",
            VectorFieldName = "f", AutoEmbedModel = "voyage-4", VectorDimensions = 4, SearchTextFieldNames = ["t"], IdFieldName = "id",
            ChunkTextFieldName = "chunk", SourceIdFieldName = "sid", SourceNameFieldName = "name", SourceUrlFieldName = "url", MetadataFieldNames = ["m"],
            MaxResults = 7, NumCandidates = 80, VectorWeight = 2, TextWeight = 3, VectorCandidateLimit = 60,
            TextCandidateLimit = 61, EnableReranking = true, RerankModel = "rerank-3", RerankCandidateCount = 50,
            IncludeScoreDetails = true, MandatoryFilter = MongoDBSearchFilter.Equal("tenant", "t"), RetrievalTimeout = second,
            PersistenceTimeout = third,
            DiagnoseEmptySearch = false, Similarity = MongoDBVectorSimilarity.Euclidean, SearchAnalyzer = "lucene.english",
            FilterFactory = static _ => null, FilterFieldNames = ["category"], TenantFieldName = "tenant_id",
            TrustStoredIdentity = true, MinScore = 0.5,
        });

        static void AllCopied<T>(Func<T, T> copy, params T[] examples)
            where T : new()
        {
            var defaults = new T();
            foreach (PropertyInfo property in typeof(T).GetProperties())
            {
                // An option that is added later has to be added to an example, or this fails.
                Assert.True(
                    examples.Any(o => !Equals(property.GetValue(o), property.GetValue(defaults))),
                    $"No example sets {typeof(T).Name}.{property.Name}.");
                foreach (T example in examples.Where(o => !Equals(property.GetValue(o), property.GetValue(defaults))))
                {
                    Assert.Equal(property.GetValue(example), property.GetValue(copy(example)));
                }
            }
        }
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
        _ = new MongoDBRetriever(Database, model, Rag, factory);

        Assert.Equal(
            [
                typeof(MongoDBChatHistoryProvider).FullName!, typeof(MongoDBAgentSessionStore).FullName!,
                typeof(MongoDBCheckpointStore).FullName!, typeof(MongoDBMemoryProvider).FullName!, typeof(MongoDBRetriever).FullName!,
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

        var historyProvider = new MongoDBChatHistoryProvider(db.Database, history);
        var memoryProvider = new MongoDBMemoryProvider(db.Database, new RecordingEmbeddingGenerator(), memories);
        var sessionStore = new MongoDBAgentSessionStore(db.Database, sessions);
        var checkpointStore = new MongoDBCheckpointStore(db.Database, checkpoints);
        await SetUpAsync(historyProvider, memoryProvider, sessionStore, checkpointStore);

        await historyProvider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "hello")]);
        await memoryProvider.StoreAsync([new ChatMessage(ChatRole.User, "hello")], new MongoDBMemoryScope
        {
            ApplicationId = "app",
            UserId = "user",
        });
        await sessionStore.CreateAsync(new("session"), new Persistence.TestSession(), new Persistence.FakeSessionAgent());
        await checkpointStore.CreateCheckpointAsync("session", System.Text.Json.JsonSerializer.SerializeToElement("value"));

        List<string> names = await (await db.Database.ListCollectionNamesAsync()).ToListAsync();
        Assert.Equal(expected, names.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ChangingTheOptionsLaterDoesNotChangeWhereThingsAreStored()
    {
        await using RealDatabase db = await RealDatabase.ForTestAsync(GetType());
        var identity = new MongoDBSessionIdentity("session");
        var agent = new Persistence.FakeSessionAgent();
        var historyOptions = new MongoDBChatHistoryProviderOptions { ApplicationId = "app", AgentId = "agent" };
        var sessionOptions = new MongoDBAgentSessionStoreOptions { ApplicationId = "app", AgentId = "agent" };
        var checkpointOptions = new MongoDBCheckpointStoreOptions { WorkflowId = "workflow" };
        var history = new MongoDBChatHistoryProvider(db.Database, historyOptions);
        var sessions = new MongoDBAgentSessionStore(db.Database, sessionOptions);
        var checkpoints = new MongoDBCheckpointStore(db.Database, checkpointOptions);
        await SetUpAsync(history, sessions, checkpoints);

        (historyOptions.ApplicationId, sessionOptions.ApplicationId, checkpointOptions.WorkflowId) = ("other", "other", "other");
        await history.SaveMessagesAsync(identity, [new ChatMessage(ChatRole.User, "hello")]);
        await sessions.CreateAsync(identity, new Persistence.TestSession(), agent);
        Microsoft.Agents.AI.Workflows.CheckpointInfo checkpoint =
            await checkpoints.CreateCheckpointAsync("session", System.Text.Json.JsonSerializer.SerializeToElement("value"));

        Assert.Empty(await new MongoDBChatHistoryProvider(db.Database, historyOptions).GetMessagesAsync(identity));
        Assert.Single(await history.GetMessagesAsync(identity));
        historyOptions.ApplicationId = sessionOptions.ApplicationId = "app";
        checkpointOptions.WorkflowId = "workflow";
        Assert.Single(await new MongoDBChatHistoryProvider(db.Database, historyOptions).GetMessagesAsync(identity));
        Assert.NotNull(await new MongoDBAgentSessionStore(db.Database, sessionOptions).GetAsync(identity, agent));
        await new MongoDBCheckpointStore(db.Database, checkpointOptions).RetrieveCheckpointAsync("session", checkpoint);
    }

    private static async Task SetUpAsync(params IMongoDBIndexSetup[] stores)
    {
        foreach (IMongoDBIndexSetup store in stores)
        {
            await store.EnsureIndexesAsync(new MongoDBIndexSetupOptions { WaitUntilReady = false });
        }
    }
}
