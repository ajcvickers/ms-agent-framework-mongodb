using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Exercises live ANN, ENN, FullText and HybridRrf retrieval against a real MongoDB deployment: the per-process
/// Atlas-local container, or <c>MONGODB_URI</c> when set.
/// </summary>
/// <remarks>
/// <para>
/// By default each test provisions its own database, collection and indexes: it creates the collection, inserts its
/// documents, creates the Vector Search and/or Search index through <see cref="MongoDBRetrieverIndexManager"/>, and waits
/// for each index to be ready before querying. Building the index over documents that are already present means the
/// documents are searchable as soon as the index is queryable.
/// </para>
/// <para>
/// When any of <c>MONGODB_RAG_COLLECTION</c>, <c>MONGODB_RAG_VECTOR_INDEX</c> or <c>MONGODB_RAG_SEARCH_INDEX</c> is
/// set, the tests instead target that operator-provisioned collection in <c>MONGODB_DATABASE</c> and its existing
/// indexes (defaults <c>af_rag_dotnet_integration</c>, <c>agent_framework_rag_vector</c>,
/// <c>agent_framework_rag_search</c>): they create no index, wait for the existing ones to be ready, and only ever
/// write and delete documents whose IDs carry a unique, test-owned prefix.
/// </para>
/// </remarks>
[FreshDatabase("Its tests create a collection and vector, search and hybrid indexes, and wait for them.")]
public sealed class MongoDBRetrieverIntegrationTests : IAsyncLifetime
{
    private static readonly TimeSpan IndexReadyTimeout = TimeSpan.FromMinutes(2);

    private RealDatabase _db = null!;

    // The shared client: owned and disposed by the infrastructure, never here. Marked [FreshDatabase], so the test's own
    // database is dropped in DisposeAsync; a pre-provisioned database (MONGODB_RAG_* set) is never dropped.
    private MongoClient Client => _db.Client;

    public async ValueTask InitializeAsync() => _db = await RealDatabase.ForSharedTestAsync(GetType());

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    private sealed record RagTarget(
        string DatabaseName,
        string CollectionName,
        IMongoCollection<BsonDocument> Collection,
        string VectorIndexName,
        string SearchIndexName,
        bool PreProvisioned);

    private async Task<RagTarget> CreateTargetAsync()
    {
        string? collectionName = GetSetting("MONGODB_RAG_COLLECTION");
        string? vectorIndexName = GetSetting("MONGODB_RAG_VECTOR_INDEX");
        string? searchIndexName = GetSetting("MONGODB_RAG_SEARCH_INDEX");
        bool preProvisioned = collectionName is not null || vectorIndexName is not null || searchIndexName is not null;

        string databaseName = preProvisioned
            ? GetSetting("MONGODB_DATABASE") ?? throw new InvalidOperationException(
                "MONGODB_DATABASE must name the database that holds the pre-provisioned MONGODB_RAG_* collection " +
                "and indexes.")
            : _db.Name;
        collectionName ??= "af_rag_dotnet_integration";

        IMongoDatabase database = Client.GetDatabase(databaseName);
        if (!preProvisioned)
        {
            await database.CreateCollectionAsync(collectionName);
        }

        return new RagTarget(
            databaseName,
            collectionName,
            database.GetCollection<BsonDocument>(collectionName),
            vectorIndexName ?? "agent_framework_rag_vector",
            searchIndexName ?? "agent_framework_rag_search",
            preProvisioned);
    }

