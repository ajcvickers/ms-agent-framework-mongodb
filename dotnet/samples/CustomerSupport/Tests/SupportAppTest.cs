using BehindTheScenes;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.AgentFramework;
using MongoDB.Bson;
using MongoDB.Driver;

namespace CustomerSupport.Tests;

/// <summary>One initialized database for the tests of a class: building search indexes takes most of a test's time.</summary>
public sealed class SupportDatabase(AtlasLocal atlas) : IAsyncLifetime
{
    private readonly string _name = $"support_{Guid.NewGuid():N}";
    private int _others;

    public SupportApp App { get; private set; } = null!;

    public ActivityRecorder Recorder => atlas.Recorder;

    public async ValueTask InitializeAsync()
    {
        App = Reopen();
        await App.Database.InitializeAsync();
    }

    /// <summary>Opens the app as a restarted process would: only the database is shared with earlier instances.</summary>
    public SupportApp Reopen(WordEmbeddings? embeddings = null, string model = "words", IMongoClient? client = null)
    {
        embeddings ??= new WordEmbeddings();
        return Open(_name, embeddings, model, client);
    }

    /// <summary>Opens the app on an empty database of its own, for a test that changes what every other one reads.</summary>
    public (SupportApp App, IMongoDatabase Database) OpenEmpty()
    {
        string name = $"{_name}_{Interlocked.Increment(ref _others)}";
        return (Open(name, new WordEmbeddings(), "words"), atlas.Client.GetDatabase(name));
    }

    public SupportApp Open(string name, WordEmbeddings embeddings, string model, IMongoClient? client = null)
    {
        return new SupportApp(client ?? atlas.Client, embeddings, new CustomerSupportOptions
        {
            DatabaseName = name,
            EmbeddingModel = model,
            EmbeddingDimensions = embeddings.Dimensions,
            // One shared word is enough for the stand-in embedder; none scores 0.5.
            MinMemoryScore = 0.55,
        });
    }

    /// <summary>The collection itself, as someone with a database tool sees it.</summary>
    public IMongoCollection<BsonDocument> Collection(string name) => atlas.Client.GetDatabase(_name).GetCollection<BsonDocument>(name);

    public Task ClearRefundsAsync() =>
        atlas.Client.GetDatabase(_name).GetCollection<BsonDocument>("refunds").DeleteManyAsync(new BsonDocument());

    public async ValueTask DisposeAsync()
    {
        await atlas.Client.DropDatabaseAsync(_name);
        for (int other = 1; other <= _others; other++)
        {
            await atlas.Client.DropDatabaseAsync($"{_name}_{other}");
        }
    }
}

/// <summary>The parts of the app, from the services that <c>AddCustomerSupport</c> registers.</summary>
public sealed class SupportApp(IMongoClient client, WordEmbeddings embeddings, CustomerSupportOptions options)
{
    private readonly IServiceProvider _services = new ServiceCollection()
        .AddLogging()
        .AddSingleton(client)
        .AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings)
        .AddCustomerSupport(options)
        .BuildServiceProvider();

    public Shop Shop => _services.GetRequiredService<Shop>();

    public CustomerData CustomerData => _services.GetRequiredService<CustomerData>();

    /// <summary>Not started: nothing here runs hosted services.</summary>
    public RefundFeed Feed => _services.GetRequiredService<RefundFeed>();

    public HelpCentre HelpCentre => _services.GetRequiredService<HelpCentre>();

    public DatabaseSetup Database => _services.GetRequiredService<DatabaseSetup>();

    public MongoDBAgentSessionStore Sessions => _services.GetRequiredService<MongoDBAgentSessionStore>();

    public MongoDBMemoryProvider Memory => _services.GetRequiredService<MongoDBMemoryProvider>();

    public MongoDBCheckpointStore Checkpoints => _services.GetRequiredService<MongoDBCheckpointStore>();

    public TextSearchProvider Help => _services.GetRequiredService<TextSearchProvider>();

    public SupportAgent Agent(IChatClient model, RefundService refunds) =>
        ActivatorUtilities.CreateInstance<SupportAgent>(_services, model, refunds);
}

