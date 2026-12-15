using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>Chunk documents in the shape the default vector index and <see cref="MongoDBRAGProvider"/> options read.</summary>
internal static class RAGChunkDocuments
{
    /// <summary>The vector <see cref="RecordingEmbeddingGenerator"/> returns for every query.</summary>
    public static readonly float[] QueryEmbedding = [0.1f, 0.1f, 0.1f];

    public static BsonDocument Chunk(string id, string text, float[] embedding, string tenant) =>
        new()
        {
            { "_id", id },
            { "text", text },
            { "embedding", new BsonArray(embedding.Select(value => (double)value)) },
            { "tenant_id", tenant },
        };

    /// <summary>A chunk of tenant <paramref name="tenant"/> whose embedding equals the query vector.</summary>
    public static BsonDocument Chunk(string id, string tenant = "tenant-a") => Chunk(id, "blue widgets", QueryEmbedding, tenant);
}
