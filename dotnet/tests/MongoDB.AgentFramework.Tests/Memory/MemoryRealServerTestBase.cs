using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// A real database shared by the tests of a class (reset between tests; see <see cref="RealDatabase.ForTestAsync"/>), or
/// the test's own database when it is marked <see cref="FreshDatabaseAttribute"/>. In the shared mode the <c>memories</c>
/// collection is created once up front, so the class's baseline structure does not depend on which test runs first
/// (<see cref="PrepareAsync"/> stays valid there: it inserts and deletes a seed document). A test that creates, lists
/// and asserts, updates, waits for or drops a (vector) search index, or that needs the collection absent, must be marked
/// <see cref="FreshDatabaseAttribute"/>: the search helpers below create indexes, which are structural. Concrete classes
/// carry the <c>Integration</c> trait and their category themselves: <c>integration-memory</c> (provider tests) or
/// <c>integration-index-management</c> (index-manager tests).
/// </summary>
public abstract class MemoryRealServerTestBase : IAsyncLifetime
{
    protected const string CollectionName = "memories";

    /// <summary>Matches the three-dimensional vectors <see cref="RecordingEmbeddingGenerator"/> emits.</summary>
    protected const int Dimensions = 3;

    /// <summary>The provider's own default index name (<see cref="MongoDBMemoryProviderOptions.IndexName"/>).</summary>
    protected static readonly string IndexName = new MongoDBMemoryProviderOptions().IndexName;

    /// <summary>The index name the index manager tests use.</summary>
    protected const string FacadeIndex = "facade_vector";

    private static readonly TimeSpan PollDeadline = TimeSpan.FromSeconds(30);

    protected RealDatabase Db { get; private set; } = null!;

    protected IMongoCollection<BsonDocument> Collection => Db.Collection(CollectionName);

