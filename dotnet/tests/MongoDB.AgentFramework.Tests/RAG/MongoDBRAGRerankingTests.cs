using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Covers native reranking (<c>$rerank</c>) end-to-end through <see cref="MongoDBRAGProvider.SearchAsync"/>:
/// pipeline shape per search mode, result mapping (rerank score plus the preserved retrieval score in
/// <see cref="MongoDBRAGResult.ScoreDetails"/>), the proactive MongoDB 9.0+ capability gate, and the clear
/// <see cref="MongoDBCapabilityException"/> mapping of recognized server rejections (self-managed/Atlas Local
/// deployments, or Atlas with Native Reranking disabled in Project Settings).
/// </summary>
/// <remarks>
/// Atlas Local rejects <c>$rerank</c> (code 40324), so the server can never return reranked output; <c>latest</c> reports
/// version 9.x but 8.3.2 does not. Tests that need canned reranked documents, a canned rejection or a pinned <c>buildInfo</c> run on
/// <see cref="RerankServerState"/> (the one RAG server double, no Docker); the Hybrid pipeline-shape tests and the
/// tests the real server can answer are in <see cref="MongoDBRAGRerankingRealServerTests"/>.
/// </remarks>
public sealed class MongoDBRAGRerankingTests
{
    private static BsonDocument RerankedChunk(string id, string text, double rerankScore, double retrievalScore) =>
        new()
        {
            { "_id", id },
            { "text", text },
            { "_ragScore", rerankScore },
            {
                "_ragScoreDetails",
                new BsonDocument
                {
                    { "retrievalScore", retrievalScore },
                    { "rerankScore", rerankScore },
                    { "rerankModel", "rerank-2.5" },
                }
            },
        };

    [Fact]
    public async Task RerankingSurfacesTheRerankScoreAndPreservesTheRetrievalScoreInDetails()
    {
        var state = new RerankServerState
        {
            BuildInfoResult = new BsonDocument("version", "9.0.0"),
            // The reranker reorders: chunk-2's retrieval score was lower, but its rerank score wins.
            Results =
            [
                RerankedChunk("chunk-2", "Second by retrieval, first by relevance.", rerankScore: 0.95, retrievalScore: 0.61),
                RerankedChunk("chunk-1", "First by retrieval, second by relevance.", rerankScore: 0.72, retrievalScore: 0.88),
            ],
        };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            EnableReranking = true,
            RerankCandidateCount = 40,
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        IReadOnlyList<MongoDBRAGResult> results = await provider.SearchAsync("blue widgets");

        Assert.Equal(2, results.Count);
        Assert.Equal("chunk-2", results[0].Id);
        // Score is the rerank score; the retrieval score survives in ScoreDetails.
        Assert.Equal(0.95, results[0].Score);
        Assert.Equal(0.95, results[0].RerankScore);
        Assert.Equal(0.61, results[0].ScoreDetails!["retrievalScore"].ToDouble());
        Assert.Equal(0.95, results[0].ScoreDetails!["rerankScore"].ToDouble());
        Assert.Equal("rerank-2.5", results[0].ScoreDetails!["rerankModel"].AsString);
        Assert.Equal("chunk-1", results[1].Id);
        Assert.Equal(0.72, results[1].RerankScore);
        // Reserved aliases must never leak into the public raw document.
        Assert.False(results[0].RawDocument.Contains("_ragScore"));
        Assert.False(results[0].RawDocument.Contains("_ragScoreDetails"));
        Assert.False(results[0].RawDocument.Contains("_ragRetrievalScore"));
    }

    [Theory]
    [InlineData(MongoDBSearchMode.VectorAnn)]
    [InlineData(MongoDBSearchMode.FullText)]
    public async Task EverySupportedModeAppendsRerankAfterRetrievalAndNarrowsToTopK(MongoDBSearchMode mode)
    {
        var state = new RerankServerState
        {
            BuildInfoResult = new BsonDocument("version", "9.0.0"),
            Results = [RerankedChunk("chunk-1", "chunk", rerankScore: 0.9, retrievalScore: 0.7)],
        };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = mode,
            MaxResults = 5,
            EnableReranking = true,
            RerankModel = "rerank-3",
            RerankCandidateCount = 40,
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        await provider.SearchAsync("blue widgets");

        AssertRerankAfterRetrieval(state.AggregateStages, mode, expectedLimit: 5, expectedCandidates: 40, "rerank-3");
    }

