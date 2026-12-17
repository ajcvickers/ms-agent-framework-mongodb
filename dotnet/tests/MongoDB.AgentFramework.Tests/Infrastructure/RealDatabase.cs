using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// A database on the shared Atlas Local container for one test. <see cref="CreateAsync"/> gives the test its own
/// uniquely named database, always dropped, and the client disposed, in <see cref="DisposeAsync"/>.
/// <see cref="ForTestAsync"/> gives a view over the database the tests of a class share (see
/// <see cref="ClassDatabases"/>), unless the test or its class is marked <see cref="FreshDatabaseAttribute"/>.
/// </summary>
public sealed class RealDatabase : IAsyncDisposable
{
    private const int NamespaceExists = 48;

    private readonly ClassDatabase? _shared;
    private int _disposed;

    // Internal so RealDatabaseTests can wrap a real client whose server is unreachable (to make the drop fail).
    internal RealDatabase(MongoClient client, string name)
    {
        Client = client;
        Name = name;
        Database = client.GetDatabase(name);
    }

    private RealDatabase(ClassDatabase shared)
    {
        _shared = shared;
        Client = shared.Client;
        Name = shared.Name;
        Database = shared.Database;
    }

    public MongoClient Client { get; }

    public string Name { get; }

    public IMongoDatabase Database { get; }

    /// <summary>
    /// True for a view over a class's shared database (<see cref="ForTestAsync"/>): disposing it neither drops the
    /// database nor disposes the client.
    /// </summary>
    public bool IsShared => _shared is not null;

    /// <summary>A database of the test's own, dropped (and its client disposed) in <see cref="DisposeAsync"/>.</summary>
    public static async Task<RealDatabase> CreateAsync(string testName)
    {
        await AtlasLocalFixture.EnsureStartedAsync();
        return new RealDatabase(new MongoClient(MongoTestEnvironment.Uri), MongoTestEnvironment.CreateDatabaseName(testName));
    }

    /// <summary>
    /// The database for the running test of <paramref name="testClass"/>. When the test method, the class or one of its
    /// base classes is marked <see cref="FreshDatabaseAttribute"/>, the test's own database (<see cref="CreateAsync"/>).
    /// Otherwise a view over the class's shared database (the same <see cref="Name"/>, <see cref="Client"/> and
    /// <see cref="Database"/> for every test of the class), already reset: every collection is empty, and the
    /// collections, views, indexes and search indexes the class's earlier tests created are still there. Disposing the
    /// view fails the test if it changed that structure; so does the next test's call when the view was never disposed
    /// (xUnit skips <c>DisposeAsync</c> when <c>InitializeAsync</c> throws), naming the view's test. One test may hold one
    /// view per class at a time: a second call while the first view is open throws.
    /// </summary>
    public static Task<RealDatabase> ForTestAsync(Type testClass) => ForTestNamedAsync(testClass, testName: null);

    /// <summary>
    /// The usual first step of a test class's <c>InitializeAsync</c>: <see cref="ForTestAsync"/> (so
    /// <see cref="FreshDatabaseAttribute"/> is still honoured), then <see cref="EnsureCollectionAsync"/> for each of
    /// <paramref name="collections"/> when the database is shared (a fresh database is left as the test expects it:
    /// without them). If ensuring fails, the view is disposed (a failure of that dispose is swallowed so it can't mask
    /// the original) and the original exception is rethrown, because xUnit skips <c>DisposeAsync</c> when
    /// <c>InitializeAsync</c> throws. Call it as the LAST step of <c>InitializeAsync</c> that can leave state behind.
    /// <para>
    /// About the baseline: nothing enforces what a class's shared structure is. It is whatever the class's first shared
    /// test leaves, and later tests are compared with it. Ensuring the class's standard collections here keeps a test that
    /// merely inserts from defining it by accident, but a test that creates or drops collections, indexes, views or
    /// search indexes must be marked <see cref="FreshDatabaseAttribute"/>, and each converted class should be run with
    /// <c>AF_TEST_ORDER=reverse</c> and <c>shuffle:&lt;seed&gt;</c> to expose an unmarked one.
    /// </para>
    /// </summary>
    public static async Task<RealDatabase> ForSharedTestAsync(Type testClass, params string[] collections)
    {
        RealDatabase db = await ForTestAsync(testClass);
        if (!db.IsShared)
        {
            return db;
        }

        try
        {
            foreach (string collection in collections)
            {
                await db.EnsureCollectionAsync(collection);
            }
        }
        catch
        {
            try
            {
                await db.DisposeAsync();
            }
            catch
            {
                // Never mask the failure being reported.
            }

            throw;
        }

        return db;
    }

    /// <summary>
    /// <see cref="ForTestAsync"/> with the name the view is recorded under (by default the running test's display name),
    /// so a test can stand in for another test of the class.
    /// </summary>
    internal static async Task<RealDatabase> ForTestNamedAsync(Type testClass, string? testName)
    {
        if (testClass is null)
        {
            throw new ArgumentNullException(nameof(testClass));
        }

        if (FreshDatabaseAttribute.AppliesTo(testClass))
        {
            return await CreateAsync(testClass.Name);
        }

        string name = testName ?? TestContext.Current.Test?.TestDisplayName ?? $"a test of {testClass.Name}";
        ClassDatabase shared = await ClassDatabases.GetAsync(testClass);
        var view = new RealDatabase(shared);
        await shared.OpenAsync(view, name);
        return view;
    }

    public IMongoCollection<BsonDocument> Collection(string name = "records") =>
        Database.GetCollection<BsonDocument>(name);

    public Task<List<BsonDocument>> DocumentsAsync(string name = "records") =>
        Collection(name).Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();

    /// <summary>
    /// Creates the collection unless it exists (a plain <c>createCollection</c> fails with NamespaceExists the second
    /// time, as it would in a shared database's later tests).
    /// </summary>
    public async Task EnsureCollectionAsync(string name)
    {
        try
        {
            await Database.CreateCollectionAsync(name);
        }
        catch (MongoCommandException exception) when (exception.Code == NamespaceExists)
        {
        }
    }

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

    /// <summary>
    /// The test's own database: dropped, and the client disposed. A shared view: the database and client stay; the
    /// structure check runs once (a second dispose does nothing) and throws, naming the test, if the test changed the
    /// shared structure.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_shared is not null)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                await _shared.CloseAsync(this);
            }

            return;
        }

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
