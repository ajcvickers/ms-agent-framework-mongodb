namespace MongoDB.AgentFramework.Internal;

internal static class VectorSimilarityExtensions
{
    /// <summary>The name an index definition uses.</summary>
    public static string ToIndexValue(this MongoDBVectorSimilarity similarity) => similarity switch
    {
        MongoDBVectorSimilarity.Cosine => "cosine",
        MongoDBVectorSimilarity.DotProduct => "dotProduct",
        MongoDBVectorSimilarity.Euclidean => "euclidean",
        _ => throw new MongoDBConfigurationException($"Unsupported similarity '{similarity}'."),
    };
}
