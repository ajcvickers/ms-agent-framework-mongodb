using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Observability;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// <see cref="MongoDBMemoryProviderOptions.DiagnoseEmptySearch"/> on a real Atlas Local server. A search against a
/// missing index returns nothing there (no error), which is the blind spot the option diagnoses. The only server state
/// ever replaced is an index listing (BUILDING or FAILED), and each use says what it simulates.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
[FreshDatabase("Its tests search against, create, drop and inspect a vector search index.")]
public sealed class MongoDBMemoryDiagnoseEmptySearchTests : MemoryRealServerTestBase
{
    private const string List = "SearchIndexes.ListAsync";

    // A name no log message could contain by accident.
    private const string DiagnosedIndex = "diag_idx_zq7";

    private static readonly MongoDBMemoryScope Scope = new() { ApplicationId = "app", UserId = "u" };
    private static readonly MongoDBMemoryScope EmptyScope = new() { ApplicationId = "app", UserId = "nobody" };

    private static MongoDBMemoryProviderOptions Options(bool diagnose, TimeSpan? retrievalTimeout = null) =>
        new()
        {
            VectorIndexName = DiagnosedIndex,
            NumCandidates = 10,
            DiagnoseEmptySearch = diagnose,
            RetrievalTimeout = retrievalTimeout,
        };

    private static Func<IAsyncCursor<BsonDocument>, IAsyncCursor<BsonDocument>> Listing(params BsonDocument[] indexes) =>
        real =>
        {
            real.Dispose();
            return new ListCursor<BsonDocument>(indexes);
        };

    private static BsonDocument IndexWithStatus(string status, bool queryable) =>
        MemoryIndexDocuments.ValidVectorIndex(
            DiagnosedIndex, "content_embedding", 3, status, queryable,
            "tenant_id", "application_id", "agent_id", "user_id", "session_id");

    private static List<RecordedLogEntry> Warnings(RecordingLogger<MongoDBMemoryProvider> logger) =>
        [.. logger.Entries.Where(entry => entry.Level == LogLevel.Warning)];

    // Without the operation's own completion entry, which is Debug too.
    private static List<RecordedLogEntry> DiagnosisDebug(RecordingLogger<MongoDBMemoryProvider> logger) =>
        [.. logger.Entries.Where(entry => entry.Level == LogLevel.Debug &&
            !entry.Message.StartsWith("MongoDB operation completed.", StringComparison.Ordinal))];