    // The only (and so the last) state-leaving step: ForSharedTestAsync honours [FreshDatabase], ensures the collection
    // when shared, and releases the view itself if that fails.
    public async ValueTask InitializeAsync() => Db = await RealDatabase.ForSharedTestAsync(GetType(), CollectionName);

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (Db is not null)
        {
            await Db.DisposeAsync();
        }
    }

    // Fixed scopes unless the options say whose memories these are: most tests are not about that.
    // Internal: RecordingEmbeddingGenerator is internal, so this cannot be protected on a public class.
    internal MongoDBMemoryProvider CreateProvider(
        IMongoCollection<BsonDocument>? collection = null,
        RecordingEmbeddingGenerator? embeddings = null,
        MongoDBMemoryScope? scope = null,
        MongoDBMemoryProviderOptions? options = null,
        TimeProvider? clock = null,
        ILogger<MongoDBMemoryProvider>? logger = null)
    {
        options ??= new MongoDBMemoryProviderOptions { NumCandidates = 10 };
        if (options.ApplicationId is null)
        {
            options.StateFactory ??=
                _ => new MongoDBMemoryProvider.State(scope ?? new MongoDBMemoryScope("app", userId: "u"));
        }

        var provider = new MongoDBMemoryProvider(
            collection ?? Collection,
            embeddings ?? new RecordingEmbeddingGenerator(),
            Dimensions,
            options,
            logger);
        if (clock is not null)
        {
            provider.TimeProvider = clock;
        }

        return provider;
    }

    /// <summary>
    /// Creates the vector index through the provider and waits until it is queryable. The collection must already
    /// exist: Atlas Local cannot create a search index on a missing collection.
    /// </summary>
    protected static Task EnsureQueryableIndexAsync(MongoDBMemoryProvider provider) =>
        provider.EnsureVectorSearchIndexAsync(waitUntilReady: true, timeout: TimeSpan.FromMinutes(2));

    /// <summary>
    /// Polls the real collection's search-index listing until <paramref name="name"/> is LISTED. It does not wait for the
    /// index to be queryable; <see cref="EnsureQueryableIndexAsync"/> is the readiness gate.
    /// </summary>
    protected async Task WaitForIndexListedAsync(string name)
    {
        DateTime deadline = DateTime.UtcNow + PollDeadline;
        while (true)
        {
            List<BsonDocument> indexes = await (await Collection.SearchIndexes.ListAsync()).ToListAsync();
            if (indexes.Any(index => index.GetValue("name", BsonNull.Value) == name))
            {
                return;
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException(
                    $"Search index '{name}' did not appear in '{CollectionName}' within {PollDeadline.TotalSeconds:0} s.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    /// <summary>
    /// Atlas Local cannot create a search index on a missing collection: insert and delete a seed document. In the shared
    /// mode the collection already exists and this is a harmless insert and delete; the shared baseline never has an index.
    /// </summary>
    protected async Task PrepareAsync()
    {
        await Collection.InsertOneAsync(new BsonDocument("seed", 1));
        await Collection.DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);
    }

    protected async Task<List<BsonDocument>> ListRealIndexesAsync() =>
        await (await Collection.SearchIndexes.ListAsync()).ToListAsync();

    /// <summary>Creates a vectorSearch index directly through the driver and waits until it is LISTED.</summary>
    protected async Task CreateRealIndexAsync(
        string name = FacadeIndex, int dimensions = 3, params string[] filterFieldPaths)
    {
        var fields = new BsonArray
        {
            new BsonDocument
            {
                { "type", "vector" },
                { "path", "embedding" },
                { "numDimensions", dimensions },
                { "similarity", "cosine" },
            },
        };
        fields.AddRange(filterFieldPaths.Select(path => new BsonDocument { { "type", "filter" }, { "path", path } }));
        await Collection.SearchIndexes.CreateOneAsync(
            new CreateSearchIndexModel(name, SearchIndexType.VectorSearch, new BsonDocument("fields", fields)));
        await WaitForIndexListedAsync(name);
    }

    /// <summary>Polls the real listing until <paramref name="name"/> is queryable (bounded).</summary>
    protected async Task WaitQueryableAsync(string name)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromMinutes(2);
        while (true)
        {
            BsonDocument? index = (await ListRealIndexesAsync()).FirstOrDefault(i => i["name"] == name);
            if (index is not null && index.GetValue("queryable", false).ToBoolean())
            {
                return;
            }

            Assert.True(DateTime.UtcNow < deadline, $"Index '{name}' was not queryable within 2 minutes.");
            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    /// <summary>
    /// Exact search, retried until it returns at least <paramref name="expected"/> results or 30 s pass. Observed on
    /// Atlas Local: an exact search straight after <c>waitUntilReady</c> and a store returns nothing, because the
    /// vector index catches up asynchronously (measured over 4 runs: the first search that finds a fresh store took 5-6 polls, about 1.0-1.3 s; once caught up, a search succeeds on the first poll). Use after every store. <c>&gt;=</c> lets "more than expected"
    /// pass the poll, so callers assert the exact count afterwards. It cannot express "nothing": use
    /// <see cref="AssertSearchEmptyAsync(MongoDBMemoryProvider, string, MongoDBMemoryScope, MongoDBMemoryScope, string)"/>.
    /// </summary>
    protected static async Task<IReadOnlyList<MongoDBMemorySearchResult>> SearchUntilAsync(
        MongoDBMemoryProvider provider,
        string query,
        MongoDBMemoryScope scope,
        int expected = 1,
        int maxResults = 5)
    {
        DateTime start = DateTime.UtcNow;
        DateTime deadline = start + PollDeadline;
        int attempts = 0;
        while (true)
        {
            attempts++;
            IReadOnlyList<MongoDBMemorySearchResult> results =
                await provider.SearchAsync(query, scope, maxResults, exact: true);
            if (results.Count >= expected || DateTime.UtcNow >= deadline)
            {
                return results;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    /// <summary>
    /// Asserts a search returns nothing, after proving the index has caught up. Searches are asynchronous, so a bare
    /// search right after a store can be empty only because the index is behind. This first polls until a search for a
    /// known control document (stored under <paramref name="controlScope"/>, matching <paramref name="controlQuery"/>)
    /// returns it, then asserts the target search is empty. Use when something has been stored; the control must have
    /// been stored after (or with) everything the target could wrongly match. For a collection with no documents use
    /// <see cref="AssertSearchEmptyAsync(MongoDBMemoryProvider, string, MongoDBMemoryScope)"/>.
    /// </summary>
    protected async Task AssertSearchEmptyAsync(
        MongoDBMemoryProvider provider,
        string query,
        MongoDBMemoryScope scope,
        MongoDBMemoryScope controlScope,
        string controlQuery)
    {
        IReadOnlyList<MongoDBMemorySearchResult> control = await SearchUntilAsync(provider, controlQuery, controlScope);
        Assert.NotEmpty(control);
        Assert.Empty(await provider.SearchAsync(query, scope, maxResults: 5, exact: true));
    }

    /// <summary>
    /// Asserts a search returns nothing on a collection that holds no documents (the index is queryable, so the
    /// empty result is genuine, with nothing to wait for). Fails if the collection is not empty; then use the control
    /// overload.
    /// </summary>
    protected async Task AssertSearchEmptyAsync(MongoDBMemoryProvider provider, string query, MongoDBMemoryScope scope)
    {
        Assert.Empty(await AllDocumentsAsync());
        Assert.Empty(await provider.SearchAsync(query, scope, maxResults: 5, exact: true));
    }

    protected async Task<List<BsonDocument>> AllDocumentsAsync() => await Db.DocumentsAsync(CollectionName);
}
