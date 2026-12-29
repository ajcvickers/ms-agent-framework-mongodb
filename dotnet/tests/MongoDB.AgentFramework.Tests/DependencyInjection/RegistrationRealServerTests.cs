using MongoDB.AgentFramework.Tests.Persistence;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.DependencyInjection;

/// <summary>Registration in a service collection, and setup or validation when the host starts.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
[FreshDatabase("Its tests need an empty database.")]
public sealed class RegistrationRealServerTests : IAsyncLifetime
{
    private RealDatabase Db { get; set; } = null!;

    public async ValueTask InitializeAsync() => Db = await RealDatabase.ForSharedTestAsync(GetType());

    public async ValueTask DisposeAsync()
    {
        if (Db is not null)
        {
            await Db.DisposeAsync();
        }
    }

    [Fact]
    public void EveryTypeResolvesAndIsListedForIndexSetup()
    {
        var services = Services();
        services.AddMongoDBAgentFramework(Db.Name)
            .AddChatHistory(Identify)
            .AddMemory(Memory)
            .AddSessionStore(Identify)
            .AddRetriever(Help)
            .AddCheckpointStore(o => o.WorkflowId = "workflow");
        using ServiceProvider provider = services.BuildServiceProvider();

        IMongoDBIndexSetup[] expected =
        [
            provider.GetRequiredService<MongoDBChatHistoryProvider>(),
            provider.GetRequiredService<MongoDBMemoryProvider>(),
            provider.GetRequiredService<MongoDBAgentSessionStore>(),
            provider.GetRequiredService<MongoDBRetriever>(),
            provider.GetRequiredService<MongoDBCheckpointStore>(),
        ];

        Assert.Equal(expected, provider.GetServices<IMongoDBIndexSetup>());
        // Memory and RAG share a base type, so which one it would give is a matter of order.
        Assert.Null(provider.GetService<AIContextProvider>());
        Assert.Null(provider.GetService<ChatHistoryProvider>());
    }

    [Fact]
    public void NamedRegistrationsAreSeparateAndAHistoryOrSessionNameIsItsAgent()
    {
        var services = Services();
        services.AddMongoDBAgentFramework(Db.Name)
            .AddChatHistory("billing", o => o.ApplicationId = "app")
            .AddSessionStore("billing", o => o.ApplicationId = "app")
            .AddMemory("billing", Memory)
            .AddRetriever("help", Help)
            .AddRetriever("terms", o => { Help(o); o.CollectionName = "terms"; });
        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.NotSame(
            provider.GetRequiredKeyedService<MongoDBRetriever>("help"),
            provider.GetRequiredKeyedService<MongoDBRetriever>("terms"));
        Assert.Null(provider.GetService<MongoDBRetriever>());
        Assert.Equal(5, provider.GetServices<IMongoDBIndexSetup>().Count());

        IOptionsMonitor<MongoDBChatHistoryProviderOptions> history =
            provider.GetRequiredService<IOptionsMonitor<MongoDBChatHistoryProviderOptions>>();
        Assert.Equal("billing", history.Get("billing").AgentId);
        Assert.Equal(
            "billing",
            provider.GetRequiredService<IOptionsMonitor<MongoDBAgentSessionStoreOptions>>().Get("billing").AgentId);
        // An AgentId would narrow what Memory recalls.
        Assert.Null(provider.GetRequiredService<IOptionsMonitor<MongoDBMemoryProviderOptions>>().Get("billing").AgentId);

        // The store is built from the options with its name, so it has its agent.
        Assert.NotNull(provider.GetRequiredKeyedService<MongoDBAgentSessionStore>("billing"));
    }

    [Fact]
    public void AnAgentIdThatIsSetWinsOverTheName()
    {
        var services = Services();
        services.AddMongoDBAgentFramework(Db.Name)
            .AddChatHistory("billing", o => { o.ApplicationId = "app"; o.AgentId = "other"; });
        services.Configure<MongoDBChatHistoryProviderOptions>("billing", o => o.MaxMessages = 7);
        using ServiceProvider provider = services.BuildServiceProvider();

        MongoDBChatHistoryProviderOptions options =
            provider.GetRequiredService<IOptionsMonitor<MongoDBChatHistoryProviderOptions>>().Get("billing");

        Assert.Equal("other", options.AgentId);
        Assert.Equal(7, options.MaxMessages);
    }