    private static void AssertNoIndexName(RecordingLogger<MongoDBMemoryProvider> logger)
    {
        foreach (RecordedLogEntry entry in logger.Entries)
        {
            Assert.DoesNotContain(DiagnosedIndex, entry.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(DiagnosedIndex, entry.Exception?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, object?> pair in entry.State)
            {
                Assert.DoesNotContain(DiagnosedIndex, pair.Key, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(DiagnosedIndex, pair.Value?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private async Task StoreAndWaitSearchableAsync()
    {
        // The plain provider (option off) creates the index and waits for the store to be searchable, so the polling
        // searches never make a listing call that the diagnosing provider's counts would have to account for.
        MongoDBMemoryProvider plain = CreateProvider(options: Options(diagnose: false));
        await PrepareAsync();
        await EnsureQueryableIndexAsync(plain);
        await plain.StoreAsync([new ChatMessage(ChatRole.User, "blue preference")], Scope);
        Assert.Single(await SearchUntilAsync(plain, "blue preference", Scope));
    }

    [Fact]
    public async Task MissingIndexWarnsOnceAndNeverNamesTheIndex()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        var logger = new RecordingLogger<MongoDBMemoryProvider>();
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection, options: Options(diagnose: true), logger: logger);

        Assert.Empty(await provider.SearchAsync("blue", Scope, maxResults: 5, exact: true));

        Assert.Equal(1, injector.CallCount(List));
        RecordedLogEntry warning = Assert.Single(Warnings(logger));
        Assert.Contains("not found", warning.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Empty(await provider.SearchAsync("blue", Scope, maxResults: 5, exact: true));

        Assert.Single(Warnings(logger));
        AssertNoIndexName(logger);
    }

    [Fact]
    public async Task AMissingIndexWarnsWithoutBeingAskedFor()
    {
        await PrepareAsync();
        var logger = new RecordingLogger<MongoDBMemoryProvider>();
        MongoDBMemoryProvider provider = CreateProvider(
            options: new MongoDBMemoryProviderOptions { VectorIndexName = DiagnosedIndex, NumCandidates = 10 },
            logger: logger);

        Assert.Empty(await provider.SearchAsync("blue", Scope, maxResults: 5, exact: true));

        Assert.Contains("not found", Assert.Single(Warnings(logger)).Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OptionOffMakesNoListingCallAndNoWarning()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        var logger = new RecordingLogger<MongoDBMemoryProvider>();
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection, options: Options(diagnose: false), logger: logger);

        Assert.Empty(await provider.SearchAsync("blue", Scope, maxResults: 5, exact: true));

        Assert.Equal(0, injector.CallCount(List));
        Assert.Empty(Warnings(logger));
    }

    [Fact]
    public async Task HealthyIndexWithAnEmptyScopeListsOnceAndDoesNotWarn()
    {
        await StoreAndWaitSearchableAsync();
        var injector = FaultInjector.Over(Collection);
        var logger = new RecordingLogger<MongoDBMemoryProvider>();
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection, options: Options(diagnose: true), logger: logger);

        // The control document is searchable (StoreAndWaitSearchableAsync), so nothing for this scope is genuine.
        Assert.Empty(await provider.SearchAsync("blue preference", EmptyScope, maxResults: 5, exact: true));

        Assert.Equal(1, injector.CallCount(List));
        Assert.Empty(Warnings(logger));
    }

    [Fact]
    public async Task ASearchThatFindsResultsMakesNoListingCall()
    {
        await StoreAndWaitSearchableAsync();
        var injector = FaultInjector.Over(Collection);
        var logger = new RecordingLogger<MongoDBMemoryProvider>();
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection, options: Options(diagnose: true), logger: logger);

        Assert.Single(await provider.SearchAsync("blue preference", Scope, maxResults: 5, exact: true));

        Assert.Equal(0, injector.CallCount(List));
        Assert.Empty(Warnings(logger));
    }

    [Theory]
    // Simulates an index still being built: the server reports BUILDING and not queryable.
    [InlineData("BUILDING", false, "not yet queryable")]
    // Simulates an index the server reports READY but not yet queryable.
    [InlineData("READY", false, "not yet queryable")]
    // Simulates an index whose build failed.
    [InlineData("FAILED", false, "failed")]
    // Simulates a STALE index that has no queryable flag set.
    [InlineData("STALE", false, "not yet queryable")]
    public async Task AnIndexThatIsNotQueryableWarnsAccordingToItsState(string status, bool queryable, string expected)
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult(List, 1, Listing(IndexWithStatus(status, queryable)));
        var logger = new RecordingLogger<MongoDBMemoryProvider>();
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection, options: Options(diagnose: true), logger: logger);

        Assert.Empty(await provider.SearchAsync("blue", Scope, maxResults: 5, exact: true));

        RecordedLogEntry warning = Assert.Single(Warnings(logger));
        Assert.Contains(expected, warning.Message, StringComparison.OrdinalIgnoreCase);
        AssertNoIndexName(logger);
    }

    [Fact]
    public async Task ARegressionWarnsAgainAfterTheIndexWasObservedHealthy()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        // Call 1 is real (the index is missing), call 2 is real (healthy). Call 3 simulates the index having vanished
        // again, as if dropped by someone else.
        injector.ReplaceResult(List, 3, Listing());
        var logger = new RecordingLogger<MongoDBMemoryProvider>();
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection, options: Options(diagnose: true), logger: logger);

        Assert.Empty(await provider.SearchAsync("blue", Scope, maxResults: 5, exact: true));
        Assert.Single(Warnings(logger));

        // Created through an uninstrumented provider so its own listing calls don't shift the numbering above.
        await EnsureQueryableIndexAsync(CreateProvider(options: Options(diagnose: false)));
        Assert.Empty(await AllDocumentsAsync());
        Assert.Empty(await provider.SearchAsync("blue", Scope, maxResults: 5, exact: true));
        Assert.Single(Warnings(logger));