    [Fact]
    public async Task RerankCandidateCountDefaultsToTopKWhileRetrievalInputsStillOverFetch()
    {
        var state = new RerankServerState { BuildInfoResult = new BsonDocument("version", "9.0.0") };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            MaxResults = 5,
            EnableReranking = true,
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        await provider.SearchAsync("blue widgets");

        BsonDocument vectorSearch = state.AggregateStages[0]["$vectorSearch"].AsBsonDocument;
        // $vectorSearch.limit is TopK (the effective rerank candidate count), but numCandidates keeps the
        // over-fetch heuristic default so the ANN pool feeding the reranker is 10x wider.
        Assert.Equal(5, vectorSearch["limit"].AsInt32);
        Assert.Equal(100, vectorSearch["numCandidates"].AsInt32);
        Assert.Equal(5, state.AggregateStages[2]["$rerank"]["numDocsToRerank"].AsInt32);
        // The default model is rerank-2.5, available on every Native Reranking tier.
        Assert.Equal("rerank-2.5", state.AggregateStages[2]["$rerank"]["model"].AsString);
    }

    [Fact]
    public async Task TheDefaultCandidatesFollowTheRerankCandidateCount()
    {
        var state = new RerankServerState { BuildInfoResult = new BsonDocument("version", "9.0.0") };
        MongoDBRAGProvider provider = CreateProvider(state, new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            MaxResults = 5,
            EnableReranking = true,
            RerankCandidateCount = 50,
        });

        await provider.SearchAsync("blue widgets");