    [Fact]
    public async Task RegisteringTwiceConfiguresTheSameOne()
    {
        var services = Services();
        services.AddMongoDBAgentFramework(Db.Name).AddMemory(Memory).AddMemory(o => o.MaxResults = 9);
        await using ServiceProvider provider = services.BuildServiceProvider();

        Assert.Single(provider.GetServices<IMongoDBIndexSetup>());
        Assert.Equal(
            9, provider.GetRequiredService<IOptionsMonitor<MongoDBMemoryProviderOptions>>().CurrentValue.MaxResults);
    }

    [Fact]
    public void MemoryNeedsAnEmbeddingGeneratorUnlessTheIndexEmbeds()
    {
        var services = new ServiceCollection();
        services.AddMongoDBAgentFramework(_ => Db.Database)
            .AddMemory("own", Memory)
            .AddMemory("automated", static o => { o.ApplicationId = "app"; o.AutoEmbedModel = "voyage-4"; });
        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredKeyedService<MongoDBMemoryProvider>("automated"));
        InvalidOperationException missing = Assert.Throws<InvalidOperationException>(
            () => provider.GetRequiredKeyedService<MongoDBMemoryProvider>("own"));
        Assert.Contains("IEmbeddingGenerator", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDatabaseCanComeFromAFunction()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddMongoDBAgentFramework(_ => Db.Database).AddCheckpointStore(o => o.WorkflowId = "workflow");
        await using ServiceProvider provider = services.BuildServiceProvider();

        await provider.GetRequiredService<MongoDBCheckpointStore>().EnsureIndexesAsync(cancellationToken: token);

        await provider.GetRequiredService<MongoDBCheckpointStore>().ValidateIndexesAsync(token);
    }

    [Fact]
    public async Task AHostThatAsksForNothingStartsWithoutIndexes()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using IHost host = Host(framework => framework.AddMemory(Memory));