/// <summary>What the app promises, on a real server. The classes run in parallel; the tests in a class share a database.</summary>
public abstract class SupportAppTest(SupportDatabase database) : IClassFixture<SupportDatabase>, IAsyncLifetime
{
    protected static readonly Customer Ines = DemoData.Customers[0];
    protected static readonly Customer Tomasz = DemoData.Customers[1];

    protected SupportApp App => database.App;

    protected ActivityRecorder Recorder => database.Recorder;

    public async ValueTask InitializeAsync() => await database.ClearRefundsAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    protected IMongoCollection<BsonDocument> Collection(string name) => database.Collection(name);

    protected SupportApp Reopen(WordEmbeddings? embeddings = null, string model = "words") => database.Reopen(embeddings, model);

    protected (SupportApp App, IMongoDatabase Database) OpenEmpty() => database.OpenEmpty();

    protected SupportApp Open(IMongoDatabase opened, WordEmbeddings embeddings) =>
        database.Open(opened.DatabaseNamespace.DatabaseName, embeddings, "words");

    protected SupportApp Reopen(IMongoClient client) => database.Reopen(client: client);

    /// <summary>A customer no other test has talked to, for tests about conversations and memories.</summary>
    protected static Customer NewCustomer(string name) => new($"c-{Guid.NewGuid():N}", name);

    protected static string NewId() => Guid.NewGuid().ToString("N");

    protected static SupportConversation Open(SupportApp app, IChatClient model, Customer customer, string id) =>
        app.Agent(model, Refunds(app)).Open(customer, id);

    protected static RefundService Refunds(
        SupportApp app, TimeProvider? clock = null, Func<Refund, CancellationToken, Task>? pay = null) =>
        new(app.Shop, app.Checkpoints, clock, pay);

    /// <summary>Starts the app's feed, and returns when it sees every change that comes after.</summary>
    protected static async Task<RefundFeed> StartFeedAsync(SupportApp app)
    {
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Opened(string? customerId) => opened.TrySetResult();
        app.Feed.Changed += Opened;
        await app.Feed.StartAsync(CancellationToken.None);
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(20));
        app.Feed.Changed -= Opened;
        return app.Feed;
    }

    /// <summary>Runs a turn as the chat page does, and returns what the page would show about it.</summary>
    protected async Task<Activity> RecordAsync(IAsyncEnumerable<AgentResponseUpdate> turn)
    {
        using ActivityRecording recording = Recorder.Start();
        await foreach (AgentResponseUpdate update in turn)
        {
            recording.Add(update);
        }

        return recording.Activity;
    }

    protected static FunctionCallContent RefundCall(string callId, string orderNumber) => new(
        callId, "request_refund", new Dictionary<string, object?> { ["orderNumber"] = orderNumber, ["reason"] = "broken spokes" });

    /// <summary>Calls the tool the model is given, and returns what the model would read.</summary>
    protected async Task<string> SearchHelpAsync(string question)
    {
        ChatClientAgent agent = new(new ScriptedModel());
#pragma warning disable MAAI001 // For evaluation purposes only, like the rest of the context-provider plumbing.
        AIContext context = await App.Help.InvokingAsync(new AIContextProvider.InvokingContext(agent, null, new AIContext()));
#pragma warning restore MAAI001
        AIFunction search = Assert.IsAssignableFrom<AIFunction>(Assert.Single(context.Tools!));
        return (await search.InvokeAsync(new AIFunctionArguments { ["userQuestion"] = question }))!.ToString()!;
    }

    // Search indexes catch up with writes about a second later.
    protected static async Task<T> EventuallyAsync<T>(Func<Task<T>> read, Func<T, bool> done)
    {
        for (int attempt = 0; ; attempt++)
        {
            T value = await read();
            if (done(value) || attempt == 40)
            {
                Assert.True(done(value), "The expected result did not appear in time.");
                return value;
            }

            await Task.Delay(500);
        }
    }
}
