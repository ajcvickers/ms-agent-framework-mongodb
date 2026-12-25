using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// Credential-gated integration coverage for <see cref="MongoDBMemoryIndexManager"/> against a real MongoDB
/// deployment: the explicit provisioner role (<c>EnsureIndexAsync</c>/<c>WaitUntilReadyAsync</c>/<c>DropIndexAsync</c>)
/// followed by the read-only runtime role (<c>ValidateIndexAsync</c>) a <see cref="MongoDBMemoryProvider"/> would
/// play in production, demonstrating the least-privilege separation docs/spec/features/index-management.md and
/// ADR 0006 describe. Runs against the per-process Atlas-local container, or <c>MONGODB_URI</c> when set.
/// </summary>
[FreshDatabase("It creates a collection and a vector search index, waits for the index and drops it.")]
public sealed class MongoDBMemoryIndexManagerIntegrationTests : IAsyncLifetime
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
    public async Task ProvisionerRoleCreatesAndRuntimeRoleValidatesWithoutMutating()
    {
        const string collectionName = "memories";
        var definition = new MongoDBVectorSearchIndexDefinition(
            indexName: "agent_framework_memory",
            vectorFieldName: "content_embedding",
            vectorDimensions: 3,
            filterFieldPaths: ["application_id", "agent_id", "user_id", "session_id"]);

        // The "provisioner" facade: a distinct instance, standing in for tooling that runs under a more
        // privileged, deployment-time identity than the runtime provider connects with.
        var provisioner = new MongoDBMemoryIndexManager(_db.Client.GetDatabase(_db.Name).GetCollection<BsonDocument>(collectionName), definition);

        // The "runtime" facade: read-only validation only, standing in for what a running MongoDBMemoryProvider
        // would do on every query path -- it must never create, update, or drop the index.
        var runtime = new MongoDBMemoryIndexManager(_db.Client.GetDatabase(_db.Name).GetCollection<BsonDocument>(collectionName), definition);

        try
        {
            await _db.Database.CreateCollectionAsync(collectionName);
            Assert.Null(await provisioner.GetIndexAsync());

            MongoDBIndexInfo created = await provisioner.EnsureIndexAsync(
                waitUntilReady: true,
                timeout: TimeSpan.FromMinutes(2));
            Assert.Equal(MongoDBIndexStatus.Ready, created.Status);
            Assert.True(created.Queryable);

            MongoDBIndexComparison comparison = await runtime.ValidateIndexAsync();
            Assert.True(comparison.IsCompatible);

            IReadOnlyList<MongoDBIndexInfo> indexes = await runtime.ListIndexesAsync();
            Assert.Contains(indexes, index => index.Name == "agent_framework_memory");

            // Idempotent Ensure: calling again with the index already present must not fail or attempt to
            // recreate it.
            MongoDBIndexInfo reEnsured = await provisioner.EnsureIndexAsync();
            Assert.Equal(MongoDBIndexStatus.Ready, reEnsured.Status);
        }
        finally
        {
            await provisioner.DropIndexAsync();
        }
    }
}
