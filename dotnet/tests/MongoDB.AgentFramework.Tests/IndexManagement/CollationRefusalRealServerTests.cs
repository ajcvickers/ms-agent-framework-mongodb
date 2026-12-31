using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.AgentFramework.Tests.Persistence;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.IndexManagement;

/// <summary>
/// A collection with a collation can take one user's name for another's (R-121), so the stores do not use one: not to
/// set it up, not to validate it, and not at the first use of one that was set up by an earlier build.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
[FreshDatabase("Its tests create collections with collations.")]
public sealed class CollationRefusalRealServerTests : IAsyncLifetime
{
    private const string Name = "collated";

    private static readonly MongoDBSessionIdentity Identity = new("conversation", "user");
    private static readonly MongoDBIndexSetupOptions NoWait = new() { WaitUntilReady = false };

    private static readonly Collation IgnoringCase = new("en", strength: CollationStrength.Secondary);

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
    [InlineData("history")]
    [InlineData("session")]
    [InlineData("checkpoint")]
    [InlineData("memory")]
    public async Task ACollectionThatIgnoresCaseIsNotUsed(string component)
    {
        await CreateAsync(IgnoringCase);

        await RefusesAsync(() => Component(component).Setup.EnsureIndexesAsync(NoWait, Token));
        // Nothing was changed: not even an index was created.
        Assert.Equal(["_id_"], await IndexNamesAsync());

        // As an earlier build set it up.
        await CopyIndexesOfAsync(component);
        await RefusesAsync(() => Component(component).Setup.ValidateIndexesAsync(Token));
        (_, Func<Task> read, Func<Task> write) = Component(component);
        await RefusesAsync(read);
        await RefusesAsync(write);
        Assert.Empty(await Db.DocumentsAsync(Name));
    }

    // What makes each of them unsafe, on the server itself: the second name finds the first one's document.
    [Theory]
    [InlineData("strength 3", "alice", "ali\u200Bce")]
    [InlineData("numeric ordering", "1", "01")]
    [InlineData("strength 5", "\u00E9", "e\u0301")]
    public async Task ACollationThatHeedsCaseIsRefusedTooBecauseItAlsoTakesOneNameForAnother(
        string kind, string user, string other)
    {
        await CreateAsync(kind switch
        {
            "strength 3" => new Collation("en"),
            "numeric ordering" => new Collation("en", numericOrdering: true),
            _ => new Collation("en", strength: CollationStrength.Identical),
        });
        await Db.Collection(Name).InsertOneAsync(new BsonDocument("user_id", user), cancellationToken: Token);
        Assert.Equal(1, await Db.Collection(Name).CountDocumentsAsync(
            new BsonDocument("user_id", other), cancellationToken: Token));

        await RefusesAsync(() => Component("history").Setup.EnsureIndexesAsync(NoWait, Token));
    }

    [Fact]
    public async Task TheSimpleCollationIsNone()
    {
        await CreateAsync(Collation.Simple);
        (IMongoDBIndexSetup setup, Func<Task> read, Func<Task> write) = Component("history");

        await setup.EnsureIndexesAsync(NoWait, Token);
        await setup.ValidateIndexesAsync(Token);
        await write();
        await read();
    }

    // Only the collection's own collation matters: a query uses an index of another one only when it asks for it.
    [Fact]
    public async Task AnIndexOfTheApplicationsOwnMayHaveACollation()
    {
        (IMongoDBIndexSetup setup, Func<Task> read, _) = Component("history");
        await setup.EnsureIndexesAsync(NoWait, Token);
        await Db.Collection(Name).Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                new BsonDocument("role", 1), new CreateIndexOptions { Name = "theirs", Collation = IgnoringCase }),
            cancellationToken: Token);

        await setup.ValidateIndexesAsync(Token);
        await read();
        await Component("history").Read();
    }

    private Task CreateAsync(Collation collation) =>
        Db.Database.CreateCollectionAsync(Name, new CreateCollectionOptions { Collation = collation }, Token);

    // Sets the component up elsewhere, and copies the indexes to the collated collection.
    private async Task CopyIndexesOfAsync(string component)
    {
        await Component(component, "plain").Setup.EnsureIndexesAsync(NoWait, Token);
        List<BsonDocument> indexes =
            await (await Db.Collection("plain").Indexes.ListAsync(Token)).ToListAsync(Token);
        await Db.Database.RunCommandAsync<BsonDocument>(
            new BsonDocument
            {
                { "createIndexes", Name },
                { "indexes", new BsonArray(indexes.Where(static index => index["name"] != "_id_")) },
            },
            cancellationToken: Token);
    }

    private (IMongoDBIndexSetup Setup, Func<Task> Read, Func<Task> Write) Component(string component, string name = Name)
    {
        switch (component)
        {
            case "history":
                var history = new MongoDBChatHistoryProvider(Db.Database, new MongoDBChatHistoryProviderOptions
                {
                    CollectionName = name,
                    ApplicationId = "app",
                    AgentId = "agent",
                });
                return (history,
                    () => history.GetMessagesAsync(Identity, Token),
                    () => history.SaveMessagesAsync(Identity, [new(ChatRole.User, "hello")], Token));
            case "session":
                var sessions = new MongoDBAgentSessionStore(Db.Database, new MongoDBAgentSessionStoreOptions
                {
                    CollectionName = name,
                    ApplicationId = "app",
                    AgentId = "agent",
                });
                return (sessions,
                    () => sessions.ListAsync("user", cancellationToken: Token),
                    () => sessions.SetAsync(Identity, new Persistence.TestSession(), new FakeSessionAgent(), cancellationToken: Token));
            case "checkpoint":
                var checkpoints = new MongoDBCheckpointStore(
                    Db.Database, new MongoDBCheckpointStoreOptions { CollectionName = name, WorkflowId = "workflow" });
                return (checkpoints,
                    async () => await checkpoints.RetrieveIndexAsync("run"),
                    async () => await checkpoints.CreateCheckpointAsync("run", JsonSerializer.SerializeToElement("value")));
            default:
                var memory = new MongoDBMemoryProvider(
                    Db.Database,
                    new RecordingEmbeddingGenerator(),
                    new MongoDBMemoryProviderOptions { CollectionName = name, ApplicationId = "app", VectorDimensions = 3 });
                var scope = new MongoDBMemoryScope { ApplicationId = "app", UserId = "user" };
                return (memory,
                    () => memory.ListAsync(scope, cancellationToken: Token),
                    () => memory.StoreAsync([new(ChatRole.User, "hello")], scope, Token));
        }
    }

    private async Task<List<string>> IndexNamesAsync() =>
        (await (await Db.Collection(Name).Indexes.ListAsync(Token)).ToListAsync(Token))
            .ConvertAll(static index => index["name"].AsString);

    private static async Task RefusesAsync(Func<Task> operation)
    {
        MongoDBConfigurationException refused = await Assert.ThrowsAsync<MongoDBConfigurationException>(operation);
        Assert.Contains(Name, refused.Message, StringComparison.Ordinal);
        Assert.Contains("collation", refused.Message, StringComparison.Ordinal);
    }
}
