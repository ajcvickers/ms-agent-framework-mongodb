using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// One uniquely named database on the shared Atlas Local container for one test. xUnit creates a new test-class
/// instance per test, so a class that creates a <see cref="RealDatabase"/> in <c>InitializeAsync</c> gets a fresh
/// database for every test. Always dropped, and the client disposed, in <see cref="DisposeAsync"/>.
/// </summary>
public sealed class RealDatabase : IAsyncDisposable
{
    // Internal so RealDatabaseTests can wrap a real client whose server is unreachable (to make the drop fail).
    internal RealDatabase(MongoClient client, string name)
    {
        Client = client;
        Name = name;
        Database = client.GetDatabase(name);
    }

    public MongoClient Client { get; }

    public string Name { get; }

    public IMongoDatabase Database { get; }

    public static async Task<RealDatabase> CreateAsync(string testName)
    {
        await AtlasLocalFixture.EnsureStartedAsync();
        return new RealDatabase(new MongoClient(MongoTestEnvironment.Uri), MongoTestEnvironment.CreateDatabaseName(testName));
    }

    public IMongoCollection<BsonDocument> Collection(string name = "records") =>
        Database.GetCollection<BsonDocument>(name);

    public Task<List<BsonDocument>> DocumentsAsync(string name = "records") =>
        Collection(name).Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();

    /// <summary>
    /// Drops the index named <c>replacement.Options.Name</c> and creates <paramref name="replacement"/> under the same
    /// name on the real collection.
    /// </summary>
    public async Task ReplaceIndexAsync(string collectionName, CreateIndexModel<BsonDocument> replacement)
    {
        IMongoCollection<BsonDocument> collection = Collection(collectionName);
        await collection.Indexes.DropOneAsync(replacement.Options.Name);
        await collection.Indexes.CreateOneAsync(replacement);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Client.DropDatabaseAsync(Name);
        }
        finally
        {
            Client.Dispose();
        }
    }
}
