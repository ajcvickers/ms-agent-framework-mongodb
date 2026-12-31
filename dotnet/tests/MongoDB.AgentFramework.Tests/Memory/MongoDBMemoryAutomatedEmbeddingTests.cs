#pragma warning disable MAAI001 // InvokingContext is experimental.
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>Memory over an index that embeds the text itself, with <see cref="VoyageStandIn"/> for the paid service.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-auto-embed")]
[FreshDatabase("Its tests create and wait for search indexes.")]
public sealed class MongoDBMemoryAutomatedEmbeddingTests : IAsyncLifetime
{
    // An index over documents that are already there can take a minute more to be reported ready than it takes to build.
    private const int Timeout = 180_000;
    private const string Model = "voyage-4";

    private static readonly MongoDBMemoryScope Ann = new() { ApplicationId = "app", UserId = "ann" };
    private static readonly MongoDBMemoryScope Bob = new() { ApplicationId = "app", UserId = "bob" };

    private RealDatabase Db { get; set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await TestServerVersion.SkipWithoutAutomatedEmbeddingAsync();
        Db = await RealDatabase.ForSharedTestAsync(GetType());
    }

    public async ValueTask DisposeAsync()
    {
        if (Db is not null)
        {
            await Db.DisposeAsync();
        }
    }

    [Theory(Timeout = Timeout)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMemoryIsFoundWithoutAnEmbeddingGenerator(bool exact)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        MongoDBMemoryProvider memory = Provider(o => o.AutoEmbedModel = Model);
        await memory.EnsureIndexesAsync(cancellationToken: token);
        await memory.EnsureIndexesAsync(cancellationToken: token);
        await memory.ValidateIndexesAsync(token);

        await memory.StoreAsync([User("I prefer email over phone calls"), User("My lamp is broken")], Ann, token);
        await memory.StoreAsync([User("I prefer email as well")], Bob, token);

        IReadOnlyList<MongoDBMemorySearchResult> found = await SearchAsync(memory, "which email do I prefer", Ann, 2, exact);
        Assert.Equal("I prefer email over phone calls", found[0].Message.Text);
        Assert.Equal("My lamp is broken", found[1].Message.Text);
        Assert.True(found[0].Score > found[1].Score);
        List<BsonDocument> stored = await Db.DocumentsAsync("memories");
        Assert.Equal(3, stored.Count);
        Assert.All(stored, static document => Assert.False(document.Contains("content_embedding")));
    }

    [Fact(Timeout = Timeout)]
    public async Task ARunRecallsWhatWasSaidInOtherConversations()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        MongoDBMemoryProvider memory = Provider(static o =>
        {
            o.ApplicationId = null;
            o.StateFactory = static _ => new MongoDBMemoryProvider.State(Ann.WithSession("current"), Ann);
            o.AutoEmbedModel = Model;
        });
        await memory.EnsureIndexesAsync(cancellationToken: token);
        await memory.StoreAsync([User("I prefer email")], Ann.WithSession("earlier"), token);
        await memory.StoreAsync([User("I prefer email today")], Ann.WithSession("current"), token);
        await SearchAsync(memory, "email", Ann, 2, exact: true);

        AIContext context = await memory.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(), null, new AIContext { Messages = [User("which email do I prefer")] }),
            token);

        string recalled = context.Messages!.Last().Text;
        Assert.Contains("I prefer email", recalled, StringComparison.Ordinal);
        Assert.DoesNotContain("today", recalled, StringComparison.Ordinal);
    }

    [Fact(Timeout = Timeout)]
    public async Task MemoriesStoredWithAGeneratorAreFoundOnceSetupReturns()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var before = new MongoDBMemoryProvider(Db.Collection("memories"), new RecordingEmbeddingGenerator(), Options(static _ => { }));
        ChatMessage[] messages = [.. Enumerable.Range(0, 50).Select(static number => User($"I ordered bike number{number}"))];
        await before.StoreAsync(messages, Ann, token);
        MongoDBMemoryProvider memory = Provider(static o =>
        {
            o.AutoEmbedModel = Model;
            o.VectorIndexName = "embedded_by_mongodb";
        });

        await memory.EnsureIndexesAsync(cancellationToken: token);

        // At once, and all of them: while the index is being built a search finds only what is embedded so far.
        Assert.Equal(50, (await memory.SearchAsync("bike", Ann, maxResults: 100, exact: true, token)).Count);
    }

    [Fact(Timeout = Timeout)]
    public async Task AModelTheServerDoesNotHaveIsNamed()
    {
        MongoDBMemoryProvider memory = Provider(static o => o.AutoEmbedModel = "no-such-model");

        MongoDBCapabilityException refused = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => memory.EnsureIndexesAsync(cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("no-such-model", refused.Message, StringComparison.Ordinal);
        Assert.IsType<MongoCommandException>(refused.InnerException);
    }

    private static ChatMessage User(string text) => new(ChatRole.User, text);

    private static MongoDBMemoryProviderOptions Options(Action<MongoDBMemoryProviderOptions> configure)
    {
        var options = new MongoDBMemoryProviderOptions { ApplicationId = "app", CollectionName = "memories" };
        configure(options);
        return options;
    }

    private MongoDBMemoryProvider Provider(Action<MongoDBMemoryProviderOptions> configure) =>
        new(Db.Database, embeddingGenerator: null, Options(configure));

    // The index follows a write after a moment.
    private static async Task<IReadOnlyList<MongoDBMemorySearchResult>> SearchAsync(
        MongoDBMemoryProvider memory, string query, MongoDBMemoryScope scope, int expected, bool exact)
    {
        while (true)
        {
            IReadOnlyList<MongoDBMemorySearchResult> results = await memory.SearchAsync(
                query, scope, maxResults: 10, exact, TestContext.Current.CancellationToken);
            if (results.Count >= expected)
            {
                Assert.Equal(expected, results.Count);
                return results;
            }

            await Task.Delay(250, TestContext.Current.CancellationToken);
        }
    }
}
