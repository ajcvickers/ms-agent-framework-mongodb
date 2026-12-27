using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Observability;
using MongoDB.Bson;
using MongoDB.Driver;
using static MongoDB.AgentFramework.Tests.RAG.RAGChunkDocuments;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// <see cref="MongoDBRetrieverOptions.DiagnoseEmptySearch"/> on a real Atlas Local server. A search against a missing
/// index returns nothing there (no error), which is the blind spot the option diagnoses. The only server state ever
/// replaced is an index listing (BUILDING, FAILED, not queryable, STALE but queryable, or empty as if the index vanished), and each use says what it simulates. Mirrors the
/// Memory provider's tests, plus the RAG-specific modes: FullText inspects the search index, HybridRrf both indexes
/// (vector first) with separate once-per-problem state per index kind.
/// </summary>
[Trait("Category", "Integration")]
[FreshDatabase("Its tests create, drop and list vector and search indexes.")]
public sealed class MongoDBRetrieverDiagnoseEmptySearchTests : RAGRealServerTestBase
{
    private const string List = "SearchIndexes.ListAsync";

    // Names no log message could contain by accident.
    private const string VecName = "diag_vec_zq7";
    private const string SearchName = "diag_txt_zq7";

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static MongoDBRetrieverOptions Options(
        MongoDBSearchMode mode,
        bool diagnose,
        TimeSpan? retrievalTimeout = null,
        string tenant = "tenant-a") =>
        new()
        {
            SearchMode = mode,
            VectorIndexName = VecName,
            SearchIndexName = SearchName,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", tenant),
            DiagnoseEmptySearch = diagnose,
            RetrievalTimeout = retrievalTimeout,
        };

    private static Func<IAsyncCursor<BsonDocument>, IAsyncCursor<BsonDocument>> Listing(params BsonDocument[] indexes) =>
        RAGIndexDocuments.Listing(indexes);

    private static BsonDocument IndexWithStatus(string name, string status, bool queryable) =>
        new()
        {
            { "name", name },
            { "type", name == SearchName ? "search" : "vectorSearch" },
            { "status", status },
            { "queryable", queryable },
        };

    private static List<RecordedLogEntry> Warnings(RecordingLogger<MongoDBRetriever> logger) =>
        [.. logger.Entries.Where(entry => entry.Level == LogLevel.Warning)];

    // Without the operation's own completion entry, which is Debug too.
    private static List<RecordedLogEntry> DiagnosisDebug(RecordingLogger<MongoDBRetriever> logger) =>
        [.. logger.Entries.Where(entry => entry.Level == LogLevel.Debug &&
            !entry.Message.StartsWith("MongoDB operation completed.", StringComparison.Ordinal))];