        Assert.Empty(await provider.SearchAsync("blue", Scope, maxResults: 5, exact: true));

        Assert.Equal(2, Warnings(logger).Count);
    }

    [Fact]
    public async Task AFailedInspectionNeverChangesTheSearchOutcome()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection)
            .FailBefore(List, 1, ServerErrors.CommandFailed(13, "Unauthorized", "not authorized"));
        var logger = new RecordingLogger<MongoDBMemoryProvider>();
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection, options: Options(diagnose: true), logger: logger);

        Assert.Empty(await provider.SearchAsync("blue", Scope, maxResults: 5, exact: true));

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

    [Theory]
    [MemberData(nameof(OtherInspectionFailures))]
    public async Task OtherInspectionFailuresAreSwallowedToo(string kind)
    {
        await PrepareAsync();
        // A non-privilege server failure maps to MongoDBRetrievalException; a driver TimeoutException (no server could
        // be selected) is not a MongoException at all, and maps to MongoDBUnavailableException.
        Exception failure = kind == "command"
            ? ServerErrors.CommandFailed(11600, "InterruptedAtShutdown", "interrupted")
            : new TimeoutException("simulated server selection timeout");
        var injector = FaultInjector.Over(Collection).FailBefore(List, 1, failure);
        var logger = new RecordingLogger<MongoDBMemoryProvider>();
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection, options: Options(diagnose: true), logger: logger);

        Assert.Empty(await provider.SearchAsync("blue", Scope, maxResults: 5, exact: true));

        Assert.Empty(Warnings(logger));
        RecordedLogEntry debug = Assert.Single(DiagnosisDebug(logger));
        Assert.Contains("could not inspect", debug.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(kind == "command" ? "MongoDBRetrievalException (code 11600)" : "MongoDBUnavailableException", debug.Message);
        AssertNoIndexName(logger);
    }

    [Fact]
    public async Task AQueryableIndexIsHealthyWhateverItsStatus()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        // Simulates a STALE index that is still queryable: it answers queries, so an empty result is not its fault.
        injector.ReplaceResult(List, 1, Listing(IndexWithStatus("STALE", queryable: true)));
        var logger = new RecordingLogger<MongoDBMemoryProvider>();
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection, options: Options(diagnose: true), logger: logger);

        Assert.Empty(await provider.SearchAsync("blue", Scope, maxResults: 5, exact: true));

        Assert.Equal(1, injector.CallCount(List));
        Assert.Empty(Warnings(logger));
    }

    [Fact]
    public async Task AChangeOfProblemWarnsAgainAndSoDoesGoingBack()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        // Call 1 is real (missing). Call 2 simulates an index that is building, call 3 a missing one again.
        injector.ReplaceResult(List, 2, Listing(IndexWithStatus("BUILDING", queryable: false)));
        var logger = new RecordingLogger<MongoDBMemoryProvider>();
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection, options: Options(diagnose: true), logger: logger);

        await provider.SearchAsync("blue", Scope, maxResults: 5, exact: true);
        await provider.SearchAsync("blue", Scope, maxResults: 5, exact: true);
        await provider.SearchAsync("blue", Scope, maxResults: 5, exact: true);

        List<RecordedLogEntry> warnings = Warnings(logger);
        Assert.Equal(3, warnings.Count);
        Assert.Contains("not found", warnings[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not yet queryable", warnings[1].Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not found", warnings[2].Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AHitForgetsTheProblemSoALaterDropWarnsAgain()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        var logger = new RecordingLogger<MongoDBMemoryProvider>();
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection, options: Options(diagnose: true), logger: logger);
        Assert.Empty(await provider.SearchAsync("blue", Scope, maxResults: 5, exact: true));
        Assert.Single(Warnings(logger));

        // The index appears and searches find results, so no empty search ever sees it healthy.
        MongoDBMemoryProvider plain = CreateProvider(options: Options(diagnose: false));
        await EnsureQueryableIndexAsync(plain);
        await plain.StoreAsync([new ChatMessage(ChatRole.User, "blue preference")], Scope);
        Assert.Single(await SearchUntilAsync(plain, "blue preference", Scope));
        Assert.Single(await provider.SearchAsync("blue preference", Scope, maxResults: 5, exact: true));

        // The index is dropped for real and the same warning is due again.
        await Collection.SearchIndexes.DropOneAsync(DiagnosedIndex);
        await WaitUntilUnlistedAsync(DiagnosedIndex);
        await Collection.DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);
        Assert.Empty(await provider.SearchAsync("blue", Scope, maxResults: 5, exact: true));

        Assert.Equal(2, Warnings(logger).Count);
    }

    private async Task WaitUntilUnlistedAsync(string name)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while ((await ListRealIndexesAsync()).Any(index => index["name"] == name))
        {
            Assert.True(DateTime.UtcNow < deadline, $"Index '{name}' was still listed after 30 s.");
            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    [Fact]
    public async Task AFailureReportedAfterCancellationIsStillCancellation()
    {
        await PrepareAsync();
        using var cancellation = new CancellationTokenSource();
        // The listing completes, then the caller cancels and the call fails with a driver error, as a cancelled socket
        // operation can surface: the search must report the cancellation, not an empty success.
        var injector = FaultInjector.Over(Collection).OnCallCompleted(List, 1, () =>
        {
            cancellation.Cancel();
            throw ServerErrors.CommandFailed(11600, "InterruptedAtShutdown", "interrupted");
        });
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection, options: Options(diagnose: true));

        Exception cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.SearchAsync("blue", Scope, maxResults: 5, exact: true, cancellation.Token));

        ExceptionChain.AssertNoTimeout(cancelled);
    }

    [Fact]
    public async Task AFailureReportedAfterTheDeadlineIsStillTheTimeout()
    {
        await PrepareAsync();
        var clock = new FakeTimeProvider();
        // The listing has completed when the clock passes the deadline and the call then fails with a driver error.
        var injector = FaultInjector.Over(Collection).OnCallCompleted(List, 1, () =>
        {
            clock.Advance(TimeSpan.FromSeconds(31));
            throw ServerErrors.CommandFailed(11600, "InterruptedAtShutdown", "interrupted");
        });
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection,
            options: Options(diagnose: true, retrievalTimeout: TimeSpan.FromSeconds(30)),
            clock: clock);

        await Assert.ThrowsAsync<MongoDBTimeoutException>(
            () => provider.SearchAsync("blue", Scope, maxResults: 5, exact: true));
    }

    [Fact]
    public async Task CancellationDuringTheInspectionPropagates()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection).Hang(List, 1);
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection, options: Options(diagnose: true));
        using var cancellation = new CancellationTokenSource();

        Task<IReadOnlyList<MongoDBMemorySearchResult>> search =
            provider.SearchAsync("blue", Scope, maxResults: 5, exact: true, cancellation.Token);
        await injector.WaitUntilReachedAsync(List, 1, search);
        cancellation.Cancel();

        Exception cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);
        ExceptionChain.AssertNoTimeout(cancelled);
    }

    [Fact]
    public async Task TheRetrievalDeadlineCoversTheInspection()
    {
        await PrepareAsync();
        var clock = new FakeTimeProvider();
        var injector = FaultInjector.Over(Collection).Hang(List, 1);
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection,
            options: Options(diagnose: true, retrievalTimeout: TimeSpan.FromSeconds(30)),
            clock: clock);

        Task<IReadOnlyList<MongoDBMemorySearchResult>> search =
            provider.SearchAsync("blue", Scope, maxResults: 5, exact: true);
        // The real aggregate has finished and the search is parked in the hung listing call: only now move the clock.
        await injector.WaitUntilReachedAsync(List, 1, search);
        clock.Advance(TimeSpan.FromSeconds(31));

        MongoDBTimeoutException exception = await Assert.ThrowsAsync<MongoDBTimeoutException>(() => search);
        Assert.IsAssignableFrom<OperationCanceledException>(exception.InnerException);
    }
}
