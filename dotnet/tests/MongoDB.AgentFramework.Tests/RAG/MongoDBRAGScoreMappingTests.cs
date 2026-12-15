using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// The score-mapping tests that need a pipeline-produced score the real server cannot be made to return: a missing,
/// non-numeric or non-finite <c>_ragScore</c> or <c>rerankScore</c>, a numeric BSON type other than double, and
/// <c>scoreDetails</c> without a <c>rerankScore</c>. Result mapping is private to <see cref="MongoDBRAGProvider"/>, so
/// the canned aggregate result comes from <see cref="RerankServerState"/>, the one RAG server double (built for
/// <c>$rerank</c>, which Atlas Local rejects, R-050; its use here is approved, L-071). Mapping tests for stored document shapes the server can hold
/// (every <c>_id</c> type, an unsupported <c>_id</c>, a non-string text field, odd source fields) run on the real server
/// in <see cref="MongoDBRAGMappingRealServerTests"/>.
/// </summary>
public sealed class MongoDBRAGScoreMappingTests
{
    [Fact]
    public async Task MissingRagScoreFieldIsAMappingError()
    {
        MongoDBMappingException exception = await SearchAsync(
            new BsonDocument { { "_id", "chunk-1" }, { "text", "chunk" } });

        Assert.Contains("_ragScore", exception.Message);
        Assert.Contains("missing", exception.Message);
    }

    [Fact]
    public async Task NonNumericRagScoreIsAMappingError()
    {
        MongoDBMappingException exception = await SearchAsync(
            new BsonDocument { { "_id", "chunk-1" }, { "text", "chunk" }, { "_ragScore", "not-a-number" } });

        Assert.Contains("numeric", exception.Message);
    }

    [Fact]
    public async Task NonFiniteRagScoreIsAMappingError()
    {
        MongoDBMappingException exception = await SearchAsync(
            new BsonDocument { { "_id", "chunk-1" }, { "text", "chunk" }, { "_ragScore", double.NaN } });

        Assert.Contains("finite", exception.Message);
    }

    [Theory]
    [InlineData("int32", 7.0)]
    [InlineData("int64", 7.0)]
    [InlineData("decimal", 7.0)]
    [InlineData("double", 7.5)]
    public async Task EveryNumericBsonTypeIsAcceptedAsTheScoreAndTheRerankScore(string kind, double expected)
    {
        // $meta scores come back as double, but the mapping tolerates the other numeric BSON types; each must map to the same number.
        IReadOnlyList<MongoDBRAGResult> results = await SearchOkAsync(
            new BsonDocument
            {
                { "_id", "chunk-1" },
                { "text", "chunk" },
                { "_ragScore", Numeric(kind) },
                { "_ragScoreDetails", new BsonDocument("rerankScore", Numeric(kind)) },
            });

        MongoDBRAGResult result = Assert.Single(results);
        Assert.Equal(expected, result.Score);
        Assert.Equal(expected, result.RerankScore);
    }

    [Fact]
    public async Task ScoreDetailsWithoutARerankScoreMapToANullRerankScore()
    {
        // The $rankFusion shape: raw scoreDetails with no rerankScore.
        MongoDBRAGResult result = Assert.Single(await SearchOkAsync(
            new BsonDocument
            {
                { "_id", "chunk-1" },
                { "text", "chunk" },
                { "_ragScore", 0.5 },
                { "_ragScoreDetails", new BsonDocument("value", 1.0) },
            }));

        Assert.Null(result.RerankScore);
        Assert.NotNull(result.ScoreDetails);
    }

    [Fact]
    public async Task NonNumericRerankScoreIsAMappingError()
    {
        MongoDBMappingException exception = await SearchAsync(
            new BsonDocument
            {
                { "_id", "chunk-1" },
                { "text", "chunk" },
                { "_ragScore", 0.5 },
                { "_ragScoreDetails", new BsonDocument("rerankScore", "high") },
            });

        Assert.Contains("rerankScore", exception.Message);
        Assert.Contains("numeric", exception.Message);
    }

    [Fact]
    public async Task NonFiniteRerankScoreIsAMappingError()
    {
        MongoDBMappingException exception = await SearchAsync(
            new BsonDocument
            {
                { "_id", "chunk-1" },
                { "text", "chunk" },
                { "_ragScore", 0.5 },
                { "_ragScoreDetails", new BsonDocument("rerankScore", double.PositiveInfinity) },
            });

        Assert.Contains("rerankScore", exception.Message);
        Assert.Contains("finite", exception.Message);
    }

    private static BsonValue Numeric(string kind) => kind switch
    {
        "int32" => 7,
        "int64" => 7L,
        "decimal" => new Decimal128(7),
        _ => 7.5,
    };

    private static async Task<IReadOnlyList<MongoDBRAGResult>> SearchOkAsync(BsonDocument result)
    {
        var provider = new MongoDBRAGProvider(
            RerankCollectionProxy.Create(new RerankServerState { Results = [result] }),
            new RecordingEmbeddingGenerator(),
            3,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn });

        return await provider.SearchAsync("query");
    }

    private static Task<MongoDBMappingException> SearchAsync(BsonDocument result)
    {
        var provider = new MongoDBRAGProvider(
            RerankCollectionProxy.Create(new RerankServerState { Results = [result] }),
            new RecordingEmbeddingGenerator(),
            3,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn });

        return Assert.ThrowsAsync<MongoDBMappingException>(() => provider.SearchAsync("query"));
    }
}
