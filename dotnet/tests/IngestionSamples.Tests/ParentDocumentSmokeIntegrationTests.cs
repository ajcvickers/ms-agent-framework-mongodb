using MongoDB.AgentFramework.Samples.Ingestion;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Samples.Ingestion.Tests;

/// <summary>
/// An end-to-end smoke test for the parent-document RAG pattern against a live MongoDB deployment: ingests a
/// parent+child document with <see cref="ParentDocumentIngestionPipeline"/>, searches child chunks through
/// <see cref="MongoDBRetrieverChildChunkSearcher"/> wrapping a real <see cref="MongoDBRetriever"/>, and hydrates the
/// bounded, de-duplicated, tenant-scoped parent through <see cref="MongoParentLookup"/> and
/// <see cref="ParentDocumentRetriever"/>. Index provisioning uses the existing public
/// <see cref="MongoDBRetriever"/> via <see cref="GeneratedIndexProvisioner"/> (ownership recorded before the
/// create attempt) and cleanup runs through <see cref="SampleCleanupOrchestration"/> (exception-safe from before
/// provisioning, every cleanup step always attempted). The test runs in its own database, dropped afterwards.
/// </summary>
public sealed class ParentDocumentSmokeIntegrationTests : IAsyncLifetime
{
    private MongoClient _client = null!;
    private string? _databaseName;

    public async ValueTask InitializeAsync()
    {
        await AtlasLocalFixture.EnsureStartedAsync();
        _client = new MongoClient(MongoTestEnvironment.Uri);
    }

    public async ValueTask DisposeAsync()
    {
        if (_databaseName is not null)
        {
            await _client.DropDatabaseAsync(_databaseName);
        }

        _client?.Dispose();
    }

    [Fact]
    [Trait("Category", "integration-ingestion")]
    [Trait("Category", "Integration")]
    public async Task ParentDocumentIngestionAndRetrievalWorkEndToEndAgainstLiveMongo()
    {
        string databaseName = _databaseName =
            MongoTestEnvironment.CreateDatabaseName(nameof(ParentDocumentIngestionAndRetrievalWorkEndToEndAgainstLiveMongo));
        const string collectionName = "chunks";
        string vectorIndexName = $"af_ingestion_dotnet_parent_smoke_{Guid.NewGuid():N}";

        IMongoDatabase database = _client.GetDatabase(databaseName);
        IMongoCollection<BsonDocument> collection = database.GetCollection<BsonDocument>(collectionName);
        string tenantId = "tenant-integration-parent";
        string sourceId = $"af_ingestion_dotnet_test_{Guid.NewGuid():N}";

        async Task<bool> IndexExistsAsync(CancellationToken cancellationToken)
        {
            using IAsyncCursor<BsonDocument> indexes =
                await collection.SearchIndexes.ListAsync(vectorIndexName, cancellationToken: cancellationToken);
            return await indexes.AnyAsync(cancellationToken);
        }

        var store = new MongoChunkStore(collection);
        var pipeline = new ParentDocumentIngestionPipeline(
            store,
            new BatchEmbedder(new FixedVectorEmbeddingGenerator(), dimensions: 3),
            new ChunkingOptions { WindowSize = 60, OverlapSize = 10 });

        var searchOptions = new MongoDBRetrieverOptions
        {
            CollectionName = collectionName,
            VectorDimensions = 3,
            SearchMode = MongoDBSearchMode.VectorAnn,
            VectorIndexName = vectorIndexName,
            MaxResults = 5,
            MetadataFieldNames = [ChunkRecord.ParentIdFieldName],
            MandatoryFilter = MongoDBSearchFilter.And(
                MongoDBSearchFilter.Equal(ChunkRecord.TenantIdFieldName, tenantId),
                MongoDBSearchFilter.Equal(ChunkRecord.RecordTypeFieldName, ChunkRecord.ChildRecordType)),
        };
        var ragProvider = new MongoDBRetriever(
            _client.GetDatabase(databaseName),
            new FixedVectorEmbeddingGenerator(),
            searchOptions);

        // GeneratedIndexProvisioner records ownership *before* attempting to create the index (not only after
        // success), so a failure partway through provisioning (e.g. the index is created but the bounded wait
        // for READY times out) still leaves ownership correctly recorded, and the
        // SampleCleanupOrchestration.RunAsync call below still attempts to drop it rather than leaking it.
        var provisioner = new GeneratedIndexProvisioner(
            existsAsync: IndexExistsAsync,
            ensureAsync: ct => ragProvider.EnsureIndexesAsync(
                new MongoDBIndexSetupOptions { Timeout = TimeSpan.FromMinutes(3) }, ct),
            validateAsync: ct => ragProvider.ValidateIndexesAsync(ct));

        // The outer try/finally boundary starts *before* provisioning (via SampleCleanupOrchestration.RunAsync
        // wrapping the body below), not only around ingestion/search: if provisioning itself throws after having
        // created the index, cleanup still runs and still attempts to drop it. Cleanup steps are each attempted
        // independently -- an index-drop failure never prevents the document-delete attempt, and vice versa --
        // and a primary body failure is never silently hidden by a later cleanup failure.
        await SampleCleanupOrchestration.RunAsync(
            body: async () =>
            {
                var document = new SourceDocument(
                    tenantId,
                    sourceId,
                    "Widgets ship in blue by default. Gadgets ship in a different color entirely. " +
                        "This parent document links both facts together for attribution.",
                    Title: "Shipping colors reference");
                await pipeline.IngestAsync(document);
                await provisioner.ProvisionAsync();

                var childSearcher = new MongoDBRetrieverChildChunkSearcher(ragProvider);
                var parentLookup = new MongoParentLookup(collection);
                var retriever = new ParentDocumentRetriever(childSearcher, parentLookup, tenantId);

                IReadOnlyList<ParentSearchResult> results = await PollUntilNonEmptyAsync(
                    retriever, "What color do widgets ship in?", TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(1));

                Assert.NotEmpty(results);
                ParentSearchResult hydratedParent = Assert.Single(results);
                Assert.Contains("Widgets ship in blue", hydratedParent.Content, StringComparison.Ordinal);
                Assert.Equal("Shipping colors reference", hydratedParent.SourceName);
            },
            async () =>
            {
                await store.DeleteAsync(
                    tenantId,
                    sourceId,
                    (await store.GetExistingHashesAsync(tenantId, sourceId)).Keys.ToArray());
            },
            async () =>
            {
                // The index is dropped only if this run created it, and only if creation got far enough to leave one.
                if (provisioner.CreatedByThisRun && await IndexExistsAsync(default))
                {
                    await collection.SearchIndexes.DropOneAsync(vectorIndexName);
                }
            });
    }