    /// <summary>
    /// Creates the requested indexes (self-provisioned runs only) after the test's documents are inserted, then waits
    /// for each to be ready. A missing index fails here, fast and by name, instead of as an empty search result: Atlas
    /// Search and Vector Search return no documents (not an error) for an index that does not exist.
    /// </summary>
    private static async Task ProvisionIndexesAsync(RagTarget target, bool vector, bool search)
    {
        MongoDBVectorSearchIndexDefinition? vectorDefinition = vector
            ? new MongoDBVectorSearchIndexDefinition(
                target.VectorIndexName,
                "embedding",
                vectorDimensions: 3,
                similarity: "cosine",
                filterFieldPaths: ["tenant_id"])
            : null;
        MongoDBSearchIndexDefinition? searchDefinition = search
            ? new MongoDBSearchIndexDefinition(
                target.SearchIndexName,
                ["text"],
                MongoDBSearchFilter.Equal("tenant_id", "tenant-a"))
            : null;
        var indexManager = new MongoDBRetrieverIndexManager(target.Collection, vectorDefinition, searchDefinition);

        if (!target.PreProvisioned)
        {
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

    private static string? GetSetting(string name) =>
        Environment.GetEnvironmentVariable(name) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    [Fact]
    [Trait("Category", "integration-rag")]
    [Trait("Category", "Integration")]
    public async Task VectorAnnAndEnnSearchIsolateTenantsOnAPreProvisionedIndex()
    {
        RagTarget target = await CreateTargetAsync();
        string databaseName = target.DatabaseName;
        string collectionName = target.CollectionName;
        IMongoCollection<BsonDocument> collection = target.Collection;
        string vectorIndexName = target.VectorIndexName;
        string prefix = $"af_rag_dotnet_test_{Guid.NewGuid():N}_";
        string tenantAId = $"{prefix}a";
        string tenantBId = $"{prefix}b";
        var options = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            VectorIndexName = vectorIndexName,
            MaxResults = 10,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        };
        MongoDBRetriever provider = new(
            Client.GetDatabase(databaseName).GetCollection<BsonDocument>(collectionName),
            new RecordingEmbeddingGenerator(),
            options);

        // No MandatoryFilter: used only to independently confirm both tenant documents are searchable (via each
        // search mode) before that mode's tenant-A-scoped provider's exclusion of tenant B is asserted below.
        // Without this, the exclusion assertions could pass vacuously merely because tenant B's document was never
        // indexed/searchable in the first place (Atlas Search/Vector Search index newly written documents
        // asynchronously), rather than because the mandatory filter actually excluded it.
        var annReadinessOptions = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            VectorIndexName = vectorIndexName,
            MaxResults = 10,
        };
        MongoDBRetriever annReadinessProvider = new(
            Client.GetDatabase(databaseName).GetCollection<BsonDocument>(collectionName),
            new RecordingEmbeddingGenerator(),
            annReadinessOptions);

        var ennOptions = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.VectorEnn,
            VectorIndexName = vectorIndexName,
            MaxResults = 10,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        };
        MongoDBRetriever ennProvider = new(
            Client.GetDatabase(databaseName).GetCollection<BsonDocument>(collectionName),
            new RecordingEmbeddingGenerator(),
            ennOptions);