        await host.StartAsync(token);

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(
            () => host.Services.GetRequiredService<MongoDBMemoryProvider>().ValidateIndexesAsync(token));
        await host.StopAsync(token);
    }

    [Fact]
    public async Task ValidateOnStartupStopsTheHostFromStarting()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using IHost host = Host(framework => framework.AddMemory(Memory).ValidateIndexesOnStartup());

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => host.StartAsync(token));
    }

    [Fact]
    public async Task EnsureOnStartupCreatesEveryIndexAndLogsWhatItWaitsFor()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var log = new RecordingLoggerProvider();
        using IHost host = Host(
            framework => framework.AddMemory(Memory).AddChatHistory(Identify).EnsureIndexesOnStartup(), log);

        await host.StartAsync(token);

        foreach (IMongoDBIndexSetup component in host.Services.GetServices<IMongoDBIndexSetup>())
        {
            await component.ValidateIndexesAsync(token);
        }

        Assert.Contains(log.Messages, message => message.Contains("agent_memories") && message.Contains("READY"));
        await host.StopAsync(token);
    }

    [Fact]
    public async Task EnsureOnStartupTakesSetupOptions()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var log = new RecordingLoggerProvider();
        using IHost host = Host(
            framework => framework.AddMemory(Memory).EnsureIndexesOnStartup(o => o.WaitUntilReady = false), log);

        await host.StartAsync(token);

        Assert.DoesNotContain(log.Messages, message => message.Contains("READY"));
        await host.StopAsync(token);
    }

    [Fact]
    public async Task TheLastStartupCallWins()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using IHost host = Host(framework =>
            framework.AddMemory(Memory).EnsureIndexesOnStartup().ValidateIndexesOnStartup());

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => host.StartAsync(token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryChatHistoryKeepsItsFilesInGridFSWhicheverIsAddedFirst(bool storeFirst)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var services = Services();
        MongoDBAgentFrameworkBuilder framework = services.AddMongoDBAgentFramework(Db.Name);
        if (storeFirst)
        {
            framework.StoreAttachmentsInGridFS("files");
        }

        framework.AddChatHistory(Identify).AddChatHistory("billing", o => o.ApplicationId = "app");
        if (!storeFirst)
        {
            framework.StoreAttachmentsInGridFS("files");
        }

        await using ServiceProvider provider = services.BuildServiceProvider();
        foreach (MongoDBChatHistoryProvider history in new[]
        {
            provider.GetRequiredService<MongoDBChatHistoryProvider>(),
            provider.GetRequiredKeyedService<MongoDBChatHistoryProvider>("billing"),
        })
        {
            await history.EnsureIndexesAsync(cancellationToken: token);
            await history.SaveMessagesAsync(new("s", "u"), [Photo()], token);
        }

        Assert.Equal(2, await CountAsync("files.files"));
    }

    [Fact]
    public async Task AttachmentsThatAreSetWinOverTheBuilder()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var services = Services();
        services.AddMongoDBAgentFramework(Db.Name)
            .AddChatHistory(o =>
            {
                Identify(o);
                o.Attachments = new MongoDBGridFSAttachments(Db.Database, "own");
            })
            .StoreAttachmentsInGridFS();
        await using ServiceProvider provider = services.BuildServiceProvider();
        MongoDBChatHistoryProvider history = provider.GetRequiredService<MongoDBChatHistoryProvider>();
        await history.EnsureIndexesAsync(cancellationToken: token);

        await history.SaveMessagesAsync(new("s", "u"), [Photo()], token);

        Assert.Equal(1, await CountAsync("own.files"));
    }

    [Fact]
    public async Task EachBuilderKeepsTheFilesOfItsOwnComponentsInItsOwnDatabase()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        string other = Db.Name + "_b";
        var services = Services();
        services.AddMongoDBAgentFramework(Db.Name)
            .AddChatHistory("first", static o => o.ApplicationId = "app").StoreAttachmentsInGridFS();
        services.AddMongoDBAgentFramework(other)
            .AddChatHistory("second", static o => o.ApplicationId = "app").StoreAttachmentsInGridFS();
        await using ServiceProvider provider = services.BuildServiceProvider();
        try
        {
            await SavePhotoAsync(provider.GetRequiredKeyedService<MongoDBChatHistoryProvider>("second"));

            Assert.Equal(0, await CountAsync("agent_attachments.files"));
            Assert.Equal(1, await CountAsync("agent_attachments.files", other));

            await SavePhotoAsync(provider.GetRequiredKeyedService<MongoDBChatHistoryProvider>("first"));

            Assert.Equal(1, await CountAsync("agent_attachments.files"));
            Assert.Equal(1, await CountAsync("agent_attachments.files", other));
        }
        finally
        {
            await Db.Client.DropDatabaseAsync(other, token);
        }
    }

    [Fact]
    public void ABuilderDoesNotKeepTheFilesOfAnothersComponents()
    {
        var services = Services();
        services.AddMongoDBAgentFramework(Db.Name).AddSessionStore(Identify).StoreAttachmentsInGridFS();
        services.AddMongoDBAgentFramework(Db.Name)
            .AddChatHistory(Identify)
            .AddSessionStore("other", static o => o.ApplicationId = "app")
            .AddCheckpointStore(static o => o.WorkflowId = "workflow");
        using ServiceProvider provider = services.BuildServiceProvider();

        IOptionsMonitor<MongoDBAgentSessionStoreOptions> sessions =
            provider.GetRequiredService<IOptionsMonitor<MongoDBAgentSessionStoreOptions>>();
        Assert.NotNull(sessions.CurrentValue.Attachments);
        Assert.Null(sessions.Get("other").Attachments);
        Assert.Null(provider.GetRequiredService<IOptionsMonitor<MongoDBChatHistoryProviderOptions>>().CurrentValue.Attachments);
        Assert.Null(provider.GetRequiredService<IOptionsMonitor<MongoDBCheckpointStoreOptions>>().CurrentValue.Attachments);
    }

    // The component is the one that the first builder made, so its files belong with its messages.
    [Fact]
    public async Task ABuilderThatConfiguresAnothersComponentKeepsItsFilesInTheComponentsDatabase()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        string other = Db.Name + "_b";
        var services = Services();
        services.AddMongoDBAgentFramework(Db.Name).AddChatHistory(Identify);
        services.AddMongoDBAgentFramework(other)
            .AddChatHistory(static o => o.MaxMessages = 7).StoreAttachmentsInGridFS();
        await using ServiceProvider provider = services.BuildServiceProvider();
        try
        {
            await SavePhotoAsync(provider.GetRequiredService<MongoDBChatHistoryProvider>());

            Assert.Equal(1, await CountAsync("agent_attachments.files"));
            Assert.Equal(0, await CountAsync("agent_attachments.files", other));
        }
        finally
        {
            await Db.Client.DropDatabaseAsync(other, token);
        }
    }

    // As a test host does that replaces what the application registered.
    [Fact]
    public async Task AComponentThatReplacesARemovedOneKeepsItsFilesInItsOwnDatabase()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        string removed = Db.Name + "_b";
        var services = Services();
        services.AddMongoDBAgentFramework(removed).AddChatHistory(Identify);
        services.RemoveAll<MongoDBChatHistoryProvider>();
        services.AddMongoDBAgentFramework(Db.Name).AddChatHistory(Identify).StoreAttachmentsInGridFS();
        await using ServiceProvider provider = services.BuildServiceProvider();
        try
        {
            await SavePhotoAsync(provider.GetRequiredService<MongoDBChatHistoryProvider>());

            Assert.Equal(1, await CountAsync("agent_attachments.files"));
            Assert.Equal(0, await CountAsync("agent_attachments.files", removed));
        }
        finally
        {
            await Db.Client.DropDatabaseAsync(removed, token);
        }
    }

    [Fact]
    public async Task UnreferencedFilesAreDeletedWhenTheHostStartsIfAsked()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var store = new MongoDBGridFSAttachments(Db.Database);
        var setup = new MongoDBChatHistoryProvider(Db.Database, new() { ApplicationId = "app", AgentId = "agent", Attachments = store });
        await setup.EnsureIndexesAsync(cancellationToken: token);
        await setup.SaveMessagesAsync(new("kept", "u"), [Photo()], token);
        await setup.SaveMessagesAsync(new("gone", "u"), [Photo()], token);
        await Db.Database.GetCollection<BsonDocument>("agent_chat_history")
            .DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("session_id", "gone"), token);
        await Db.Database.GetCollection<BsonDocument>("agent_attachments.files").UpdateManyAsync(
            FilterDefinition<BsonDocument>.Empty,
            Builders<BsonDocument>.Update.Set("uploadDate", DateTime.UtcNow.AddDays(-2)),
            cancellationToken: token);
        using IHost host = Host(framework => framework
            .AddChatHistory(Identify).StoreAttachmentsInGridFS().DeleteUnreferencedAttachmentsOnStartup());

        await host.StartAsync(token);

        Assert.Equal(1, await CountAsync("agent_attachments.files"));
        await host.StopAsync(token);
    }

    [Fact]
    public async Task SessionsAndCheckpointsKeepTheirFilesInGridFSTooAndAreCleanedUp()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using IHost host = Host(framework => framework
            .AddSessionStore(static o => { o.ApplicationId = "app"; o.AgentId = "agent"; o.MaxInlineAttachmentBytes = 0; })
            .AddCheckpointStore(static o => { o.WorkflowId = "workflow"; o.MaxInlineAttachmentBytes = 0; })
            .StoreAttachmentsInGridFS()
            .DeleteUnreferencedAttachmentsOnStartup());
        var sessions = host.Services.GetRequiredService<MongoDBAgentSessionStore>();
        var checkpoints = host.Services.GetRequiredService<MongoDBCheckpointStore>();
        await MongoDBIndexSetup.EnsureIndexesAsync([sessions, checkpoints], cancellationToken: token);
        var session = new Persistence.TestSession();
        session.StateBag.SetValue("photo", "data:image/png;base64,AQID");
        JsonElement state = JsonSerializer.SerializeToElement(new { photo = "data:image/png;base64,AQID" });
        foreach (string id in new[] { "kept", "gone" })
        {
            await sessions.CreateAsync(new(id, "u"), session, new FakeSessionAgent(), cancellationToken: token);
            await checkpoints.CreateCheckpointAsync(id, state);
        }

        Assert.Equal(4, await CountAsync("agent_attachments.files"));
        foreach (string collection in new[] { "agent_sessions", "workflow_checkpoints" })
        {
            await Db.Database.GetCollection<BsonDocument>(collection)
                .DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("session_id", "gone"), token);
        }

        await Db.Database.GetCollection<BsonDocument>("agent_attachments.files").UpdateManyAsync(
            FilterDefinition<BsonDocument>.Empty,
            Builders<BsonDocument>.Update.Set("uploadDate", DateTime.UtcNow.AddDays(-2)),
            cancellationToken: token);

        await host.StartAsync(token);

        Assert.Equal(2, await CountAsync("agent_attachments.files"));
        await host.StopAsync(token);
    }

    // The history has no index yet, so the clean-up fails.
    [Fact]
    public async Task ACleanUpThatFailsDoesNotStopTheHost()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var log = new RecordingLoggerProvider();
        using IHost host = Host(
            framework => framework
                .AddChatHistory(Identify).StoreAttachmentsInGridFS().DeleteUnreferencedAttachmentsOnStartup(),
            log);

        await host.StartAsync(token);

        Assert.Contains(log.Messages, message => message.Contains("unreferenced"));
        await host.StopAsync(token);
    }

    [Fact]
    public async Task ACleanUpWithNoAttachmentsDoesNothing()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using IHost host = Host(framework =>
            framework.AddChatHistory(Identify).AddMemory(Memory).DeleteUnreferencedAttachmentsOnStartup());

        await host.StartAsync(token);

        await host.StopAsync(token);
    }

    private static ChatMessage Photo() =>
        new(ChatRole.User, [new DataContent(new byte[2 * 1024 * 1024], "image/png")]);

    private static async Task SavePhotoAsync(MongoDBChatHistoryProvider history)
    {
        await history.EnsureIndexesAsync(cancellationToken: TestContext.Current.CancellationToken);
        await history.SaveMessagesAsync(new("s", "u"), [Photo()], TestContext.Current.CancellationToken);
    }

    private async Task<long> CountAsync(string collection, string? database = null) =>
        await Db.Client.GetDatabase(database ?? Db.Name).GetCollection<BsonDocument>(collection)
            .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: TestContext.Current.CancellationToken);

    [Fact]
    public void ABlankNameIsRefused()
    {
        MongoDBAgentFrameworkBuilder framework = Services().AddMongoDBAgentFramework(Db.Name);

        Assert.Throws<ArgumentException>(() => framework.AddRetriever(" ", Help));
        Assert.Throws<ArgumentException>(() => Services().AddMongoDBAgentFramework(" "));
    }

    private static void Identify(MongoDBChatHistoryProviderOptions options)
    {
        options.ApplicationId = "app";
        options.AgentId = "agent";
    }

    private static void Identify(MongoDBAgentSessionStoreOptions options)
    {
        options.ApplicationId = "app";
        options.AgentId = "agent";
    }

    private static void Memory(MongoDBMemoryProviderOptions options)
    {
        options.ApplicationId = "app";
        options.VectorDimensions = 3;
    }

    private static void Help(MongoDBRetrieverOptions options)
    {
        options.CollectionName = "help";
        options.VectorDimensions = 3;
    }

    private ServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMongoClient>(Db.Client);
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new RecordingEmbeddingGenerator());
        return services;
    }

    private IHost Host(Action<MongoDBAgentFrameworkBuilder> register, RecordingLoggerProvider? log = null)
    {
        HostApplicationBuilder builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new());
        foreach (ServiceDescriptor service in Services())
        {
            builder.Services.Add(service);
        }

        if (log is not null)
        {
            builder.Logging.AddProvider(log);
        }

        register(builder.Services.AddMongoDBAgentFramework(Db.Name));
        return builder.Build();
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider, ILogger
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                {
                    return [.. _messages];
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_messages)
            {
                _messages.Add(formatter(state, exception));
            }
        }
    }
}
