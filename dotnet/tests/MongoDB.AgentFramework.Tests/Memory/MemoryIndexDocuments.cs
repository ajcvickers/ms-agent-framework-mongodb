using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>Search-index listing documents, used only to build <c>FaultInjector.ReplaceResult</c> listings.</summary>
internal static class MemoryIndexDocuments
{
    public static BsonDocument ValidVectorIndex(
        string indexName = "facade_vector",
        string vectorFieldName = "embedding",
        int dimensions = 3,
        string status = "READY",
        bool queryable = true,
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
            { "status", status },
            { "queryable", queryable },
            { "latestDefinition", new BsonDocument("fields", fields) },
        };
    }
}