    private static void AssertNoIndexName(RecordingLogger<MongoDBRetriever> logger)
    {
        foreach (RecordedLogEntry entry in logger.Entries)
        {
            foreach (string name in new[] { VecName, SearchName })
            {
                Assert.DoesNotContain(name, entry.Message, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(name, entry.Exception?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, object?> pair in entry.State)
                {
                    Assert.DoesNotContain(name, pair.Key, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(name, pair.Value?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    /// <summary>A provider over <paramref name="injector"/> (when given); the FullText constructor takes no embeddings.</summary>
    private MongoDBRetriever Make(
        MongoDBRetrieverOptions options,
        FaultInjector? injector = null,
        RecordingLogger<MongoDBRetriever>? logger = null,
        TimeProvider? clock = null)
    {
        IMongoCollection<BsonDocument> collection = injector?.Collection ?? Collection;
        if (options.SearchMode != MongoDBSearchMode.FullText)
        {
            return CreateProvider(options, collection: collection, clock: clock, logger: logger);
        }

        var provider = new MongoDBRetriever(collection, embeddingGenerator: null, options, logger);
        if (clock is not null)
        {
            provider.TimeProvider = clock;
        }

        return provider;
    }

    /// <summary>
    /// One tenant-a chunk, seeded before a real vector index exists; waits until the plain provider (option off, so its
    /// polling never makes a listing call the diagnosing provider's counts would have to account for) finds it.
    /// </summary>
    private async Task SeedAndProvisionVectorAsync()
    {
        await SeedAsync(Chunk("c1"));
        await ProvisionAsync(VectorDefinition(VecName), null);
        MongoDBRetriever plain = Make(Options(MongoDBSearchMode.VectorEnn, diagnose: false));
        await RAGSearchHelpers.SearchUntilCountAsync(plain, "blue", 1, Deadline);
    }

    [Fact(Timeout = 60_000)]
    [Trait("Category", "integration-rag")]
    public async Task MissingVectorIndexWarnsOnceAndNeverNamesTheIndex()
    {
        var injector = FaultInjector.Over(Collection);
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.VectorEnn, diagnose: true), injector, logger);

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(1, injector.CallCount(List));
        RecordedLogEntry warning = Assert.Single(Warnings(logger));
        Assert.Contains("vector search index", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not found", warning.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Single(Warnings(logger));
        AssertNoIndexName(logger);
    }

    [Fact(Timeout = 60_000)]
    [Trait("Category", "integration-rag")]
    public async Task MissingAnnVectorIndexListsOnceAndWarnsOnce()
    {
        var injector = FaultInjector.Over(Collection);
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.VectorAnn, diagnose: true), injector, logger);

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(1, injector.CallCount(List));
        RecordedLogEntry warning = Assert.Single(Warnings(logger));
        Assert.Contains("vector search index", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not found", warning.Message, StringComparison.OrdinalIgnoreCase);
        AssertNoIndexName(logger);
    }

    [Fact(Timeout = 60_000)]
    [Trait("Category", "integration-rag")]
    public async Task AFailedInspectionLeavesTheRememberedProblemAlone()
    {
        // Call 1 is real (the index is missing, one warning). Call 2 fails (swallowed). Call 3 is real and the index is
        // still missing: the problem was remembered across the failed inspection, so there is no second warning.
        var injector = FaultInjector.Over(Collection)
            .FailBefore(List, 2, ServerErrors.CommandFailed(11600, "InterruptedAtShutdown", "interrupted"));
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.VectorEnn, diagnose: true), injector, logger);

        Assert.Empty(await provider.SearchAsync("blue"));
        Assert.Single(Warnings(logger));

        Assert.Empty(await provider.SearchAsync("blue"));
        Assert.Equal(2, injector.CallCount(List));
        Assert.Single(Warnings(logger));

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(3, injector.CallCount(List));
        Assert.Single(Warnings(logger));
        Assert.Single(DiagnosisDebug(logger));
        AssertNoIndexName(logger);
    }

    [Fact(Timeout = 60_000)]
    [Trait("Category", "integration-rag")]
    public async Task AMissingIndexWarnsWithoutBeingAskedFor()
    {
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            new MongoDBRetrieverOptions
            {
                SearchMode = MongoDBSearchMode.VectorEnn,
                VectorIndexName = VecName,
                MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
            },
            logger: logger);

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Contains("not found", Assert.Single(Warnings(logger)).Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Timeout = 60_000)]
    [Trait("Category", "integration-rag")]
    public async Task OptionOffMakesNoListingCallAndNoWarning()
    {
        var injector = FaultInjector.Over(Collection);
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.VectorEnn, diagnose: false), injector, logger);

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(0, injector.CallCount(List));
        Assert.Empty(Warnings(logger));
    }