        var ennReadinessOptions = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.VectorEnn,
            VectorIndexName = vectorIndexName,
            MaxResults = 10,
        };
        MongoDBRetriever ennReadinessProvider = new(
            Client.GetDatabase(databaseName).GetCollection<BsonDocument>(collectionName),
            new RecordingEmbeddingGenerator(),
            ennReadinessOptions);
        try
        {
            await collection.InsertManyAsync(
            [
                new BsonDocument
                {
                    { "_id", tenantAId },
                    { "text", "Widgets ship in blue for tenant A." },
                    { "embedding", new BsonArray([1.0, 0.0, 0.0]) },
                    { "tenant_id", "tenant-a" },
                },
                new BsonDocument
                {
                    { "_id", tenantBId },
                    { "text", "Cross-tenant content must not be returned." },
                    { "embedding", new BsonArray([1.0, 0.0, 0.0]) },
                    { "tenant_id", "tenant-b" },
                },
            ]);

            await ProvisionIndexesAsync(target, vector: true, search: false);

            // ANN readiness: poll independently of ENN, since $vectorSearch's approximate index and an ENN exact
            // scan can become consistent at different times after the same insert.
            await PollUntilSearchableAsync(
                annReadinessProvider,
                "blue widgets",
                results => results.Any(r => r.Id == tenantAId) && results.Any(r => r.Id == tenantBId),
                timeout: TimeSpan.FromMinutes(2),
                pollInterval: TimeSpan.FromSeconds(1));

            IReadOnlyList<MongoDBSearchResult> annResults = await PollUntilSearchableAsync(
                provider,
                "blue widgets",
                tenantAId,
                timeout: TimeSpan.FromMinutes(2),
                pollInterval: TimeSpan.FromSeconds(1));
            Assert.Contains(annResults, result => result.Id == tenantAId);
            Assert.DoesNotContain(annResults, result => result.Id == tenantBId);

            // RawDocument must preserve the complete original document against a real MongoDB deployment, not just
            // the fields the mapping configuration narrows to, and the internal reserved score alias must never
            // leak into it.
            MongoDBSearchResult tenantAAnnResult = Assert.Single(annResults, result => result.Id == tenantAId);
            Assert.Equal("tenant-a", tenantAAnnResult.RawDocument["tenant_id"].AsString);
            Assert.False(tenantAAnnResult.RawDocument.Contains("_ragScore"));

            // ENN readiness: polled independently of ANN above (separate provider, separate bounded deadline), per
            // the same non-vacuous-isolation reasoning.
            await PollUntilSearchableAsync(
                ennReadinessProvider,
                "blue widgets",
                results => results.Any(r => r.Id == tenantAId) && results.Any(r => r.Id == tenantBId),
                timeout: TimeSpan.FromMinutes(2),
                pollInterval: TimeSpan.FromSeconds(1));

            IReadOnlyList<MongoDBSearchResult> ennResults = await PollUntilSearchableAsync(
                ennProvider,
                "blue widgets",
                tenantAId,
                timeout: TimeSpan.FromMinutes(2),
                pollInterval: TimeSpan.FromSeconds(1));
            Assert.Contains(ennResults, result => result.Id == tenantAId);
            Assert.DoesNotContain(ennResults, result => result.Id == tenantBId);
        }
        finally
        {
            Assert.StartsWith("af_rag_dotnet_test_", prefix);
            await collection.DeleteManyAsync(
                Builders<BsonDocument>.Filter.In("_id", new[] { tenantAId, tenantBId }));
        }
    }

    /// <summary>
    /// Bounded polling that repeatedly invokes <see cref="MongoDBRetriever.SearchAsync(string, CancellationToken)"/>
    /// until <paramref name="isReady"/> accepts its results or <paramref name="timeout"/> elapses. Atlas Search
    /// indexes newly written documents asynchronously, so a single immediate query after <c>InsertManyAsync</c>
    /// can race the index and flake; this exists only to make the test/sample deterministic and is not part of the
    /// production <see cref="MongoDBRetriever"/> contract, which never polls on a caller's behalf. Cancellation
    /// always propagates as a clear <see cref="TimeoutException"/> rather than a bare
    /// <see cref="OperationCanceledException"/>, so a failure unambiguously reads as "index lag exceeded the
    /// bounded wait", not a product defect.
    /// </summary>
    private static async Task<IReadOnlyList<MongoDBSearchResult>> PollUntilSearchableAsync(
        MongoDBRetriever provider,
        string query,
        Func<IReadOnlyList<MongoDBSearchResult>, bool> isReady,
        TimeSpan timeout,
        TimeSpan pollInterval)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            while (true)
            {
                IReadOnlyList<MongoDBSearchResult> results = await provider.SearchAsync(query, cts.Token);
                if (isReady(results))
                {
                    return results;
                }

                await Task.Delay(pollInterval, cts.Token);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out after {timeout} waiting for the expected document(s) to become searchable for " +
                $"query '{query}'. The index was already reported ready, so this indicates Atlas Search indexing " +
                "lag exceeded the bounded poll window or the documents do not match the index definition, not a " +
                "MongoDBRetriever defect.");
        }
    }

    /// <summary>Convenience overload of <see cref="PollUntilSearchableAsync"/> for a single expected document ID.</summary>
    private static Task<IReadOnlyList<MongoDBSearchResult>> PollUntilSearchableAsync(
        MongoDBRetriever provider,
        string query,
        string expectedId,
        TimeSpan timeout,
        TimeSpan pollInterval) =>
        PollUntilSearchableAsync(
            provider,
            query,
            results => results.Any(result => result.Id == expectedId),
            timeout,
            pollInterval);

    [Fact]
    [Trait("Category", "integration-rag-search")]
    [Trait("Category", "Integration")]
    public async Task FullTextSearchIsolatesTenantsOnAPreProvisionedIndex()
    {
        RagTarget target = await CreateTargetAsync();
        string databaseName = target.DatabaseName;
        string collectionName = target.CollectionName;
        IMongoCollection<BsonDocument> collection = target.Collection;
        string searchIndexName = target.SearchIndexName;
        string prefix = $"af_rag_dotnet_test_{Guid.NewGuid():N}_";
        string tenantAId = $"{prefix}a";
        string tenantBId = $"{prefix}b";
        var options = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.FullText,
            SearchIndexName = searchIndexName,
            SearchTextFieldNames = ["text"],
            MaxResults = 10,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        };
        MongoDBRetriever provider = new(Client.GetDatabase(databaseName).GetCollection<BsonDocument>(collectionName), embeddingGenerator: null, options);

        // No MandatoryFilter: used only to independently confirm both tenant documents are searchable at all
        // before the tenant-A-scoped provider's exclusion of tenant B is asserted below. Without this, that
        // exclusion assertion could pass vacuously merely because tenant B was never indexed/searchable in the
        // first place, rather than because the mandatory filter actually excluded it.
        var readinessOptions = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.FullText,
            SearchIndexName = searchIndexName,
            SearchTextFieldNames = ["text"],
            MaxResults = 10,
        };
        MongoDBRetriever readinessProvider = new(Client.GetDatabase(databaseName).GetCollection<BsonDocument>(collectionName), embeddingGenerator: null, readinessOptions);
        try
        {
            await collection.InsertManyAsync(
            [
                new BsonDocument
                {
                    { "_id", tenantAId },
                    { "text", "Widgets ship in blue for tenant A." },
                    { "tenant_id", "tenant-a" },
                },
                new BsonDocument
                {
                    { "_id", tenantBId },
                    { "text", "Widgets also ship in blue for tenant B." },
                    { "tenant_id", "tenant-b" },
                },
            ]);

            await ProvisionIndexesAsync(target, vector: false, search: true);

            await PollUntilSearchableAsync(
                readinessProvider,
                "blue widgets",
                results => results.Any(r => r.Id == tenantAId) && results.Any(r => r.Id == tenantBId),
                timeout: TimeSpan.FromMinutes(2),
                pollInterval: TimeSpan.FromSeconds(1));

            IReadOnlyList<MongoDBSearchResult> results = await PollUntilSearchableAsync(
                provider,
                "blue widgets",
                tenantAId,
                timeout: TimeSpan.FromMinutes(2),
                pollInterval: TimeSpan.FromSeconds(1));
            Assert.Contains(results, result => result.Id == tenantAId);
            Assert.DoesNotContain(results, result => result.Id == tenantBId);

            // RawDocument must preserve the complete original document against a real MongoDB deployment, and the
            // internal reserved score alias must never leak into it, matching the Vector Search contract.
            MongoDBSearchResult tenantAResult = Assert.Single(results, result => result.Id == tenantAId);
            Assert.Equal("tenant-a", tenantAResult.RawDocument["tenant_id"].AsString);
            Assert.False(tenantAResult.RawDocument.Contains("_ragScore"));
        }
        finally
        {
            Assert.StartsWith("af_rag_dotnet_test_", prefix);
            await collection.DeleteManyAsync(
                Builders<BsonDocument>.Filter.In("_id", new[] { tenantAId, tenantBId }));
        }
    }

    [Fact]
    [Trait("Category", "integration-rag-hybrid")]
    [Trait("Category", "Integration")]
    public async Task HybridRrfSearchIsolatesTenantsOnPreProvisionedIndexes()
    {
        RagTarget target = await CreateTargetAsync();
        string databaseName = target.DatabaseName;
        string collectionName = target.CollectionName;
        IMongoCollection<BsonDocument> collection = target.Collection;
        string vectorIndexName = target.VectorIndexName;
        string searchIndexName = target.SearchIndexName;
        string prefix = $"af_rag_dotnet_test_{Guid.NewGuid():N}_";
        string tenantAId = $"{prefix}a";
        string tenantBId = $"{prefix}b";
        string vectorMatchId = $"{prefix}vector-match";
        string textMatchId = $"{prefix}text-match";
        const string weightQuery = "distinctive weight sensitive query phrase";
        float[] weightQueryEmbedding = [1f, 0f, 0f];
        Func<string, float[]> weightEmbeddingFactory = query =>
            query == weightQuery ? weightQueryEmbedding : [0.1f, 0.1f, 0.1f];

        // No MandatoryFilter: used only to independently confirm both tenant documents are searchable through
        // *each* of Hybrid's two input branches (vector and text) before the tenant-A-scoped Hybrid provider's
        // exclusion of tenant B is asserted below. Without proving both branches are ready on their own, that
        // exclusion assertion could pass vacuously merely because tenant B was never indexed/searchable via one
        // or both branches in the first place, rather than because the mandatory filter actually excluded it.
        var vectorReadinessOptions = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            VectorIndexName = vectorIndexName,
            MaxResults = 10,
        };
        MongoDBRetriever vectorReadinessProvider = new(
            Client.GetDatabase(databaseName).GetCollection<BsonDocument>(collectionName), new RecordingEmbeddingGenerator(), vectorReadinessOptions);
        var textReadinessOptions = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.FullText,
            SearchIndexName = searchIndexName,
            SearchTextFieldNames = ["text"],
            MaxResults = 10,
        };
        MongoDBRetriever textReadinessProvider = new(
            Client.GetDatabase(databaseName).GetCollection<BsonDocument>(collectionName), embeddingGenerator: null, textReadinessOptions);

        var hybridOptions = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.HybridRrf,
            VectorIndexName = vectorIndexName,
            SearchIndexName = searchIndexName,
            SearchTextFieldNames = ["text"],
            MaxResults = 10,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        };
        MongoDBRetriever hybridProvider = new(
            Client.GetDatabase(databaseName).GetCollection<BsonDocument>(collectionName), new RecordingEmbeddingGenerator(), hybridOptions);

        // A dedicated, non-tenant-filtered pair of Hybrid providers with opposite weight configurations, used
        // below to prove ordering is genuinely weight-sensitive rather than incidental: vectorMatchId's embedding
        // matches the query embedding exactly but its text shares no terms with the query, while textMatchId's
        // text contains the exact query phrase but its embedding is orthogonal to the query embedding. Neither
        // fixture ties with the other on both signals, so a correct implementation must rank each first only
        // under the weighting that favors its matching branch.
        var vectorHeavyOptions = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.HybridRrf,
            VectorIndexName = vectorIndexName,
            SearchIndexName = searchIndexName,
            SearchTextFieldNames = ["text"],
            MaxResults = 10,
            VectorWeight = 10.0,
            TextWeight = 0.1,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "weight-fixture"),
        };
        MongoDBRetriever vectorHeavyProvider = new(
            Client.GetDatabase(databaseName).GetCollection<BsonDocument>(collectionName),
            new RecordingEmbeddingGenerator { EmbeddingFactory = weightEmbeddingFactory },
            vectorHeavyOptions);
        var textHeavyOptions = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.HybridRrf,
            VectorIndexName = vectorIndexName,
            SearchIndexName = searchIndexName,
            SearchTextFieldNames = ["text"],
            MaxResults = 10,
            VectorWeight = 0.1,
            TextWeight = 10.0,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "weight-fixture"),
        };
        MongoDBRetriever textHeavyProvider = new(
            Client.GetDatabase(databaseName).GetCollection<BsonDocument>(collectionName),
            new RecordingEmbeddingGenerator { EmbeddingFactory = weightEmbeddingFactory },
            textHeavyOptions);
        try
        {
            await collection.InsertManyAsync(
            [
                new BsonDocument
                {
                    { "_id", tenantAId },
                    { "text", "Widgets ship in blue for tenant A." },
                    { "embedding", new BsonArray([1.0, 0.0, 0.0]) },
                    { "tenant_id", "tenant-a" },
                },
                new BsonDocument
                {
                    { "_id", tenantBId },
                    { "text", "Widgets also ship in blue for tenant B." },
                    { "embedding", new BsonArray([1.0, 0.0, 0.0]) },
                    { "tenant_id", "tenant-b" },
                },
                new BsonDocument
                {
                    { "_id", vectorMatchId },
                    // Embedding matches the query embedding exactly; text shares no terms with the query, so this
                    // document should only rank first under vector-dominant weighting.
                    { "text", "Completely unrelated shipping content about crates and pallets." },
                    { "embedding", new BsonArray([1.0, 0.0, 0.0]) },
                    { "tenant_id", "weight-fixture" },
                },
                new BsonDocument
                {
                    { "_id", textMatchId },
                    // Orthogonal embedding (zero cosine similarity to the query vector); text contains the exact
                    // query phrase, so this document should only rank first under text-dominant weighting.
                    { "text", $"This chunk contains the {weightQuery} verbatim for search matching." },
                    { "embedding", new BsonArray([0.0, 1.0, 0.0]) },
                    { "tenant_id", "weight-fixture" },
                },
            ]);

            await ProvisionIndexesAsync(target, vector: true, search: true);

            // Explicit, strict (requireReady: true) capability validation ahead of any retrieval: proves both the
            // Vector Search and Search indexes exist and are READY/queryable up front, rather than only ever
            // discovering a misconfigured deployment implicitly as a side effect of the first SearchAsync call below
            // (SearchAsync also validates internally, but this asserts the seam directly per rag.md's capability
            // matrix).
            await hybridProvider.ValidateHybridSearchCapabilityAsync(requireReady: true, refresh: true);

            await PollUntilSearchableAsync(
                vectorReadinessProvider,
                "blue widgets",
                results => results.Any(r => r.Id == tenantAId) && results.Any(r => r.Id == tenantBId),
                timeout: TimeSpan.FromMinutes(2),
                pollInterval: TimeSpan.FromSeconds(1));
            await PollUntilSearchableAsync(
                textReadinessProvider,
                "blue widgets",
                results => results.Any(r => r.Id == tenantAId) && results.Any(r => r.Id == tenantBId),
                timeout: TimeSpan.FromMinutes(2),
                pollInterval: TimeSpan.FromSeconds(1));

            IReadOnlyList<MongoDBSearchResult> results = await PollUntilSearchableAsync(
                hybridProvider,
                "blue widgets",
                tenantAId,
                timeout: TimeSpan.FromMinutes(2),
                pollInterval: TimeSpan.FromSeconds(1));
            Assert.Contains(results, result => result.Id == tenantAId);
            Assert.DoesNotContain(results, result => result.Id == tenantBId);

            // RawDocument must preserve the complete original document against a real MongoDB deployment, and
            // neither the reserved score nor scoreDetails aliases may leak into it.
            MongoDBSearchResult tenantAResult = Assert.Single(results, result => result.Id == tenantAId);
            Assert.Equal("tenant-a", tenantAResult.RawDocument["tenant_id"].AsString);
            Assert.False(tenantAResult.RawDocument.Contains("_ragScore"));
            Assert.False(tenantAResult.RawDocument.Contains("_ragScoreDetails"));

            // Both weight-sensitive fixtures must be independently retrievable via *each* weighted provider (the
            // fused output is a union of both branches regardless of weight) before their top-ranked ordering is
            // asserted, so the ordering assertion below cannot pass vacuously because one fixture was never
            // fused into the results at all.
            IReadOnlyList<MongoDBSearchResult> vectorHeavyResults = await PollUntilSearchableAsync(
                vectorHeavyProvider,
                weightQuery,
                candidates => candidates.Any(r => r.Id == vectorMatchId) && candidates.Any(r => r.Id == textMatchId),
                timeout: TimeSpan.FromMinutes(2),
                pollInterval: TimeSpan.FromSeconds(1));
            IReadOnlyList<MongoDBSearchResult> textHeavyResults = await PollUntilSearchableAsync(
                textHeavyProvider,
                weightQuery,
                candidates => candidates.Any(r => r.Id == vectorMatchId) && candidates.Any(r => r.Id == textMatchId),
                timeout: TimeSpan.FromMinutes(2),
                pollInterval: TimeSpan.FromSeconds(1));

            Assert.Equal(vectorMatchId, vectorHeavyResults[0].Id);
            Assert.Equal(textMatchId, textHeavyResults[0].Id);
        }
        finally
        {
            Assert.StartsWith("af_rag_dotnet_test_", prefix);
            await collection.DeleteManyAsync(
                Builders<BsonDocument>.Filter.In(
                    "_id",
                    new[] { tenantAId, tenantBId, vectorMatchId, textMatchId }));
        }
    }
}
