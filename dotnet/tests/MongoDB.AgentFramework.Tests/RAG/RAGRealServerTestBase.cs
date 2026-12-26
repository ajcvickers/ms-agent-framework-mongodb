using Microsoft.Extensions.Logging;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// A real database shared by the tests of a class (reset between tests; see <see cref="RealDatabase.ForSharedTestAsync"/>),
/// or the test's own database when it is marked <see cref="FreshDatabaseAttribute"/>. In the shared mode the
/// <c>rag_chunks</c> collection is created once up front and the shared baseline never has a search index: a test that
/// provisions, creates, lists and asserts, validates, waits for or drops a vector, search or hybrid index, or that
/// needs an index-free collection to stay index-free, must be marked <see cref="FreshDatabaseAttribute"/> (so must a
/// class built around such tests). Concrete classes carry the <c>Integration</c> trait and their <c>integration-rag*</c>
/// category themselves.
/// </summary>
/// <remarks>
/// Order matters on Atlas Local: seed documents with <see cref="SeedAsync"/> BEFORE <see cref="ProvisionAsync"/>, so
/// they are searchable as soon as the index is queryable. A search while an index is PENDING errors on Atlas Local 8.3.2 and returns nothing on 9.0.9, and a search
/// against a missing index or collection returns nothing without an error (so an empty result alone proves little:
/// see <see cref="RAGSearchHelpers.EmptyProofAsync"/>).
/// </remarks>
public abstract class RAGRealServerTestBase : IAsyncLifetime
{
    protected const string CollectionName = "rag_chunks";

    /// <summary>Matches the three-dimensional vectors <see cref="RecordingEmbeddingGenerator"/> emits.</summary>
    protected const int Dimensions = 3;

    /// <summary>Upper bound for <see cref="ProvisionAsync"/>'s wait for an index to become queryable.</summary>
    private static readonly TimeSpan IndexReadyTimeout = TimeSpan.FromMinutes(2);

    private readonly List<MongoClient> _recordingClients = [];

    protected RealDatabase Db { get; private set; } = null!;

    protected IMongoCollection<BsonDocument> Collection => Db.Collection(CollectionName);

    // ForSharedTestAsync honours [FreshDatabase] and ensures the collection when the database is shared. A fresh database
    // is left without it, but every RAG test has always started with the collection created explicitly (so index
    // creation never races implicit collection creation), so it is created here too. Both are the last state-leaving
    // step; the view is released here if the fresh create fails (xUnit skips DisposeAsync when InitializeAsync throws).
    public async ValueTask InitializeAsync()
    {
        RealDatabase db = await RealDatabase.ForSharedTestAsync(GetType(), CollectionName);
        if (!db.IsShared)
        {
            try
            {
                await db.Database.CreateCollectionAsync(CollectionName);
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
        }

        Db = db;
    }

    // Db is null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    // The recording clients are this class's own and go first, in a finally; the shared view's dispose runs the drift
    // check and may throw, so it goes last.
    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (MongoClient client in _recordingClients)
            {
                client.Dispose();
            }
        }
        finally
        {
            if (Db is not null)
            {
                await Db.DisposeAsync();
            }
        }
    }

    private protected static MongoDBVectorSearchIndexDefinition VectorDefinition(
        string name = "agent_framework_rag_vector",
        params string[] filterFieldPaths) =>
        new(name, "embedding", vectorDimensions: Dimensions, similarity: "cosine", filterFieldPaths: filterFieldPaths.Length == 0 ? ["tenant_id"] : filterFieldPaths);

    private protected static MongoDBSearchIndexDefinition SearchDefinition(
        string name = "agent_framework_rag_search",
        MongoDBSearchFilter? mandatoryFilter = null) =>
        new(name, ["text"], mandatoryFilter ?? MongoDBSearchFilter.Equal("tenant_id", "tenant-a"));

    /// <summary>
    /// Inserts chunk documents (<c>_id</c>, <c>text</c>, <c>embedding</c>, <c>tenant_id</c> and optionally
    /// <c>source</c>). Call before <see cref="ProvisionAsync"/>.
    /// </summary>
    protected Task SeedAsync(params BsonDocument[] chunks) => Collection.InsertManyAsync(chunks);

    /// <summary>
    /// Creates the requested index or indexes through <see cref="MongoDBRetrieverIndexManager"/> with the default
    /// definitions and waits until each is queryable. Seed first.
    /// </summary>
    protected Task ProvisionAsync(bool vector, bool search, IMongoCollection<BsonDocument>? collection = null) =>
        ProvisionAsync(
            vector ? VectorDefinition() : null,
            search ? SearchDefinition() : null,
            collection);

    /// <summary>
    /// Like <see cref="ProvisionAsync(bool, bool, IMongoCollection{BsonDocument})"/> with explicit definitions (other
    /// index names, text fields or filter fields); a null definition creates no index of that kind.
    /// </summary>
    private protected async Task ProvisionAsync(
        MongoDBVectorSearchIndexDefinition? vectorDefinition,
        MongoDBSearchIndexDefinition? searchDefinition,
        IMongoCollection<BsonDocument>? collection = null)
    {
        bool vector = vectorDefinition is not null;
        bool search = searchDefinition is not null;
        Assert.True(vector || search, "Provision at least one index.");
        var indexManager = new MongoDBRetrieverIndexManager(collection ?? Collection, vectorDefinition, searchDefinition);

        if (vector && search)
        {
            await indexManager.EnsureHybridAsync();
        }
        else if (vector)
        {
            await indexManager.EnsureVectorSearchIndexAsync();
        }
        else
        {
            await indexManager.EnsureSearchIndexAsync();
        }

        if (vector)
        {
            await indexManager.WaitUntilVectorSearchIndexReadyAsync(IndexReadyTimeout);
        }

        if (search)
        {
            await indexManager.WaitUntilSearchIndexReadyAsync(IndexReadyTimeout);
        }
    }

    /// <summary>A full-text provider, which needs no embedding generator.</summary>
    internal MongoDBRetriever CreateFullTextProvider(
        MongoDBRetrieverOptions? options = null,
        IMongoCollection<BsonDocument>? collection = null) =>
        new(
            collection ?? Collection,
            embeddingGenerator: null,
            options ?? new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.FullText });

    // Internal: RecordingEmbeddingGenerator is internal, so this cannot be protected on a public class.
    internal MongoDBRetriever CreateProvider(
        MongoDBRetrieverOptions? options = null,
        RecordingEmbeddingGenerator? embeddings = null,
        IMongoCollection<BsonDocument>? collection = null,
        TimeProvider? clock = null,
        ILogger<MongoDBRetriever>? logger = null)
    {
        var provider = new MongoDBRetriever(
            collection ?? Collection,
            embeddings ?? new RecordingEmbeddingGenerator(),
            options ?? new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.VectorEnn },
            logger);
        if (clock is not null)
        {
            provider.TimeProvider = clock;
        }

        return provider;
    }

    /// <summary>
    /// The same collection through a client that records every command to <paramref name="recorder"/> (limited to this
    /// test's database), for pipeline-shape assertions on the wire; read them with
    /// <see cref="RAGSearchHelpers.AggregateStages"/>. The client is disposed with the test.
    /// </summary>
    internal Task<IMongoCollection<BsonDocument>> RecordedCollectionAsync(CommandRecorder recorder)
    {
        recorder.DatabaseName = Db.Name;
        MongoClient client = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        _recordingClients.Add(client);
        return Task.FromResult(client.GetDatabase(Db.Name).GetCollection<BsonDocument>(CollectionName));
    }
}