    [Fact(Timeout = 120_000)]
    [Trait("Category", "integration-rag")]
    public async Task HealthyIndexWithAnEmptyScopeListsOnceAndDoesNotWarn()
    {
        await SeedAndProvisionVectorAsync();
        var injector = FaultInjector.Over(Collection);
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.VectorEnn, diagnose: true, tenant: "nobody"), injector, logger);

        // The control document is searchable (SeedAndProvisionVectorAsync), so nothing for this tenant is genuine.
        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(1, injector.CallCount(List));
        Assert.Empty(Warnings(logger));
    }

    [Fact(Timeout = 120_000)]
    [Trait("Category", "integration-rag")]
    public async Task ASearchThatFindsResultsMakesNoListingCall()
    {
        await SeedAndProvisionVectorAsync();
        var injector = FaultInjector.Over(Collection);
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.VectorEnn, diagnose: true), injector, logger);

        Assert.Single(await provider.SearchAsync("blue"));

        Assert.Equal(0, injector.CallCount(List));
        Assert.Empty(Warnings(logger));
    }

    [Theory(Timeout = 60_000)]
    [Trait("Category", "integration-rag")]
    // Simulates an index still being built: the server reports BUILDING and not queryable.
    [InlineData("BUILDING", false, "not yet queryable")]
    // Simulates an index the server reports READY but not yet queryable.
    [InlineData("READY", false, "not yet queryable")]
    // Simulates an index whose build failed.
    [InlineData("FAILED", false, "failed")]
    // Simulates a STALE index that is not queryable.
    [InlineData("STALE", false, "not yet queryable")]
    public async Task AnIndexThatIsNotQueryableWarnsAccordingToItsState(string status, bool queryable, string expected)
    {
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult(List, 1, Listing(IndexWithStatus(VecName, status, queryable)));
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.VectorEnn, diagnose: true), injector, logger);

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(1, injector.CallCount(List));
        RecordedLogEntry warning = Assert.Single(Warnings(logger));
        Assert.Contains(expected, warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("vector search index", warning.Message, StringComparison.OrdinalIgnoreCase);
        AssertNoIndexName(logger);
    }

    [Fact(Timeout = 120_000)]
    [Trait("Category", "integration-rag")]
    public async Task ARegressionWarnsAgainAfterTheIndexWasObservedHealthy()
    {
        var injector = FaultInjector.Over(Collection);
        // Call 1 is real (the index is missing), call 2 is real (healthy). Call 3 simulates the index having vanished
        // again, as if dropped by someone else.
        injector.ReplaceResult(List, 3, Listing());
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.VectorEnn, diagnose: true), injector, logger);

        Assert.Empty(await provider.SearchAsync("blue"));
        Assert.Single(Warnings(logger));

        // Created through the uninstrumented collection so its own listing calls don't shift the numbering above.
        await ProvisionAsync(VectorDefinition(VecName), null);
        Assert.Empty(await provider.SearchAsync("blue"));
        Assert.Single(Warnings(logger));

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(3, injector.CallCount(List));
        Assert.Equal(2, Warnings(logger).Count);
    }

    [Fact(Timeout = 60_000)]
    [Trait("Category", "integration-rag")]
    public async Task AFailedInspectionNeverChangesTheSearchOutcome()
    {
        var injector = FaultInjector.Over(Collection)
            .FailBefore(List, 1, ServerErrors.CommandFailed(13, "Unauthorized", "not authorized"));
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.VectorEnn, diagnose: true), injector, logger);

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(1, injector.CallCount(List));
        Assert.Empty(Warnings(logger));
        RecordedLogEntry debug = Assert.Single(DiagnosisDebug(logger));
        Assert.Contains("could not inspect", debug.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MongoDBIndexPrivilegeException", debug.Message, StringComparison.Ordinal);
        Assert.Contains("code 13", debug.Message, StringComparison.Ordinal);
        Assert.Contains(debug.State, pair => pair.Key == "Reason");
        AssertNoIndexName(logger);
    }

    public static TheoryData<string> OtherInspectionFailures() => new() { "command", "timeout" };

    [Theory(Timeout = 60_000)]
    [Trait("Category", "integration-rag")]
    [MemberData(nameof(OtherInspectionFailures))]
    public async Task OtherInspectionFailuresAreSwallowedToo(string kind)
    {
        // A non-privilege server failure maps to MongoDBCapabilityException; a driver TimeoutException (no server could
        // be selected) is not a MongoException at all, and maps to MongoDBUnavailableException.
        Exception failure = kind == "command"
            ? ServerErrors.CommandFailed(11600, "InterruptedAtShutdown", "interrupted")
            : new TimeoutException("simulated server selection timeout");
        var injector = FaultInjector.Over(Collection).FailBefore(List, 1, failure);
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.VectorEnn, diagnose: true), injector, logger);

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(1, injector.CallCount(List));
        Assert.Empty(Warnings(logger));
        RecordedLogEntry debug = Assert.Single(DiagnosisDebug(logger));
        Assert.Contains("could not inspect", debug.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(kind == "command" ? "MongoDBCapabilityException (code 11600)" : "MongoDBUnavailableException", debug.Message);
        AssertNoIndexName(logger);
    }

    [Fact(Timeout = 60_000)]
    [Trait("Category", "integration-rag")]
    public async Task AQueryableIndexIsHealthyWhateverItsStatus()
    {
        var injector = FaultInjector.Over(Collection);
        // Simulates a STALE index that is still queryable: it answers queries, so an empty result is not its fault.
        injector.ReplaceResult(List, 1, Listing(IndexWithStatus(VecName, "STALE", queryable: true)));
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.VectorEnn, diagnose: true), injector, logger);

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(1, injector.CallCount(List));
        Assert.Empty(Warnings(logger));
    }

    [Fact(Timeout = 60_000)]
    [Trait("Category", "integration-rag")]
    public async Task AChangeOfProblemWarnsAgainAndSoDoesGoingBack()
    {
        var injector = FaultInjector.Over(Collection);
        // Call 1 is real (missing). Call 2 simulates an index that is building, call 3 is real (missing again).
        injector.ReplaceResult(List, 2, Listing(IndexWithStatus(VecName, "BUILDING", queryable: false)));
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.VectorEnn, diagnose: true), injector, logger);

        await provider.SearchAsync("blue");
        await provider.SearchAsync("blue");
        await provider.SearchAsync("blue");

        Assert.Equal(3, injector.CallCount(List));
        List<RecordedLogEntry> warnings = Warnings(logger);
        Assert.Equal(3, warnings.Count);
        Assert.Contains("not found", warnings[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not yet queryable", warnings[1].Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not found", warnings[2].Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Timeout = 120_000)]
    [Trait("Category", "integration-rag")]
    public async Task AHitForgetsTheProblemSoALaterDropWarnsAgain()
    {
        var injector = FaultInjector.Over(Collection);
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.VectorEnn, diagnose: true), injector, logger);
        Assert.Empty(await provider.SearchAsync("blue"));
        Assert.Single(Warnings(logger));

        // The index appears and searches find results, so no empty search ever sees it healthy.
        await SeedAndProvisionVectorAsync();
        Assert.Single(await provider.SearchAsync("blue"));
        Assert.Equal(1, injector.CallCount(List));

        // The index is dropped for real and the same warning is due again.
        await Collection.SearchIndexes.DropOneAsync(VecName);
        await RAGSearchHelpers.WaitForIndexAbsentAsync(Collection, VecName, Deadline);
        // Observed on Atlas Local 9.0.9 (mongot 1.80.0): a dropped vector index keeps answering searches for about a second
        // after it leaves the listing (8.3.2 stopped at once). Wait, with a plain provider (option off, so no listing call
        // or warning is added to the counts below), until a search really finds nothing.
        {
            MongoDBRetriever plain = Make(Options(MongoDBSearchMode.VectorEnn, diagnose: false));
            DateTime stop = DateTime.UtcNow + Deadline;
            while ((await plain.SearchAsync("blue")).Count > 0)
            {
                Assert.True(DateTime.UtcNow < stop, "The dropped vector index still answered searches after 30 s.");
                await Task.Delay(TimeSpan.FromMilliseconds(250));
            }
        }

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(2, injector.CallCount(List));
        Assert.Equal(2, Warnings(logger).Count);
    }

    [Fact(Timeout = 60_000)]
    [Trait("Category", "integration-rag")]
    public async Task AFailureReportedAfterCancellationIsStillCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        // The listing completes, then the caller cancels and the call fails with a driver error, as a cancelled socket
        // operation can surface: the search must report the cancellation, not an empty success.
        var injector = FaultInjector.Over(Collection).OnCallCompleted(List, 1, () =>
        {
            cancellation.Cancel();
            throw ServerErrors.CommandFailed(11600, "InterruptedAtShutdown", "interrupted");
        });
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.VectorEnn, diagnose: true), injector);

        Exception cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.SearchAsync("blue", cancellation.Token));

        ExceptionChain.AssertNoTimeout(cancelled);
        Assert.Equal(1, injector.CallCount(List));
    }

    [Fact(Timeout = 60_000)]
    [Trait("Category", "integration-rag")]
    public async Task AFailureReportedAfterTheDeadlineIsStillTheTimeout()
    {
        var clock = new FakeTimeProvider();
        // The listing has completed when the clock passes the deadline and the call then fails with a driver error.
        var injector = FaultInjector.Over(Collection).OnCallCompleted(List, 1, () =>
        {
            clock.Advance(TimeSpan.FromSeconds(31));
            throw ServerErrors.CommandFailed(11600, "InterruptedAtShutdown", "interrupted");
        });
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.VectorEnn, diagnose: true, retrievalTimeout: TimeSpan.FromSeconds(30)),
            injector,
            clock: clock);

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => provider.SearchAsync("blue"));
        Assert.Equal(1, injector.CallCount(List));
    }

    [Fact(Timeout = 60_000)]
    [Trait("Category", "integration-rag")]
    public async Task CancellationDuringTheInspectionPropagates()
    {
        var injector = FaultInjector.Over(Collection).Hang(List, 1);
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.VectorEnn, diagnose: true), injector);
        using var cancellation = new CancellationTokenSource();

        Task<IReadOnlyList<MongoDBSearchResult>> search = provider.SearchAsync("blue", cancellation.Token);
        await injector.WaitUntilReachedAsync(List, 1, search);
        cancellation.Cancel();

        Exception cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);
        ExceptionChain.AssertNoTimeout(cancelled);
    }

    [Fact(Timeout = 60_000)]
    [Trait("Category", "integration-rag")]
    public async Task TheRetrievalDeadlineCoversTheInspection()
    {
        var clock = new FakeTimeProvider();
        var injector = FaultInjector.Over(Collection).Hang(List, 1);
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.VectorEnn, diagnose: true, retrievalTimeout: TimeSpan.FromSeconds(30)),
            injector,
            clock: clock);

        Task<IReadOnlyList<MongoDBSearchResult>> search = provider.SearchAsync("blue");
        // The real aggregate has finished and the search is parked in the hung listing call: only now move the clock.
        await injector.WaitUntilReachedAsync(List, 1, search);
        clock.Advance(TimeSpan.FromSeconds(31));

        MongoDBTimeoutException exception = await Assert.ThrowsAsync<MongoDBTimeoutException>(() => search);
        Assert.IsAssignableFrom<OperationCanceledException>(exception.InnerException);
    }

    // ---- FullText ----

    [Fact(Timeout = 60_000)]
    [Trait("Category", "integration-rag-search")]
    public async Task FullTextInspectsOnlyTheSearchIndex()
    {
        var injector = FaultInjector.Over(Collection);
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.FullText, diagnose: true), injector, logger);

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(1, injector.CallCount(List));
        RecordedLogEntry warning = Assert.Single(Warnings(logger));
        Assert.Contains("search index", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not found", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vector", warning.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Single(Warnings(logger));
        AssertNoIndexName(logger);
    }

    [Theory(Timeout = 60_000)]
    [Trait("Category", "integration-rag-search")]
    // Simulates a search index still being built.
    [InlineData("BUILDING", false, "not yet queryable")]
    // Simulates a search index whose build failed.
    [InlineData("FAILED", false, "failed")]
    public async Task FullTextWarnsAboutTheSearchIndexAccordingToItsState(string status, bool queryable, string expected)
    {
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult(List, 1, Listing(IndexWithStatus(SearchName, status, queryable)));
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.FullText, diagnose: true), injector, logger);

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(1, injector.CallCount(List));
        RecordedLogEntry warning = Assert.Single(Warnings(logger));
        Assert.Contains(expected, warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("search index", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vector", warning.Message, StringComparison.OrdinalIgnoreCase);
        AssertNoIndexName(logger);
    }

    [Theory(Timeout = 60_000)]
    [Trait("Category", "integration-rag-search")]
    [InlineData(13, "Unauthorized", "MongoDBIndexPrivilegeException (code 13)")]
    [InlineData(11600, "InterruptedAtShutdown", "MongoDBCapabilityException (code 11600)")]
    public async Task FullTextInspectionFailureIsSwallowedAndDoesNotChangeTheOutcome(
        int code, string codeName, string expectedReason)
    {
        var injector = FaultInjector.Over(Collection)
            .FailBefore(List, 1, ServerErrors.CommandFailed(code, codeName, "simulated"));
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.FullText, diagnose: true), injector, logger);

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(1, injector.CallCount(List));
        Assert.Empty(Warnings(logger));
        RecordedLogEntry debug = Assert.Single(DiagnosisDebug(logger));
        Assert.Contains("could not inspect the search index", debug.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedReason, debug.Message, StringComparison.Ordinal);
        AssertNoIndexName(logger);
    }

    [Fact(Timeout = 120_000)]
    [Trait("Category", "integration-rag-search")]
    public async Task FullTextHealthyIndexWithAnEmptyScopeListsOnceAndDoesNotWarn()
    {
        await SeedAsync(Chunk("c1"));
        await ProvisionAsync(null, SearchDefinition(SearchName));
        MongoDBRetriever plain = Make(Options(MongoDBSearchMode.FullText, diagnose: false));
        await RAGSearchHelpers.SearchUntilCountAsync(plain, "blue", 1, Deadline);
        var injector = FaultInjector.Over(Collection);
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.FullText, diagnose: true, tenant: "nobody"), injector, logger);

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(1, injector.CallCount(List));
        Assert.Empty(Warnings(logger));
    }

    // ---- HybridRrf ----

    /// <summary>
    /// Real vector and search indexes on an empty collection and a diagnosing provider whose capability cache is warm
    /// (a clock that never moves keeps it warm), so the next empty search makes exactly the diagnosis' two listings:
    /// the vector one, then the search one. Returns the listing calls made so far; rules are registered after this and
    /// before the first search.
    /// </summary>
    private async Task<(MongoDBRetriever Provider, FaultInjector Injector, RecordingLogger<MongoDBRetriever> Logger, int Before)>
        HybridAsync()
    {
        await ProvisionAsync(VectorDefinition(VecName), SearchDefinition(SearchName));
        var injector = FaultInjector.Over(Collection);
        var logger = new RecordingLogger<MongoDBRetriever>();
        MongoDBRetriever provider = Make(
            Options(MongoDBSearchMode.HybridRrf, diagnose: true), injector, logger, new FakeTimeProvider());
        await provider.ValidateHybridSearchCapabilityAsync();
        return (provider, injector, logger, injector.CallCount(List));
    }

    [Fact(Timeout = 120_000)]
    [Trait("Category", "integration-rag-hybrid")]
    public async Task HybridWarnsPerIndexKindIndependently()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        // Both real indexes exist and are queryable; the search index's listing is then replaced (a FAILED build can't
        // be produced on demand) so only the search kind has a problem.
        (MongoDBRetriever provider, FaultInjector injector, RecordingLogger<MongoDBRetriever> logger, int before) =
            await HybridAsync();
        injector.ReplaceResult(List, before + 2,
            Listing(IndexWithStatus(SearchName, "FAILED", queryable: false))); // simulates a failed search-index build

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(before + 2, injector.CallCount(List));
        RecordedLogEntry warning = Assert.Single(Warnings(logger));
        Assert.Contains("search index", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vector", warning.Message, StringComparison.OrdinalIgnoreCase);
        AssertNoIndexName(logger);
    }

    [Fact(Timeout = 120_000)]
    [Trait("Category", "integration-rag-hybrid")]
    public async Task HybridWarnsOncePerKindVectorFirstAndKeepsSeparateState()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        (MongoDBRetriever provider, FaultInjector injector, RecordingLogger<MongoDBRetriever> logger, int before) =
            await HybridAsync();
        // Two empty searches, each listing the vector index then the search index. Both listings are replaced with a
        // different problem per kind: the vector index BUILDING, the search index FAILED (simulated listings).
        for (int search = 0; search < 2; search++)
        {
            injector.ReplaceResult(List, before + (search * 2) + 1,
                Listing(IndexWithStatus(VecName, "BUILDING", queryable: false))); // simulates a building vector index
            injector.ReplaceResult(List, before + (search * 2) + 2,
                Listing(IndexWithStatus(SearchName, "FAILED", queryable: false))); // simulates a failed search index
        }

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(before + 2, injector.CallCount(List));
        List<RecordedLogEntry> warnings = Warnings(logger);
        Assert.Equal(2, warnings.Count);
        Assert.Contains("vector search index", warnings[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not yet queryable", warnings[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vector", warnings[1].Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("search index", warnings[1].Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", warnings[1].Message, StringComparison.OrdinalIgnoreCase);

        // The same two problems again: each kind remembers its own, so nothing new is logged. One shared state would
        // flip between the two problems and warn every time.
        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(before + 4, injector.CallCount(List));
        Assert.Equal(2, Warnings(logger).Count);
        AssertNoIndexName(logger);
    }

    [Fact(Timeout = 120_000)]
    [Trait("Category", "integration-rag-hybrid")]
    public async Task HybridAFailedVectorInspectionDoesNotSkipTheSearchInspection()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        (MongoDBRetriever provider, FaultInjector injector, RecordingLogger<MongoDBRetriever> logger, int before) =
            await HybridAsync();
        // The vector listing fails (swallowed); the search listing that follows is replaced with a FAILED build, which
        // a real server can't be made to report on demand.
        injector.FailBefore(List, before + 1, ServerErrors.CommandFailed(11600, "InterruptedAtShutdown", "interrupted"));
        injector.ReplaceResult(List, before + 2,
            Listing(IndexWithStatus(SearchName, "FAILED", queryable: false))); // simulates a failed search-index build

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(before + 2, injector.CallCount(List));
        RecordedLogEntry warning = Assert.Single(Warnings(logger));
        Assert.Contains("search index", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vector", warning.Message, StringComparison.OrdinalIgnoreCase);
        AssertNoIndexName(logger);
    }

    [Fact(Timeout = 180_000)]
    [Trait("Category", "integration-rag-hybrid")]
    public async Task HybridHitForgetsBothProblemsSoLaterOnesWarnAgain()
    {
        await TestServerVersion.SkipWithoutRankFusionAsync();
        (MongoDBRetriever provider, FaultInjector injector, RecordingLogger<MongoDBRetriever> logger, int before) =
            await HybridAsync();
        // The first and third searches (empty) list two indexes each; the second finds a document and lists nothing.
        foreach (int first in new[] { before + 1, before + 3 })
        {
            injector.ReplaceResult(List, first,
                Listing(IndexWithStatus(VecName, "BUILDING", queryable: false))); // simulates a building vector index
            injector.ReplaceResult(List, first + 1,
                Listing(IndexWithStatus(SearchName, "FAILED", queryable: false))); // simulates a failed search index
        }

        Assert.Empty(await provider.SearchAsync("blue"));
        Assert.Equal(2, Warnings(logger).Count);

        // A document arrives after both indexes exist; the plain provider (own cache, uninstrumented collection) waits
        // until the indexes have caught up.
        MongoDBRetriever plain = Make(Options(MongoDBSearchMode.HybridRrf, diagnose: false));
        await Collection.InsertOneAsync(Chunk("c1"));
        await RAGSearchHelpers.SearchUntilCountAsync(plain, "blue", 1, Deadline);

        Assert.Single(await provider.SearchAsync("blue"));
        Assert.Equal(before + 2, injector.CallCount(List));
        Assert.Equal(2, Warnings(logger).Count);

        await Collection.DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);
        await RAGSearchHelpers.SearchUntilCountAsync(plain, "blue", 0, Deadline);

        Assert.Empty(await provider.SearchAsync("blue"));

        Assert.Equal(before + 4, injector.CallCount(List));
        Assert.Equal(4, Warnings(logger).Count);
        AssertNoIndexName(logger);
    }
}
