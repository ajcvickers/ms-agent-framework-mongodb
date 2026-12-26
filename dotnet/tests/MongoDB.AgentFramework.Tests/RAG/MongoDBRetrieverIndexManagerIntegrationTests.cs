using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Credential-gated integration coverage for <see cref="MongoDBRetrieverIndexManager"/> against a real MongoDB
/// deployment: the explicit provisioner role (<c>EnsureHybridAsync</c>/<c>WaitUntilVectorSearchIndexReadyAsync</c>/
/// <c>DropVectorSearchIndexAsync</c>/<c>DropSearchIndexAsync</c>) followed by the read-only runtime role
/// (<c>ValidateHybridAsync</c>) a <see cref="MongoDBRetriever"/> configured for
/// <see cref="MongoDBSearchMode.HybridRrf"/> would play in production, demonstrating the least-privilege
/// separation docs/spec/features/index-management.md and ADR 0006 describe. Runs against the per-process
/// Atlas-local container, or <c>MONGODB_URI</c> when set.
/// </summary>
[FreshDatabase("It creates a collection and both hybrid indexes, and waits for them.")]
public sealed class MongoDBRetrieverIndexManagerIntegrationTests : IAsyncLifetime
{
    private RealDatabase _db = null!;

    // Marked [FreshDatabase], so this is the test's own database (dropped, client disposed, in DisposeAsync).
    public async ValueTask InitializeAsync() => _db = await RealDatabase.ForSharedTestAsync(GetType());

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "integration-index-management")]
    [Trait("Category", "Integration")]
    public async Task ProvisionerRoleCreatesBothIndexesAndRuntimeRoleValidatesWithoutMutating()
    {
        const string collectionName = "rag_chunks";
        var vectorDefinition = new MongoDBVectorSearchIndexDefinition(
            indexName: "agent_framework_rag_vector",
            vectorFieldName: "embedding",
            vectorDimensions: 3,
            filterFieldPaths: ["tenant_id"]);
        var searchDefinition = new MongoDBSearchIndexDefinition(
            indexName: "agent_framework_rag_search",
            textFieldNames: ["text"],
            mandatoryFilter: MongoDBSearchFilter.Equal("tenant_id", "tenant-a"));

        // The "provisioner" facade: standing in for deployment-time tooling running under a more privileged
        // identity than the runtime provider connects with.
        var provisioner = new MongoDBRetrieverIndexManager(
            _db.Client.GetDatabase(_db.Name).GetCollection<BsonDocument>(collectionName), vectorDefinition, searchDefinition);

        // The "runtime" facade: read-only validation only, standing in for what a running
        // MongoDBRetriever configured for HybridRrf would do on every query path.
        var runtime = new MongoDBRetrieverIndexManager(
            _db.Client.GetDatabase(_db.Name).GetCollection<BsonDocument>(collectionName), vectorDefinition, searchDefinition);

        try
        {
            await _db.Database.CreateCollectionAsync(collectionName);
            Assert.Null(await provisioner.GetVectorSearchIndexAsync());
            Assert.Null(await provisioner.GetSearchIndexAsync());

            await provisioner.EnsureHybridAsync(waitUntilReady: true, timeout: TimeSpan.FromMinutes(2));

            await runtime.ValidateHybridAsync();

            IReadOnlyList<MongoDBIndexInfo> indexes = await runtime.ListIndexesAsync();
            Assert.Contains(indexes, index => index.Name == "agent_framework_rag_vector");
            Assert.Contains(indexes, index => index.Name == "agent_framework_rag_search");

            // Idempotent Ensure: calling again with both indexes already present must not fail.
            await provisioner.EnsureHybridAsync();
        }
        finally
        {
            await provisioner.DropVectorSearchIndexAsync();
            await provisioner.DropSearchIndexAsync();
        }
    }
}
