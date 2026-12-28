using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.IndexManagement;

/// <summary>What an index that embeds the text itself looks like, and when an existing one is the one asked for.</summary>
public sealed class AutomatedEmbeddingIndexTests
{
    private const string Field = """{ "type": "autoEmbed", "modality": "text", "path": "text", "model": "voyage-4" }""";

    [Fact]
    public void OnlyWhatIsSetGoesIntoTheDefinition()
    {
        Assert.Equal(
            BsonDocument.Parse($$"""{ "fields": [{{Field}}, { "type": "filter", "path": "tenant_id" }] }"""),
            VectorSearchIndexEquivalence.BuildDefinition(Definition(filterFieldPaths: ["tenant_id"])));
        Assert.Equal(
            BsonDocument.Parse(
                """
                { "fields": [{ "type": "autoEmbed", "modality": "text", "path": "text", "model": "voyage-4",
                               "numDimensions": 256, "similarity": "cosine" }] }
                """),
            VectorSearchIndexEquivalence.BuildDefinition(Definition(dimensions: 256, similarity: "cosine")));
    }

    [Theory]
    [InlineData("""{ "type": "vector", "path": "text", "numDimensions": 256, "similarity": "cosine" }""", "autoEmbed")]
    [InlineData("""{ "type": "autoEmbed", "path": "other", "model": "voyage-4", "numDimensions": 256, "similarity": "cosine" }""", "'text'")]
    [InlineData("""{ "type": "autoEmbed", "path": "text", "model": "voyage-4-lite", "numDimensions": 256, "similarity": "cosine" }""", "'voyage-4-lite'; expected 'voyage-4'")]
    [InlineData("""{ "type": "autoEmbed", "path": "text", "model": "voyage-4", "numDimensions": 512, "similarity": "cosine" }""", "512 dimensions; expected 256")]
    [InlineData("""{ "type": "autoEmbed", "path": "text", "model": "voyage-4", "similarity": "cosine" }""", "default dimensions; expected 256")]
    [InlineData("""{ "type": "autoEmbed", "path": "text", "model": "voyage-4", "numDimensions": 256 }""", "'default'; expected 'cosine'")]
    public void AnIndexThatDiffersIsRefused(string field, string says)
    {
        MongoDBIndexComparison comparison = VectorSearchIndexEquivalence.Compare(
            BsonDocument.Parse($$"""{ "fields": [{{field}}] }"""), Definition(dimensions: 256, similarity: "cosine"));

        Assert.Contains(says, Assert.Single(comparison.Mismatches), StringComparison.Ordinal);
    }

    [Fact]
    public void WhatIsNotAskedForIsNotCompared()
    {
        BsonDocument existing = BsonDocument.Parse(
            """
            { "fields": [{ "type": "autoEmbed", "path": "text", "model": "voyage-4", "numDimensions": 512,
                           "similarity": "euclidean", "quantization": "scalar" }] }
            """);

        Assert.True(VectorSearchIndexEquivalence.Compare(existing, Definition()).IsCompatible);
    }

    [Fact]
    public void AnIndexOfTheApplicationsVectorsIsNotTakenForOneThatEmbeds()
    {
        MongoDBIndexComparison comparison = VectorSearchIndexEquivalence.Compare(
            BsonDocument.Parse($$"""{ "fields": [{{Field}}] }"""), new MongoDBVectorSearchIndexDefinition("v", "text", 3));

        Assert.False(comparison.IsCompatible);
    }

    private static MongoDBVectorSearchIndexDefinition Definition(
        int? dimensions = null, string? similarity = null, IReadOnlyList<string>? filterFieldPaths = null) =>
        new("v", "text", dimensions, similarity, filterFieldPaths, autoEmbedModel: "voyage-4");
}