        Assert.Equal(1000, state.AggregateStages[0]["$vectorSearch"]["numCandidates"].AsInt32);
    }

    [Fact]
    public async Task RerankingWidensAnnCandidatesToCoverTheRerankCandidateCount()
    {
        var state = new RerankServerState { BuildInfoResult = new BsonDocument("version", "9.0.0") };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            MaxResults = 5,
            NumCandidates = 30,
            EnableReranking = true,
            RerankCandidateCount = 50,
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        await provider.SearchAsync("blue widgets");

        BsonDocument vectorSearch = state.AggregateStages[0]["$vectorSearch"].AsBsonDocument;
        // $vectorSearch requires numCandidates >= limit; the provider widens numCandidates rather than sending
        // an invalid pipeline (limit 50 with numCandidates 30) to MongoDB.
        Assert.Equal(50, vectorSearch["limit"].AsInt32);
        Assert.Equal(50, vectorSearch["numCandidates"].AsInt32);
    }

    [Fact]
    public async Task RerankingKeepsTheMandatoryFilterInsideTheRetrievalStage()
    {
        var state = new RerankServerState { BuildInfoResult = new BsonDocument("version", "9.0.0") };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            EnableReranking = true,
            RerankCandidateCount = 40,
            MandatoryFilter = MongoDBRAGFilter.Equal("tenant_id", "tenant-a"),
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        await provider.SearchAsync("blue widgets");

        Assert.Equal(
            BsonDocument.Parse("""{"tenant_id":{"$eq":"tenant-a"}}"""),
            state.AggregateStages[0]["$vectorSearch"]["filter"].AsBsonDocument);
        Assert.DoesNotContain(state.AggregateStages, stage => stage.Contains("$match"));
    }

    [Fact]
    public async Task ValidateRerankCapabilityResultIsCachedForABoundedInterval()
    {
        var state = new RerankServerState { BuildInfoResult = new BsonDocument("version", "9.0.0") };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            EnableReranking = true,
        };
        var clock = new FakeTimeProvider();
        MongoDBRAGProvider provider = CreateProvider(state, options);
        provider.TimeProvider = clock;

        await provider.SearchAsync("first");
        // The clock only moves between sequential calls; the double answers at once.
        clock.Advance(TimeSpan.FromSeconds(10));
        await provider.SearchAsync("second");

        Assert.Equal(1, state.RunCommandCallCount);

        // Past the 30 s bound the result is stale and the next search checks again.
        clock.Advance(TimeSpan.FromSeconds(21));
        await provider.SearchAsync("third");

        Assert.Equal(2, state.RunCommandCallCount);

        await provider.ValidateRerankCapabilityAsync(refresh: true);

        Assert.Equal(3, state.RunCommandCallCount);
    }

    [Fact]
    public async Task ValidateRerankCapabilityRequiresRerankingToBeEnabled()
    {
        // The check fails before any server call, so a collection with no server behind it proves it: a call would
        // wait out the server selection timeout and fail differently.
        var provider = new MongoDBRAGProvider(
            LazyCollection.Create(),
            new RecordingEmbeddingGenerator(),
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn });

        MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.ValidateRerankCapabilityAsync());

        Assert.Contains(nameof(MongoDBRAGProviderOptions.EnableReranking), exception.Message);
        Assert.Null(exception.InnerException);
    }

    [Fact]
    public async Task ARecognizedRerankRejectionIsACapabilityErrorNotAGenericRetrievalFailure()
    {
        // Self-managed / Atlas Local deployments, or Atlas with Native Reranking disabled in Project Settings,
        // reject $rerank with "Unrecognized pipeline stage name" regardless of the reported server version; the
        // version gate cannot see that, so the server rejection must still map to a capability error.
        MongoCommandException failure = ServerErrors.CommandFailed(
            40324, "Unrecognized pipeline stage name: '$rerank'");
        var state = new RerankServerState
        {
            BuildInfoResult = new BsonDocument("version", "9.0.0"),
            AggregateException = failure,
        };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            EnableReranking = true,
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.SearchAsync("blue widgets"));

        Assert.Contains("$rerank", exception.Message);
        Assert.Contains("Atlas", exception.Message);
        Assert.Same(failure, exception.InnerException);
    }

    [Theory]
    [InlineData(115, "command not supported")]
    [InlineData(2, "Unknown stage: $RERANK is not enabled")]
    public async Task EveryOtherRecognizedRerankRejectionShapeIsACapabilityError(int code, string message)
    {
        // The code-only shape (115) and the message-only shape (an unrelated code whose text names rerank, in any case).
        MongoCommandException failure = ServerErrors.CommandFailed(code, message);
        var state = new RerankServerState
        {
            BuildInfoResult = new BsonDocument("version", "9.0.0"),
            AggregateException = failure,
        };
        MongoDBRAGProvider provider = CreateProvider(
            state,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn, EnableReranking = true });

        MongoDBCapabilityException exception = await Assert.ThrowsAsync<MongoDBCapabilityException>(
            () => provider.SearchAsync("blue widgets"));

        Assert.Same(failure, exception.InnerException);
    }

    [Fact]
    public async Task AnUnrelatedCommandFailureRemainsAGenericRetrievalFailure()
    {
        MongoCommandException failure = ServerErrors.CommandFailed(166, "some other command failure");
        var state = new RerankServerState
        {
            BuildInfoResult = new BsonDocument("version", "9.0.0"),
            AggregateException = failure,
        };
        var options = new MongoDBRAGProviderOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            EnableReranking = true,
        };
        MongoDBRAGProvider provider = CreateProvider(state, options);

        MongoDBRetrievalException exception = await Assert.ThrowsAsync<MongoDBRetrievalException>(
            () => provider.SearchAsync("blue widgets"));

        Assert.Same(failure, exception.InnerException);
    }

    /// <summary>
    /// Asserts the rerank stage follows the retrieval stage, carries the query, text path, candidate count and model,
    /// is followed by <c>$limit</c> of <paramref name="expectedLimit"/>, and that retrieval over-fetches to the
    /// candidate count. Shared with the real-server Hybrid test, which reads the same stages off the wire.
    /// </summary>
    internal static void AssertRerankAfterRetrieval(
        IReadOnlyList<BsonDocument> stages,
        MongoDBSearchMode mode,
        int expectedLimit,
        int expectedCandidates,
        string expectedModel)
    {
        int rerankIndex = stages.ToList().FindIndex(stage => stage.Contains("$rerank"));
        Assert.True(rerankIndex > 0, $"{mode} must place $rerank after the retrieval stage.");

        BsonDocument rerank = stages[rerankIndex]["$rerank"].AsBsonDocument;
        Assert.Equal("blue widgets", rerank["query"]["text"].AsString);
        Assert.Equal("text", rerank["path"].AsString);
        Assert.Equal(expectedCandidates, rerank["numDocsToRerank"].AsInt32);
        Assert.Equal(expectedModel, rerank["model"].AsString);

        Assert.Equal(new BsonDocument("$limit", expectedLimit), stages[rerankIndex + 1]);

        // The retrieval stage itself over-fetches to the rerank candidate count.
        int retrievalLimit = mode switch
        {
            MongoDBSearchMode.VectorAnn => stages[0]["$vectorSearch"]["limit"].AsInt32,
            _ => stages[1]["$limit"].AsInt32,
        };
        Assert.Equal(expectedCandidates, retrievalLimit);
    }

    private static MongoDBRAGProvider CreateProvider(
        RerankServerState state,
        MongoDBRAGProviderOptions options)
    {
        // The double has no search indexes to list, which an empty result would otherwise do.
        options.DiagnoseEmptySearch = false;
        return options.SearchMode == MongoDBSearchMode.FullText
            ? new MongoDBRAGProvider(RerankCollectionProxy.Create(state), embeddingGenerator: null, options)
            : new MongoDBRAGProvider(
                RerankCollectionProxy.Create(state),
                new RecordingEmbeddingGenerator(),
                options);
    }
}
