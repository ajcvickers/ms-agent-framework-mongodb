using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Index-listing documents (as <c>listSearchIndexes</c> returns them) for tests that substitute a listing through
/// <c>FaultInjector.ReplaceResult</c>: a FAILED, long-BUILDING or otherwise unreachable state a real server can't be made
/// to produce on demand. Each use names what it simulates. Replaces the former index-fixture helper; the default names match
/// the default <see cref="MongoDBRAGProviderOptions"/> field and index names.
/// </summary>
internal static class RAGIndexDocuments
{
    /// <summary>
    /// Builds a Vector Search index definition. <paramref name="filterFieldPaths"/> adds additional
    /// <c>type: "filter"</c> fields (beyond the vector field itself), matching the mandatory-filter fields a test
    /// configures on <see cref="MongoDBRAGProviderOptions.MandatoryFilter"/>.
    /// </summary>
    public static BsonDocument ValidVectorIndex(
        string indexName = "agent_framework_rag_vector",
        string vectorFieldName = "embedding",
        int dimensions = 3,
        params string[] filterFieldPaths)
    {
        var fields = new BsonArray
        {
            new BsonDocument
            {
                { "type", "vector" },
                { "path", vectorFieldName },
                { "numDimensions", dimensions },
                { "similarity", "cosine" },
            },
        };
        fields.AddRange(filterFieldPaths.Select(
            path => new BsonDocument { { "type", "filter" }, { "path", path } }));
        return new BsonDocument
        {
            { "name", indexName },
            { "type", "vectorSearch" },
            { "status", "READY" },
            { "queryable", true },
            { "latestDefinition", new BsonDocument("fields", fields) },
        };
    }

    /// <summary>
    /// Builds a non-dynamic Search index definition mapping <paramref name="textFieldNames"/> as
    /// <c>"string"</c>, plus any additional <paramref name="filterFieldTypes"/> entries (field path to Atlas
    /// Search field type) and <paramref name="multiTypeFilterFieldTypes"/> entries (field path to an array of
    /// Atlas Search field types, matching the multi-type mapping array shape Atlas Search allows for a single
    /// field path), matching the mandatory-filter fields a test configures on
    /// <see cref="MongoDBRAGProviderOptions.MandatoryFilter"/>.
    /// </summary>
    public static BsonDocument ValidSearchIndex(
        string indexName = "agent_framework_rag_search",
        IEnumerable<string>? textFieldNames = null,
        IReadOnlyDictionary<string, string>? filterFieldTypes = null,
        IReadOnlyDictionary<string, string[]>? multiTypeFilterFieldTypes = null)
    {
        var fields = new BsonDocument();
        foreach (string textField in textFieldNames ?? ["text"])
        {
            fields[textField] = new BsonDocument("type", "string");
        }

        foreach ((string path, string type) in filterFieldTypes ?? new Dictionary<string, string>())
        {
            fields[path] = new BsonDocument("type", type);
        }

        foreach ((string path, string[] types) in multiTypeFilterFieldTypes ?? new Dictionary<string, string[]>())
        {
            fields[path] = new BsonArray(types.Select(static type => new BsonDocument("type", type)));
        }

        return new BsonDocument
        {
            { "name", indexName },
            { "type", "search" },
            { "status", "READY" },
            { "queryable", true },
            {
                "latestDefinition",
                new BsonDocument(
                    "mappings",
                    new BsonDocument { { "dynamic", false }, { "fields", fields } })
            },
        };
    }

    /// <summary>Builds a dynamic-mapping Search index definition, which indexes every field automatically.</summary>
    public static BsonDocument DynamicSearchIndex(string indexName = "agent_framework_rag_search") =>
        new()
        {
            { "name", indexName },
            { "type", "search" },
            { "status", "READY" },
            { "queryable", true },
            { "latestDefinition", new BsonDocument("mappings", new BsonDocument("dynamic", true)) },
        };

    /// <summary>
    /// A listing replacement for <c>FaultInjector.ReplaceResult</c> on <c>SearchIndexes.ListAsync</c>: the real server's
    /// reply is read (and discarded), and the caller sees <paramref name="indexes"/> instead. Only for index states the
    /// server can't be held in or made to produce (FAILED, BUILDING for a bounded time, a stale or malformed definition).
    /// </summary>
    public static Func<IAsyncCursor<BsonDocument>, IAsyncCursor<BsonDocument>> Listing(params BsonDocument[] indexes) =>
        real =>
        {
            real.Dispose();
            return new StaticCursor(indexes);
        };

    /// <summary>A cursor over a fixed batch, for a replaced listing.</summary>
    internal sealed class StaticCursor(IReadOnlyList<BsonDocument> values) : IAsyncCursor<BsonDocument>
    {
        private bool _served;

        public IEnumerable<BsonDocument> Current { get; private set; } = [];

        public bool MoveNext(CancellationToken cancellationToken = default)
        {
            if (_served)
            {
                Current = [];
                return false;
            }

            _served = true;
            Current = values;
            return true;
        }

        public Task<bool> MoveNextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(MoveNext(cancellationToken));

        public void Dispose()
        {
        }
    }
}
