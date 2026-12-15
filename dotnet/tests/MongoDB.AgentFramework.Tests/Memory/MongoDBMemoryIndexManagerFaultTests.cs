using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// <see cref="MongoDBMemoryIndexManager"/> tests that need a state a real Atlas Local server can't be made to produce on
/// demand: a rival caller that wins a create race, an index stuck BUILDING or FAILED, a privilege or server error, a
/// poll that never returns, an update that Atlas Local (before 9) rejects. Every call goes through a <see cref="FaultInjector"/>
/// over a real collection, so the real server stays behind every call. The only server state ever replaced is an index
/// listing (BUILDING, FAILED), and each use says what it simulates.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-index-management")]
[FreshDatabase("Its tests create, update, drop and wait for a vector search index, some through failing calls.")]
public sealed class MongoDBMemoryIndexManagerFaultTests : MemoryRealServerTestBase
{
    private const string List = "SearchIndexes.ListAsync";
    private const string Create = "SearchIndexes.CreateOneAsync";
    private const string Update = "SearchIndexes.UpdateAsync";
    private const string Drop = "SearchIndexes.DropOneAsync";

    private static MongoDBVectorSearchIndexDefinition Definition() => new(FacadeIndex, "embedding", 3);

    private static MongoDBMemoryIndexManager CreateManager(IMongoCollection<BsonDocument> collection) =>
        new(collection, Definition());

    /// <summary>
    /// A listing replacement: the real server's reply is read (and discarded), and the manager sees these index
    /// documents instead. Only for index states the server can't be held in (FAILED, BUILDING for a bounded time).
    /// </summary>
    private static Func<IAsyncCursor<BsonDocument>, IAsyncCursor<BsonDocument>> Listing(params BsonDocument[] indexes) =>
        real =>
        {
            real.Dispose();
            return new ListCursor<BsonDocument>(indexes);
        };

    private static BsonDocument Building(int dimensions = 3) =>
        MemoryIndexDocuments.ValidVectorIndex(FacadeIndex, "embedding", dimensions, status: "BUILDING", queryable: false);

    private static BsonDocument Failed(int dimensions = 3) =>
        MemoryIndexDocuments.ValidVectorIndex(FacadeIndex, "embedding", dimensions, status: "FAILED", queryable: false);

    private static MongoCommandException Unauthorized(string message = "not authorized") =>
        ServerErrors.CommandFailed(13, "Unauthorized", message);

    // ---- Rival create races: the hook really creates a DIFFERENT definition under the same name, so the real server
    // answers code 68 ("already exists with a different definition") itself. Atlas Local treats an identical
    // duplicate create as a no-op, so the rival must differ from the manager's definition.

    [Fact]
    public async Task EnsureIsIdempotentWhenAConcurrentCallerAlreadyCreatedTheIndex()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        // A compatible rival: same vector field, plus one extra filter field. That makes its definition differ from the
        // manager's (so the server answers 68) while the manager still treats it as compatible.
        injector.OnCall(Create, 1, () => CreateRealIndexAsync(FacadeIndex, 3, "extra_field"));
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        MongoDBIndexInfo info = await manager.EnsureIndexAsync();

