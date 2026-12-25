namespace MongoDB.AgentFramework;

/// <summary>How a Vector Search index compares embeddings.</summary>
public enum MongoDBVectorSimilarity
{
    /// <summary>By the angle between them.</summary>
    Cosine,

    /// <summary>By angle and length. For embeddings of length 1, the same order as <see cref="Cosine"/>, and faster.</summary>
    DotProduct,

    /// <summary>By the distance between them.</summary>
    Euclidean,
}
