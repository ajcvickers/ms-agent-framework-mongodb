using BehindTheScenes;
using CustomerSupport.Stores;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;

namespace CustomerSupport.Tests;

/// <summary>One initialized database for the tests of a class: building search indexes takes most of a test's time.</summary>
public sealed class SupportDatabase(AtlasLocal atlas) : IAsyncLifetime
{
    private readonly string _name = $"support_{Guid.NewGuid():N}";

    public MongoSupportStore Store { get; private set; } = null!;

    public ActivityRecorder Recorder => atlas.Recorder;

    public async ValueTask InitializeAsync()
    {
        Store = Reopen();
        await Store.InitializeAsync();
    }

    /// <summary>Opens the store as a restarted process would: only the database is shared with earlier instances.</summary>
    public MongoSupportStore Reopen(WordEmbeddings? embeddings = null, string model = "words") =>
        atlas.OpenStore(_name, embeddings ?? new WordEmbeddings(), model);

    /// <summary>The collection itself, as someone with a database tool sees it.</summary>
    public IMongoCollection<BsonDocument> Collection(string name) => atlas.Client.GetDatabase(_name).GetCollection<BsonDocument>(name);

    public Task ClearRefundsAsync() =>
        atlas.Client.GetDatabase(_name).GetCollection<BsonDocument>("refunds").DeleteManyAsync(new BsonDocument());

    public async ValueTask DisposeAsync()
    {
        await atlas.Client.DropDatabaseAsync(_name);
    }
}

/// <summary>What the app promises, on a real server. The classes run in parallel; the tests in a class share a database.</summary>
public abstract class SupportStoreTest(SupportDatabase database) : IClassFixture<SupportDatabase>, IAsyncLifetime
{
    protected static readonly Customer Ines = DemoData.Customers[0];
    protected static readonly Customer Tomasz = DemoData.Customers[1];

    protected MongoSupportStore Store => database.Store;

    protected ActivityRecorder Recorder => database.Recorder;

    public async ValueTask InitializeAsync() => await database.ClearRefundsAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    protected IMongoCollection<BsonDocument> Collection(string name) => database.Collection(name);

    protected MongoSupportStore Reopen(WordEmbeddings? embeddings = null, string model = "words") => database.Reopen(embeddings, model);

    /// <summary>A customer no other test has talked to, for tests about conversations and memories.</summary>
    protected static Customer NewCustomer(string name) => new($"c-{Guid.NewGuid():N}", name);

    protected static SupportConversation Open(ISupportStore store, IChatClient model, Customer customer, string id) =>
        new(model, store, new RefundService(store), customer, id);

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
        AIContext context = await Store.Help.InvokingAsync(new AIContextProvider.InvokingContext(agent, null, new AIContext()));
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