        Assert.Equal(FacadeIndex, info.Name);
        Assert.Equal(1, injector.CallCount(Create));
        Assert.Equal(0, injector.CallCount(Update));
        // The rival really exists on the server: the hook created it, the injector did not fabricate the 68.
        BsonDocument rival = Assert.Single(await ListRealIndexesAsync(), i => i["name"] == FacadeIndex);
        Assert.Contains("extra_field", rival["latestDefinition"].ToJson());
    }

    [Fact]
    public async Task CreateFailsWhenAConcurrentCallerWinsTheCreateRace()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        injector.OnCall(Create, 1, () => CreateRealIndexAsync(FacadeIndex, 3, "extra_field"));
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        // The pre-check found nothing, but a rival caller won the create race in between: the driver call itself
        // reports "already exists", which create-only must still surface (never silently swallowed the way
        // Ensure's idempotent create is).
        await Assert.ThrowsAsync<MongoDBIndexAlreadyExistsException>(() => manager.CreateIndexAsync());

        Assert.Equal(1, injector.CallCount(Create));
        Assert.Single(await ListRealIndexesAsync(), i => i["name"] == FacadeIndex);
    }

    [Fact]
    public async Task EnsureThrowsMismatchWhenARivalConcurrentCreateWonWithAnIncompatibleDefinition()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        injector.OnCall(Create, 1, () => CreateRealIndexAsync(FacadeIndex, 99));
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        // Unlike EnsureIsIdempotentWhenAConcurrentCallerAlreadyCreatedTheIndex (a compatible rival wins), here the
        // rival won with an *incompatible* definition (different dimensions); Ensure's mandatory post-create
        // re-inspection must still catch this rather than silently accepting the race.
        MongoDBIndexMismatchException exception =
            await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => manager.EnsureIndexAsync());

        Assert.Contains("dimensions", exception.Message);
        Assert.Equal(0, injector.CallCount(Update));
        BsonDocument rival = Assert.Single(await ListRealIndexesAsync(), i => i["name"] == FacadeIndex);
        Assert.Contains("99", rival["latestDefinition"].ToJson());
    }

    // ---- Index states the server can't be held in: BUILDING and FAILED listings.

    [Fact]
    public async Task ValidateThrowsNotReadyWhenBuildingAndRequireReadyIsTrue()
    {
        await PrepareAsync();
        await CreateRealIndexAsync();
        var injector = FaultInjector.Over(Collection);
        // Simulates an index that is still BUILDING and not queryable. The real index turns queryable after about a
        // second, so this state can't be held for the second call without replacing the listing.
        injector.ReplaceResult(List, 1, Listing(Building()));
        injector.ReplaceResult(List, 2, Listing(Building()));
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        await Assert.ThrowsAsync<MongoDBIndexNotReadyException>(() => manager.ValidateIndexAsync());
        // requireReady: false must tolerate the same not-yet-queryable index.
        MongoDBIndexComparison comparison = await manager.ValidateIndexAsync(requireReady: false);

        Assert.True(comparison.IsCompatible);
        Assert.Equal(2, injector.CallCount(List));
    }

    // The one test that runs clock.RunAsync over real server calls, and safely: the real index is already queryable
    // (WaitQueryableAsync below), so there is no build window for the fast-running clock to outrun. Don't copy this
    // where a real index may still be building; use the Reached + ObservedClock handshake instead.
    [Fact]
    public async Task EnsureWithWaitUntilReadyPollsThroughBuildingToReady()
    {
        await PrepareAsync();
        await CreateRealIndexAsync();
        await WaitQueryableAsync(FacadeIndex);
        var injector = FaultInjector.Over(Collection);
        // Simulates an index that is BUILDING through Ensure's re-inspection (call 2) and the first two polls (calls 3
        // and 4); call 1 (the lookup) and call 5 (the poll that sees READY) reach the real server, whose index is READY.
        // The fake clock moves faster than a real build, so the build can't be waited for on a real clock.
        injector.ReplaceResult(List, 2, Listing(Building()));
        injector.ReplaceResult(List, 3, Listing(Building()));
        injector.ReplaceResult(List, 4, Listing(Building()));
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);
        var clock = new FakeTimeProvider();
        manager.TimeProvider = clock;

        // The deadline is generous: each real server call lets the fake clock run ahead a little.
        MongoDBIndexInfo info = await clock.RunAsync(() => manager.EnsureIndexAsync(
            waitUntilReady: true,
            timeout: TimeSpan.FromMinutes(30),
            pollInterval: TimeSpan.FromSeconds(1)));

        Assert.Equal(MongoDBIndexStatus.Ready, info.Status);
        Assert.Equal(5, injector.CallCount(List));
        Assert.Equal(0, injector.CallCount(Create));
        Assert.Equal(0, injector.CallCount(Update));
    }

    [Fact]
    public async Task WaitUntilReadyThrowsStableTimeoutOnDeadline()
    {
        await PrepareAsync();
        await CreateRealIndexAsync();
        var injector = FaultInjector.Over(Collection);
        // Simulates an index that stays BUILDING for ever (a real one is queryable after about a second).
        var firstInspection = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<IAsyncCursor<BsonDocument>, IAsyncCursor<BsonDocument>> building = Listing(Building());
        injector.ReplaceResultFromCall<IAsyncCursor<BsonDocument>>(List, 1, real =>
        {
            IAsyncCursor<BsonDocument> replaced = building(real);
            firstInspection.TrySetResult(true);
            return replaced;
        });
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);
        var clock = new ObservedClock();
        manager.TimeProvider = clock;

        Task<MongoDBIndexInfo> wait = manager.WaitUntilReadyAsync(
            timeout: TimeSpan.FromSeconds(30),
            pollInterval: TimeSpan.FromSeconds(1));
        // The clock must not move while a real server call is in flight: the manager gives each attempt a deadline on this
        // same clock, so a call that overlapped the advance would end as a bare TimeoutException instead of the BUILDING
        // result. So wait for the first (real) inspection to be answered and for the manager to sit in its poll delay
        // (a timer due after the interval), then move past the deadline in one step.
        await HangGuard.WaitAsync(firstInspection.Task, "the first inspection");
        await ObservedClock.WaitForPollDelayAsync(clock, TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(31));

        MongoDBTimeoutException exception = await Assert.ThrowsAsync<MongoDBTimeoutException>(() => wait);

        // The timeout carries the last BUILDING (not ready) result, never a bare TimeoutException.
        Assert.IsType<MongoDBIndexNotReadyException>(exception.InnerException);
    }

    [Fact(Timeout = 30_000)]
    public async Task WaitUntilReadyThrowsFailedExceptionImmediatelyWithoutPolling()
    {
        await PrepareAsync();
        await CreateRealIndexAsync();
        var injector = FaultInjector.Over(Collection);
        // Simulates a FAILED index build; the server can't be made to fail one on demand.
        injector.ReplaceResultFromCall(List, 1, Listing(Failed()));
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        // A terminal Failed build never becomes ready on its own, so this must never be retried: exactly one
        // inspection call is made before the actionable, non-transient failure is thrown, regardless of the
        // configured timeout/pollInterval. The real clock with a long timeout: nothing here polls, and a fake clock
        // that runs ahead during the real call could let a timeout win over the failure.
        await Assert.ThrowsAsync<MongoDBIndexFailedException>(
            () => manager.WaitUntilReadyAsync(
                timeout: TimeSpan.FromMinutes(5),
                pollInterval: TimeSpan.FromSeconds(1)));

        Assert.Equal(1, injector.CallCount(List));
    }

    [Fact]
    public async Task WaitUntilReadyMakesExactlyOneInspectionPerAttemptAndReturnsTheValidatedSnapshot()
    {
        // WaitUntilReadyAsync must never perform a second, separate re-fetch of the index just to build the
        // returned MongoDBIndexInfo after validating it: a second fetch would let a concurrent mutation land
        // between the validation and that second fetch, so the returned info would silently no longer reflect
        // the snapshot actually proven ready. The real index is READY on the very first inspection, so a double
        // fetch shows up as a call count of 2 instead of 1.
        await PrepareAsync();
        await CreateRealIndexAsync();
        await WaitQueryableAsync(FacadeIndex);
        var injector = FaultInjector.Over(Collection);
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        MongoDBIndexInfo info = await manager.WaitUntilReadyAsync(
            timeout: TimeSpan.FromSeconds(30),
            pollInterval: TimeSpan.FromSeconds(1));

        Assert.Equal(MongoDBIndexStatus.Ready, info.Status);
        Assert.True(info.Queryable);
        Assert.Equal(1, injector.CallCount(List));
    }

    [Fact]
    public async Task EnsureThrowsFailedExceptionWithoutAutomaticallyRepairingIt()
    {
        await PrepareAsync();
        await CreateRealIndexAsync();
        var injector = FaultInjector.Over(Collection);
        // Simulates a FAILED index build whose definition still matches (dimensions=3).
        injector.ReplaceResultFromCall(List, 1, Listing(Failed()));
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        // The Failed index's definition still matches, so isCompatible is true and Ensure never attempts an update -- a
        // terminal build failure is never something Ensure silently repairs; that must be explicit
        // (recreate/update), matching the state machine.
        await Assert.ThrowsAsync<MongoDBIndexFailedException>(() => manager.EnsureIndexAsync());

        Assert.Equal(0, injector.CallCount(Update));
        Assert.Equal(0, injector.CallCount(Create));
    }

    [Fact]
    public async Task EnsureThrowsFailedExceptionForMismatchedDefinitionWithoutAttemptingUpdate()
    {
        // Unlike EnsureThrowsFailedExceptionWithoutAutomaticallyRepairingIt above (a Failed index whose definition
        // still happens to match), here the Failed index's definition also does NOT match (dimensions=99, not the
        // expected 3). Ensure must inspect the terminal status first and never attempt an update on a Failed index
        // regardless of whether its definition happens to be compatible or mismatched.
        await PrepareAsync();
        await CreateRealIndexAsync(FacadeIndex, 99);
        var injector = FaultInjector.Over(Collection);
        // Simulates a FAILED index build with the (real) 99-dimension definition.
        injector.ReplaceResultFromCall(List, 1, Listing(Failed(99)));
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        await Assert.ThrowsAsync<MongoDBIndexFailedException>(() => manager.EnsureIndexAsync());

        Assert.Equal(0, injector.CallCount(Update));
        Assert.Equal(0, injector.CallCount(Create));
    }

    // ---- Update. The server decides what a vector index update does (R-063), so these tests branch on its version.
    // Atlas Local 8.3.2 (mongot 1.69.0) rejects updateSearchIndex for a vectorSearch index ('Command updateSearchIndex
    // failed: "mappings" is required.': it validates the new definition as a `search` index, and the command carries no
    // type); there the tests prove what the manager REQUESTS (the index name and definition it sends) and that the
    // rejection surfaces as the manager's persistence exception. Atlas Local 9.0.9 (mongot 1.80.0) and real Atlas accept
    // the update; there the tests assert the success path: the same request, the listing's definition really replaced, the
    // index READY and queryable afterwards.
    //
    // Ensure's re-inspection after a successful update that left the definition stale is expressible only where the update
    // succeeds (9.x and real Atlas): EnsureThrowsMismatchWhenTheUpdatedIndexStillDoesNotMatch replaces the post-update
    // listing, as the RAG manager's counterpart does. Where the server rejects the update (8.3.2) there is no successful
    // update to re-inspect.

    /// <summary>
    /// Polls the real listing until the index is READY with <paramref name="dimensions"/> dimensions in its latest
    /// definition; bounded. Atlas Local 9.0.9 lists an updated index as BUILDING with <c>queryable: true</c> for about 3 s.
    /// </summary>
    private async Task<BsonDocument> WaitReadyWithDimensionsAsync(int dimensions)
    {
        DateTime stop = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            BsonDocument? index = (await ListRealIndexesAsync()).FirstOrDefault(i => i["name"] == FacadeIndex);
            if (index is not null
                && index["status"] == "READY"
                && index["latestDefinition"]["fields"][0]["numDimensions"].ToInt32() == dimensions)
            {
                return index;
            }

            Assert.True(DateTime.UtcNow < stop, $"Index '{FacadeIndex}' was not READY with {dimensions} dimensions within 30 s.");
            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    [Fact]
    public async Task EnsureUpdatesWhenExistingIndexDoesNotMatchDefinition()
    {
        TestServerVersion version = await TestServerVersion.GetAsync();
        await PrepareAsync();
        await CreateRealIndexAsync(FacadeIndex, 99);
        var injector = FaultInjector.Over(Collection);
        string? updatedName = null;
        BsonDocument? updatedDefinition = null;
        injector.OnCall(Update, 1, args =>
        {
            updatedName = (string)args[0]!;
            updatedDefinition = (BsonDocument)args[1]!;
            return Task.CompletedTask;
        });
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        // The stale index (dimensions=99) is reconciled by an update, never by a create.
        if (!version.AcceptsVectorSearchIndexUpdate)
        {
            // Observed on Atlas Local 8.3.2: the server rejects the update.
            MongoDBPersistenceException exception =
                await Assert.ThrowsAsync<MongoDBPersistenceException>(() => manager.EnsureIndexAsync());

            Assert.IsAssignableFrom<MongoException>(exception.InnerException);
        }
        else
        {
            // Observed on Atlas Local 9.0.9: the update succeeds and Ensure's re-inspection sees the new definition (the
            // index is BUILDING for a few seconds, then READY).
            MongoDBIndexInfo info = await manager.EnsureIndexAsync();

            Assert.Equal(FacadeIndex, info.Name);
            Assert.NotEqual(MongoDBIndexStatus.Failed, info.Status);
            BsonDocument listed = await WaitReadyWithDimensionsAsync(3);
            Assert.True(listed["queryable"].ToBoolean());
            await manager.ValidateIndexAsync(requireReady: true);
        }

        Assert.Equal(1, injector.CallCount(Update));
        Assert.Equal(0, injector.CallCount(Create));
        Assert.Equal(FacadeIndex, updatedName);
        Assert.Equal(VectorSearchIndexEquivalence.BuildDefinition(Definition()), updatedDefinition);
    }

    [Fact]
    public async Task EnsureThrowsMismatchWhenTheUpdatedIndexStillDoesNotMatch()
    {
        TestServerVersion version = await TestServerVersion.GetAsync();
        await PrepareAsync();
        await CreateRealIndexAsync(FacadeIndex, 99);
        var injector = FaultInjector.Over(Collection);
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        if (!version.AcceptsVectorSearchIndexUpdate)
        {
            // Observed on Atlas Local 8.3.2: the server rejects the update, so there is no successful update to re-inspect
            // (EnsureUpdatesWhenExistingIndexDoesNotMatchDefinition asserts the rejection).
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => manager.EnsureIndexAsync());
            Assert.Equal(1, injector.CallCount(Update));
            return;
        }

        // Observed on Atlas Local 9.0.9: the update succeeds. Call 2 of the listing (Ensure's re-inspection after the
        // update) is given the old definition again, as if the update had not taken effect: a real listing shows the new
        // one at once, so a stale result can't be produced on demand.
        injector.ReplaceResult(List, 2, Listing(MemoryIndexDocuments.ValidVectorIndex(FacadeIndex, "embedding", 99)));

        MongoDBIndexMismatchException mismatch =
            await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => manager.EnsureIndexAsync());

        Assert.Contains("99", mismatch.Message);
        Assert.Equal(1, injector.CallCount(Update));
        Assert.Equal(0, injector.CallCount(Create));
        // The update really happened (it is the listing that was replaced): the real index now has 3 dimensions.
        await WaitReadyWithDimensionsAsync(3);
    }

    [Fact]
    public async Task UpdateReplacesDefinitionOfAnExistingIndexOnlyWhenExplicitlyCalled()
    {
        TestServerVersion version = await TestServerVersion.GetAsync();
        await PrepareAsync();
        await CreateRealIndexAsync(FacadeIndex, 99);
        var injector = FaultInjector.Over(Collection);
        string? updatedName = null;
        BsonDocument? updatedDefinition = null;
        injector.OnCall(Update, 1, args =>
        {
            updatedName = (string)args[0]!;
            updatedDefinition = (BsonDocument)args[1]!;
            return Task.CompletedTask;
        });
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        // Negative: nothing that only reads ever updates, even over an index that does not match the definition.
        Assert.NotNull(await manager.GetIndexAsync());
        Assert.Single(await manager.ListIndexesAsync());
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => manager.ValidateIndexAsync(requireReady: false));
        Assert.Equal(0, injector.CallCount(Update));

        // Positive: the explicit call updates once, with the manager's name and definition.
        if (!version.AcceptsVectorSearchIndexUpdate)
        {
            // Observed on Atlas Local 8.3.2: the server's rejection surfaces as the manager's persistence exception.
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => manager.UpdateIndexAsync());
        }
        else
        {
            // Observed on Atlas Local 9.0.9: the update succeeds; the definition is replaced, and the index is BUILDING for a
            // few seconds, then READY.
            await manager.UpdateIndexAsync();

            BsonDocument listed = await WaitReadyWithDimensionsAsync(3);
            Assert.True(listed["queryable"].ToBoolean());
            Assert.Single(await ListRealIndexesAsync());
            await manager.ValidateIndexAsync(requireReady: true);
            Assert.Equal(0, injector.CallCount(Create));
        }

        Assert.Equal(1, injector.CallCount(Update));
        Assert.Equal(FacadeIndex, updatedName);
        Assert.Equal(VectorSearchIndexEquivalence.BuildDefinition(Definition()), updatedDefinition);
    }

    // ---- Server errors the real server can't be made to produce (privilege and others), injected before the call.

    [Fact]
    public async Task EnsureSurfacesPrivilegeErrorTightlyOnCreateFailure()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(Create, 1, Unauthorized("not authorized on db"));
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => manager.EnsureIndexAsync());

        Assert.Equal(1, injector.CallCount(Create));
    }

    [Fact]
    public async Task EnsureSurfacesPersistenceErrorForNonPrivilegeFailure()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(Create, 1, ServerErrors.CommandFailed(999, "InternalError", "server exploded"));
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => manager.EnsureIndexAsync());

        Assert.Equal(1, injector.CallCount(Create));
    }

    [Fact]
    public async Task UpdateSurfacesPrivilegeErrorTightly()
    {
        await PrepareAsync();
        await CreateRealIndexAsync();
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(Update, 1, Unauthorized());
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => manager.UpdateIndexAsync());

        Assert.Equal(1, injector.CallCount(Update));
    }

    [Fact]
    public async Task DropSurfacesPrivilegeErrorTightly()
    {
        await PrepareAsync();
        await CreateRealIndexAsync();
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(Drop, 1, Unauthorized());
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => manager.DropIndexAsync());

        Assert.Equal(1, injector.CallCount(Drop));
        Assert.Contains(await ListRealIndexesAsync(), i => i["name"] == FacadeIndex);
    }

    [Fact]
    public async Task GetSurfacesPrivilegeErrorDistinctlyFromCapabilityError()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(List, 1, Unauthorized());
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => manager.GetIndexAsync());
    }

    [Fact]
    public async Task GetSurfacesRetrievalErrorForNonPrivilegeFailure()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(List, 1, ServerErrors.CommandFailed(999, "InternalError", "boom"));
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        await Assert.ThrowsAsync<MongoDBRetrievalException>(() => manager.GetIndexAsync());
    }

    [Fact(Timeout = 30_000)]
    public async Task WaitUntilReadyPropagatesCancellation()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        injector.Hang(List, 1);
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);
        var clock = new FakeTimeProvider();
        manager.TimeProvider = clock;
        using var cancellation = new CancellationTokenSource();

        // The clock never advances, so only the caller's cancellation can end the wait.
        Task poll = manager.WaitUntilReadyAsync(
            timeout: TimeSpan.FromMinutes(5),
            pollInterval: TimeSpan.FromSeconds(1),
            cancellationToken: cancellation.Token);
        await injector.WaitUntilReachedAsync(List, 1, poll);
        cancellation.Cancel();

        Exception exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll);
        ExceptionChain.AssertNoTimeout(exception);
    }

    // ---- An index that vanishes between the create and the check that follows it ----

    [Fact]
    public async Task EnsureFailsWhenTheIndexItJustCreatedCannotBeFoundAgain()
    {
        await PrepareAsync();
        // The first listing is real (the index is missing). The create is real. The second listing, the manager's check
        // of what it just created, is replaced with an empty one, as if a concurrent drop had removed the index.
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult<IAsyncCursor<BsonDocument>>(List, 2, Listing());
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        MongoDBIndexMissingException exception =
            await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => manager.EnsureIndexAsync());

        Assert.Contains("could not be re-inspected", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, injector.CallCount(Create));
    }

    [Fact]
    public async Task CreateFailsWhenTheIndexItJustCreatedCannotBeFoundAgain()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult<IAsyncCursor<BsonDocument>>(List, 2, Listing());
        MongoDBMemoryIndexManager manager = CreateManager(injector.Collection);

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => manager.CreateIndexAsync());

        Assert.Equal(1, injector.CallCount(Create));
    }
}