    /// <summary>
    /// Bounded polling that repeatedly invokes <see cref="ParentDocumentRetriever.SearchAsync"/> until it returns a
    /// non-empty result or <paramref name="timeout"/> elapses -- Atlas Vector Search indexes newly written
    /// documents asynchronously, so an immediate query can race the index. Not part of the production retrieval
    /// contract, which never polls on a caller's behalf.
    /// </summary>
    private static async Task<IReadOnlyList<ParentSearchResult>> PollUntilNonEmptyAsync(
        ParentDocumentRetriever retriever,
        string query,
        TimeSpan timeout,
        TimeSpan pollInterval)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            while (true)
            {
                IReadOnlyList<ParentSearchResult> results = await retriever.SearchAsync(query, cts.Token);
                if (results.Count > 0)
                {
                    return results;
                }

                await Task.Delay(pollInterval, cts.Token);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return [];
        }
    }

    /// <summary>A fixed-vector embedding generator used only by this integration test.</summary>
    private sealed class FixedVectorEmbeddingGenerator :
        Microsoft.Extensions.AI.IEmbeddingGenerator<string, Microsoft.Extensions.AI.Embedding<float>>
    {
        public Task<Microsoft.Extensions.AI.GeneratedEmbeddings<Microsoft.Extensions.AI.Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            Microsoft.Extensions.AI.EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var generated = new Microsoft.Extensions.AI.GeneratedEmbeddings<Microsoft.Extensions.AI.Embedding<float>>();
            foreach (string value in values)
            {
                float[] vector = value.Contains("widget", StringComparison.OrdinalIgnoreCase)
                    ? [1, 0, 0]
                    : [0, 1, 0];
                generated.Add(new Microsoft.Extensions.AI.Embedding<float>(vector));
            }

            return Task.FromResult(generated);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
