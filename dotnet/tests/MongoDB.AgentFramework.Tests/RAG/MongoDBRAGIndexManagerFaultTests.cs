using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// <see cref="MongoDBRAGIndexManager"/> tests that need a state a real Atlas Local server can't be made to produce on
/// demand: a rival caller that wins a create race, an index stuck BUILDING or FAILED, a stale listing, a privilege or
/// server error, a poll that never returns. Every call goes through a <see cref="FaultInjector"/> over a real collection,
/// so the real server stays behind every call. The only server state ever replaced is an index listing (BUILDING,
/// FAILED, stale), and each use says what it simulates.
/// </summary>
/// <remarks>
/// Differences from the hand-written double these tests used before (the notes on each test add the specifics): a new
/// index lists at once as PENDING; a rival create must really differ from the manager's definition, because Atlas Local
/// treats an identical duplicate create as a no-op (a differing one is code 68); Atlas Local before 9 never accepts a vector index
/// update (R-063); the fake clock only moves between real calls.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Category", "integration-index-management")]
[FreshDatabase("Its tests create, update and drop indexes through failing index calls.")]
public sealed class MongoDBRAGIndexManagerFaultTests : RAGRealServerTestBase
{
    private const string VectorName = "facade_vector";
    private const string SearchName = "facade_search";
    private const string List = "SearchIndexes.ListAsync";
    private const string Create = "SearchIndexes.CreateOneAsync";
    private const string Update = "SearchIndexes.UpdateAsync";
    private const string Drop = "SearchIndexes.DropOneAsync";

    private static readonly TimeSpan IndexDeadline = TimeSpan.FromSeconds(30);

    private MongoDBRAGIndexManager CreateManager(
        IMongoCollection<BsonDocument> collection,
        bool vector = true,
        bool search = false) =>
        new(collection, vector ? VectorDef() : null, search ? SearchDef() : null);

    private static MongoDBVectorSearchIndexDefinition VectorDef(int dimensions = 3, params string[] filterFieldPaths) =>
        new(VectorName, "embedding", dimensions, filterFieldPaths: filterFieldPaths);

    private static MongoDBSearchIndexDefinition SearchDef() => new(SearchName, ["text"]);

    private async Task CreateRealVectorAsync(
        MongoDBVectorSearchIndexDefinition? definition = null, bool waitQueryable = true)
    {
        MongoDBVectorSearchIndexDefinition d = definition ?? VectorDef();
        await Collection.SearchIndexes.CreateOneAsync(new CreateSearchIndexModel(
            d.IndexName, SearchIndexType.VectorSearch, VectorSearchIndexEquivalence.BuildDefinition(d)));
        await RAGSearchHelpers.WaitForIndexAsync(Collection, d.IndexName, waitQueryable, IndexDeadline);
    }

    /// <summary>Creates a real <c>search</c> index named <paramref name="name"/> with <paramref name="mappings"/>.</summary>
    private async Task CreateRealSearchAsync(BsonDocument mappings, string name = SearchName, bool waitQueryable = true)
    {
        await Collection.SearchIndexes.CreateOneAsync(new CreateSearchIndexModel(
            name, SearchIndexType.Search, new BsonDocument("mappings", mappings)));
        await RAGSearchHelpers.WaitForIndexAsync(Collection, name, waitQueryable, IndexDeadline);
    }

    private async Task CreateRealSearchAsync(bool waitQueryable = true) =>
        await CreateRealSearchAsync(
            SearchIndexEquivalence.BuildDefinition(SearchDef())["mappings"].AsBsonDocument,
            waitQueryable: waitQueryable);

    private static BsonDocument FieldMappings(params (string Path, string Type)[] fields)
    {
        var fieldDocument = new BsonDocument();
        foreach ((string path, string type) in fields)
        {
            fieldDocument[path] = new BsonDocument("type", type);
        }

        return new BsonDocument { { "dynamic", false }, { "fields", fieldDocument } };
    }

    /// <summary>
    /// A listing replacement: the real server's reply is read (and discarded), and the manager sees these index documents
    /// instead. Only for index states the server can't be held in or made to produce (FAILED, BUILDING for a bounded
    /// time, a stale definition).
    /// </summary>
    private static Func<IAsyncCursor<BsonDocument>, IAsyncCursor<BsonDocument>> Listing(params BsonDocument[] indexes) =>
        RAGIndexDocuments.Listing(indexes);

    private static BsonDocument WithStatus(BsonDocument index, string status)
    {
        index["status"] = status;
        index["queryable"] = false;
        return index;
    }

    private static BsonDocument BuildingVector(int dimensions = 3) =>
        WithStatus(RAGIndexDocuments.ValidVectorIndex(VectorName, "embedding", dimensions), "BUILDING");

    private static BsonDocument FailedVector(int dimensions = 3) =>
        WithStatus(RAGIndexDocuments.ValidVectorIndex(VectorName, "embedding", dimensions), "FAILED");

    private static BsonDocument BuildingSearch() =>
        WithStatus(RAGIndexDocuments.ValidSearchIndex(SearchName), "BUILDING");

    private static BsonDocument FailedSearch(params string[] textFields) =>
        WithStatus(RAGIndexDocuments.ValidSearchIndex(SearchName, textFields.Length == 0 ? null : textFields), "FAILED");

    private static MongoCommandException Unauthorized(string message = "not authorized") =>
        ServerErrors.CommandFailed(13, "Unauthorized", message);

    private async Task<BsonDocument> RealIndexAsync(string name) =>
        Assert.Single(await RAGSearchHelpers.ListIndexesAsync(Collection), i => i["name"] == name);

    /// <summary>
    /// Advances <paramref name="clock"/> through the manager's poll delays (doubling from <paramref name="interval"/>,
    /// capped at 30 s) until <paramref name="task"/> completes. It moves the clock only once the manager sits in a delay it
    /// has registered, so the clock never moves while a real server call is in flight. The deadline must be far from any
    /// delay, so no per-attempt deadline timer shares a due time with a delay.
    /// </summary>
    private static async Task AdvancePollsUntilCompletedAsync(ObservedClock clock, Task task, TimeSpan interval)
    {
        var expected = new Dictionary<TimeSpan, int>();
        TimeSpan delay = interval;
        while (true)
        {
            expected.TryGetValue(delay, out int seen);
            expected[delay] = seen + 1;
            DateTime stop = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (!task.IsCompleted && clock.CountTimersDue(delay) < expected[delay])
            {
                Assert.True(DateTime.UtcNow < stop, $"The code under test did not register poll delay {delay} within 30 s.");
                await Task.Delay(TimeSpan.FromMilliseconds(5));
            }

            if (task.IsCompleted)
            {
                return;
            }

            clock.Advance(delay);
            delay = delay + delay < TimeSpan.FromSeconds(30) ? delay + delay : TimeSpan.FromSeconds(30);
        }
    }

    // ---- Rival create races: the hook really creates a DIFFERENT definition under the same name, so the real server
    // answers code 68 ("already exists with a different definition") itself. Atlas Local treats an identical duplicate
    // create as a no-op, so a rival must differ from the manager's definition. Nothing is fabricated: each test checks the
    // rival exists on the real server afterwards.

    [Fact]
    public async Task EnsureIsIdempotentWhenAConcurrentCallerAlreadyCreatedTheIndex()
    {
        var injector = FaultInjector.Over(Collection);
        // A compatible rival: same vector field, plus one extra filter field. That makes its definition differ from the
        // manager's (so the server answers 68) while the manager still treats it as compatible.
        injector.OnCall(Create, 1, () => CreateRealVectorAsync(VectorDef(3, "extra_field"), waitQueryable: false));
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);

        MongoDBIndexInfo info = await manager.EnsureVectorSearchIndexAsync();

        // Differs from the double, which always reported Ready: a real new index is PENDING, so Building (or Ready).
        Assert.Equal(VectorName, info.Name);
        Assert.True(info.Status is MongoDBIndexStatus.Building or MongoDBIndexStatus.Ready, info.Status.ToString());
        Assert.Equal(1, injector.CallCount(Create));
        Assert.Equal(0, injector.CallCount(Update));
        // The rival really exists on the server: the hook created it, the injector did not fabricate the 68.
        Assert.Contains("extra_field", (await RealIndexAsync(VectorName))["latestDefinition"].ToJson());
    }

    [Fact]
    public async Task EnsureSearchIsIdempotentWhenAConcurrentCallerAlreadyCreatedTheIndex()
    {
        var injector = FaultInjector.Over(Collection);
        // A compatible rival: the manager's text mapping plus an extra number field (an extra field is a compatible difference).
        injector.OnCall(Create, 1, () => CreateRealSearchAsync(FieldMappings(("text", "string"), ("priority", "number")), waitQueryable: false));
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection, vector: false, search: true);

        MongoDBIndexInfo info = await manager.EnsureSearchIndexAsync();

        Assert.Equal(SearchName, info.Name);
        Assert.True(info.Status is MongoDBIndexStatus.Building or MongoDBIndexStatus.Ready, info.Status.ToString());
        Assert.Equal(1, injector.CallCount(Create));
        Assert.Equal(0, injector.CallCount(Update));
        Assert.Contains("priority", (await RealIndexAsync(SearchName))["latestDefinition"].ToJson());
    }

    [Fact]
    public async Task CreateSearchFailsWhenAConcurrentCallerWinsTheCreateRace()
    {
        var injector = FaultInjector.Over(Collection);
        injector.OnCall(Create, 1, () => CreateRealSearchAsync(FieldMappings(("text", "string"), ("priority", "number")), waitQueryable: false));
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection, vector: false, search: true);

        // The pre-check found nothing, but a rival caller won the create race in between: the driver call itself
        // reports "already exists", which create-only must still surface (never silently swallowed the way
        // Ensure's idempotent create is).
        await Assert.ThrowsAsync<MongoDBIndexAlreadyExistsException>(() => manager.CreateSearchIndexAsync());

        Assert.Equal(1, injector.CallCount(Create));
        Assert.Contains("priority", (await RealIndexAsync(SearchName))["latestDefinition"].ToJson());
    }

    [Fact]
    public async Task EnsureVectorThrowsMismatchWhenARivalConcurrentCreateWonWithAnIncompatibleDefinition()
    {
        var injector = FaultInjector.Over(Collection);
        injector.OnCall(Create, 1, () => CreateRealVectorAsync(VectorDef(dimensions: 99), waitQueryable: false));
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);

        // Unlike EnsureIsIdempotentWhenAConcurrentCallerAlreadyCreatedTheIndex (a compatible rival wins), here the
        // rival won with an *incompatible* definition (different dimensions); Ensure's mandatory post-create
        // re-inspection must still catch this rather than silently accepting the race.
        MongoDBIndexMismatchException exception =
            await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => manager.EnsureVectorSearchIndexAsync());

        Assert.Contains("99", exception.Message);
        Assert.Equal(1, injector.CallCount(Create));
        Assert.Equal(0, injector.CallCount(Update));
        Assert.Contains("99", (await RealIndexAsync(VectorName))["latestDefinition"].ToJson());
    }

    [Fact]
    public async Task EnsureSearchThrowsMismatchWhenARivalConcurrentCreateWonWithAnIncompatibleDefinition()
    {
        var injector = FaultInjector.Over(Collection);
        injector.OnCall(Create, 1, () => CreateRealSearchAsync(FieldMappings(("other_text", "string")), waitQueryable: false));
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection, vector: false, search: true);

        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => manager.EnsureSearchIndexAsync());

        Assert.Equal(1, injector.CallCount(Create));
        Assert.Equal(0, injector.CallCount(Update));
        Assert.Contains("other_text", (await RealIndexAsync(SearchName))["latestDefinition"].ToJson());
    }

    [Fact]
    public async Task EnsureHybridThrowsMismatchWhenARivalWinsTheSecondIndexOfThePair()
    {
        var injector = FaultInjector.Over(Collection);
        // The manager creates the vector index (create 1) and then the search index (create 2); a rival wins the second.
        injector.OnCall(Create, 2, () => CreateRealSearchAsync(FieldMappings(("other_text", "string")), waitQueryable: false));
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection, search: true);

        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => manager.EnsureHybridAsync());

        Assert.Equal(2, injector.CallCount(Create));
        Assert.Equal(0, injector.CallCount(Update));
        // The first index of the pair is the manager's own; the second is the rival's.
        Assert.Equal(
            [SearchName, VectorName],
            (await RAGSearchHelpers.ListIndexesAsync(Collection)).Select(i => i["name"].AsString).OrderBy(n => n, StringComparer.Ordinal));
        Assert.Contains("other_text", (await RealIndexAsync(SearchName))["latestDefinition"].ToJson());
    }

    [Fact]
    public async Task EnsureVectorThrowsMismatchWhenARivalCreatesTheIndexAsASearchIndex()
    {
        // The probe: Atlas Local answers 68 for a create that reuses a name across index types, so a rival of the other
        // type is a real race outcome too, and the manager must report the wrong type, not accept it.
        var injector = FaultInjector.Over(Collection);
        injector.OnCall(Create, 1, () => CreateRealSearchAsync(new BsonDocument("dynamic", true), VectorName, waitQueryable: false));
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);

        MongoDBIndexMismatchException exception =
            await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => manager.EnsureVectorSearchIndexAsync());

        Assert.Contains("found type 'search'", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, injector.CallCount(Update));
    }

    // ---- Update. The server decides what a vector index update does (R-063), so these tests branch on its version.
    // Atlas Local 8.3.2 (mongot 1.69.0) rejects every vector updateSearchIndex ('Command updateSearchIndex failed:
    // "mappings" is required.'), so there a vector update that "succeeds but leaves the definition stale" can't happen
    // and the test proves the rejection surfaces and leaves the index alone. Atlas Local 9.0.9 (mongot 1.80.0) and real
    // Atlas accept the update, so there the update really happens and the test replaces the post-update listing with the
    // old definition (as the search index's test below does) to prove the manager's re-inspection catches a stale result.

    [Fact]
    public async Task EnsureVectorHandlesAnUpdateOfAStaleIndexAsTheServerAnswersIt()
    {
        TestServerVersion version = await TestServerVersion.GetAsync();
        await CreateRealVectorAsync(VectorDef(dimensions: 99));
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);

        if (!version.AcceptsVectorSearchIndexUpdate)
        {
            // Observed on Atlas Local 8.3.2: the server rejects the update, and the manager reports it.
            MongoDBPersistenceException exception =
                await Assert.ThrowsAsync<MongoDBPersistenceException>(() => manager.EnsureVectorSearchIndexAsync());

            Assert.IsAssignableFrom<MongoException>(exception.InnerException);
            Assert.Equal(1, injector.CallCount(Update));
            Assert.Equal(0, injector.CallCount(Create));
            Assert.Contains("99", (await RealIndexAsync(VectorName))["latestDefinition"].ToJson());
            return;
        }

        // Observed on Atlas Local 9.0.9: the update succeeds. Call 2 of the listing (the manager's re-inspection after the
        // update) is given the old definition again, as if the update had not taken effect: a real listing shows the new
        // one at once, so a stale result can't be produced on demand.
        injector.ReplaceResult(List, 2, Listing(RAGIndexDocuments.ValidVectorIndex(VectorName, "embedding", 99)));

        MongoDBIndexMismatchException mismatch =
            await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => manager.EnsureVectorSearchIndexAsync());

        Assert.Contains("99", mismatch.Message);
        Assert.Equal(1, injector.CallCount(Update));
        Assert.Equal(0, injector.CallCount(Create));
        // The update really happened (it is the listing that was replaced): the real index now has the manager's 3 dimensions.
        BsonDocument listed = await WaitForRealIndexAsync(VectorName, status: "READY");
        Assert.Equal(3, listed["latestDefinition"]["fields"][0]["numDimensions"].ToInt32());
    }

    /// <summary>Polls the real listing until <paramref name="name"/> reports <paramref name="status"/>; bounded.</summary>
    private async Task<BsonDocument> WaitForRealIndexAsync(string name, string status)
    {
        DateTime stop = DateTime.UtcNow + IndexDeadline;
        while (true)
        {
            BsonDocument? index = (await RAGSearchHelpers.ListIndexesAsync(Collection)).FirstOrDefault(i => i["name"] == name);
            if (index is not null && index["status"] == status)
            {
                return index;
            }

            Assert.True(DateTime.UtcNow < stop, $"Search index '{name}' did not reach {status} within {IndexDeadline.TotalSeconds:0} s.");
            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    [Fact]
    public async Task EnsureSearchThrowsMismatchWhenTheIndexStillDoesNotMatchAfterUpdating()
    {
        await CreateRealSearchAsync(FieldMappings(("other_text", "string")));
        var injector = FaultInjector.Over(Collection);
        // Simulates a stale listing: call 1 (the lookup) is real and sees the stale definition, the real update then
        // succeeds, and call 2 (the re-inspection) is given the old definition again, as if the update had not taken
        // effect. The server's own listing would show the new definition, so this can't be produced on demand.
        injector.ReplaceResult(List, 2, Listing(RAGIndexDocuments.ValidSearchIndex(SearchName, textFieldNames: ["other_text"])));
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection, vector: false, search: true);

        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => manager.EnsureSearchIndexAsync());

        Assert.Equal(1, injector.CallCount(Update));
        Assert.Equal(0, injector.CallCount(Create));
        // The update really happened (it is the listing that was replaced): the real index now maps the manager's field.
        Assert.Contains("\"text\"", (await RealIndexAsync(SearchName))["latestDefinition"].ToJson());
    }

    // ---- Wrong index type: a real index of the other type under the same name (Atlas Local allows it).

    [Fact]
    public async Task EnsureVectorThrowsMismatchForWrongIndexTypeWithoutAttemptingUpdate()
    {
        // An existing index of the wrong type ("search" instead of the expected "vectorSearch") must never be
        // treated as something Ensure can automatically reconcile via UpdateAsync.
        await CreateRealSearchAsync(new BsonDocument("dynamic", true), VectorName);
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);

        MongoDBIndexMismatchException exception = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => manager.EnsureVectorSearchIndexAsync());

        Assert.Contains("found type 'search'", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, injector.CallCount(Update));
        Assert.Equal(0, injector.CallCount(Create));
    }

    [Fact]
    public async Task EnsureSearchThrowsMismatchForWrongIndexTypeWithoutAttemptingUpdate()
    {
        // An existing index of the wrong type ("vectorSearch" instead of the expected "search") must never be
        // treated as something Ensure can automatically reconcile via UpdateAsync.
        await Collection.SearchIndexes.CreateOneAsync(new CreateSearchIndexModel(
            SearchName,
            SearchIndexType.VectorSearch,
            VectorSearchIndexEquivalence.BuildDefinition(new MongoDBVectorSearchIndexDefinition(SearchName, "embedding", 3))));
        await RAGSearchHelpers.WaitForIndexAsync(Collection, SearchName, queryable: true, IndexDeadline);
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection, vector: false, search: true);

        MongoDBIndexMismatchException exception = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => manager.EnsureSearchIndexAsync());

        Assert.Contains("found type 'vectorsearch'", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, injector.CallCount(Update));
        Assert.Equal(0, injector.CallCount(Create));
    }

    // ---- Index states the server can't be held in: BUILDING and FAILED listings.

    [Fact(Timeout = 60_000)]
    public async Task EnsureWithWaitUntilReadyPollsThroughBuildingToReady()
    {
        var injector = FaultInjector.Over(Collection);
        // Call 1 (the lookup) is real: the index is missing, so the manager creates it (real) and call 2 (the
        // re-inspection) is real too (PENDING). Call 3 simulates the index not being listed yet right after the create (an
        // empty listing: a real server lists it at once, so this race can't be produced on demand), which the readiness wait
        // must retry rather than fail on. Calls 4 and 5 simulate an index that is still BUILDING for two polls: a real index
        // is queryable after about a second, so a chosen number of BUILDING polls can't be held. Call 6 is real and sees the
        // real index once it is queryable.
        injector.ReplaceResult(List, 3, Listing());
        injector.ReplaceResult(List, 4, Listing(BuildingVector()));
        injector.ReplaceResult(List, 5, Listing(BuildingVector()));
        var clock = new ObservedClock();
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);
        manager.TimeProvider = clock;
        TimeSpan interval = TimeSpan.FromSeconds(1);

        Task<MongoDBIndexInfo> ensure = manager.EnsureVectorSearchIndexAsync(
            waitUntilReady: true,
            timeout: TimeSpan.FromMinutes(30),
            pollInterval: interval);

        // The clock moves only while the manager sits in a poll delay (1 s, 2 s, then 4 s: the delay doubles), never during
        // a real server call. Before releasing the real poll, let the real index finish building on the real clock.
        await ObservedClock.WaitForPollDelayAsync(clock, interval);
        clock.Advance(interval);
        await ObservedClock.WaitForPollDelayAsync(clock, interval + interval);
        clock.Advance(interval + interval);
        await ObservedClock.WaitForPollDelayAsync(clock, interval + interval + interval + interval);
        await RAGSearchHelpers.WaitForIndexAsync(Collection, VectorName, queryable: true, IndexDeadline);
        clock.Advance(interval + interval + interval + interval);
        await HangGuard.WaitAsync(ensure, "the readiness wait");
        MongoDBIndexInfo info = await ensure;

        Assert.Equal(MongoDBIndexStatus.Ready, info.Status);
        Assert.Equal(6, injector.CallCount(List));
        Assert.Equal(1, injector.CallCount(Create));
        Assert.Equal(0, injector.CallCount(Update));
    }

    [Fact(Timeout = 60_000)]
    public async Task WaitUntilVectorSearchIndexReadyThrowsStableTimeoutOnDeadline()
    {
        await CreateRealVectorAsync();
        var injector = FaultInjector.Over(Collection);
        // Simulates an index that stays BUILDING for ever (a real one is queryable after about a second).
        var firstInspection = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<IAsyncCursor<BsonDocument>, IAsyncCursor<BsonDocument>> building = Listing(BuildingVector());
        injector.ReplaceResultFromCall<IAsyncCursor<BsonDocument>>(List, 1, real =>
        {
            IAsyncCursor<BsonDocument> replaced = building(real);
            firstInspection.TrySetResult(true);
            return replaced;
        });
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);
        var clock = new ObservedClock();
        manager.TimeProvider = clock;

        Task<MongoDBIndexInfo> wait = manager.WaitUntilVectorSearchIndexReadyAsync(
            timeout: TimeSpan.FromSeconds(30),
            pollInterval: TimeSpan.FromSeconds(1));
        // The clock must not move while a real server call is in flight: the manager gives each attempt a deadline on this
        // same clock, so a call that overlapped the advance would end as a bare timeout instead of the BUILDING result.
        // So wait for the first (real) inspection to be answered and for the manager to sit in its poll delay, then move
        // past the deadline in one step.
        await HangGuard.WaitAsync(firstInspection.Task, "the first inspection");
        await ObservedClock.WaitForPollDelayAsync(clock, TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(31));

        MongoDBTimeoutException exception = await Assert.ThrowsAsync<MongoDBTimeoutException>(() => wait);

        // The timeout carries the last BUILDING (not ready) result, never a bare TimeoutException.
        Assert.IsAssignableFrom<MongoDBIndexNotReadyException>(exception.InnerException);
    }

    [Fact(Timeout = 60_000)]
    public async Task EnsureHybridSharesOneOverallDeadlineAcrossBothIndexesInsteadOfDoublingIt()
    {
        // Both real indexes exist and are queryable. The listings are replaced so the vector index is BUILDING for two
        // polls (consuming 7 s + 14 s of the shared 100 s budget through the doubling poll delays) and is then real and
        // READY, and the search index is BUILDING for ever. It must run out against the 79 s that remain of the shared
        // deadline after the vector wait. With an independent budget per index the search wait would still have 100 s left
        // after the 80 s step below and never throw.
        await CreateRealVectorAsync();
        await CreateRealSearchAsync();
        var injector = FaultInjector.Over(Collection);
        // Calls 1 and 2 (the vector index's lookup and re-inspection) are real. Calls 3 and 4 simulate the vector index
        // BUILDING for two polls, call 5 is real (READY). From call 6 on the search index is simulated BUILDING for ever:
        // the real one is queryable, and the server can't be held in a BUILDING state for a chosen time.
        injector.ReplaceResult(List, 3, Listing(BuildingVector()));
        injector.ReplaceResult(List, 4, Listing(BuildingVector()));
        injector.ReplaceResultFromCall(List, 6, Listing(BuildingSearch()));
        var clock = new ObservedClock();
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection, search: true);
        manager.TimeProvider = clock;
        TimeSpan interval = TimeSpan.FromSeconds(7);
        TimeSpan timeout = TimeSpan.FromSeconds(100);

        Task ensure = manager.EnsureHybridAsync(waitUntilReady: true, timeout: timeout, pollInterval: interval);

        // The vector wait: 7 s then 14 s delays, each released once the manager sits in it (never during a real call).
        await ObservedClock.WaitForPollDelayAsync(clock, interval);
        clock.Advance(interval);
        await ObservedClock.WaitForPollDelayAsync(clock, interval + interval);
        clock.Advance(interval + interval);
        // The search wait's first poll (BUILDING) registers its own 7 s delay: the second timer due after 7 s.
        await ObservedClock.WaitForPollDelayAsync(clock, interval, count: 2);
        // 21 s are used; 79 s remain of the shared deadline. 80 s exhausts it (not an independent 100 s).
        clock.Advance(TimeSpan.FromSeconds(80));
        await HangGuard.WaitAsync(
            Task.WhenAny(ensure), "the Hybrid wait to time out against the shared deadline", TimeSpan.FromSeconds(10));

        MongoDBTimeoutException exception = await Assert.ThrowsAsync<MongoDBTimeoutException>(() => ensure);

        Assert.Contains(SearchName, exception.Message);
        // The search index was actually polled with the remaining budget (the last NotReady is the inner exception); the
        // "budget already exhausted" branch would carry a plain TimeoutException instead.
        Assert.IsAssignableFrom<MongoDBIndexNotReadyException>(exception.InnerException);
        // 5 inspections for the vector index and its wait, 2 for the search lookup, then exactly one search poll.
        Assert.Equal(8, injector.CallCount(List));
        Assert.Equal(0, injector.CallCount(Create));
        Assert.Equal(0, injector.CallCount(Update));
    }

    [Fact(Timeout = 30_000)]
    public async Task WaitUntilVectorSearchIndexReadyThrowsFailedExceptionImmediatelyWithoutPolling()
    {
        await CreateRealVectorAsync();
        var injector = FaultInjector.Over(Collection);
        // Simulates a FAILED index build; the server can't be made to fail one on demand.
        injector.ReplaceResultFromCall(List, 1, Listing(FailedVector()));
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);

        // A terminal Failed build never becomes ready on its own, so this must never be retried: exactly one
        // inspection call is made before the actionable, non-transient failure is thrown, regardless of the
        // configured timeout/pollInterval. The real clock with a long timeout: nothing here polls, and a fake clock that
        // runs ahead during the real call could let a timeout win over the failure.
        await Assert.ThrowsAsync<MongoDBIndexFailedException>(
            () => manager.WaitUntilVectorSearchIndexReadyAsync(
                timeout: TimeSpan.FromMinutes(5),
                pollInterval: TimeSpan.FromSeconds(1)));

        Assert.Equal(1, injector.CallCount(List));
    }

    [Fact(Timeout = 60_000)]
    public async Task WaitUntilVectorSearchIndexReadyThreadsThePerAttemptTokenIntoEveryInspection()
    {
        // The private WaitUntilReadyAsync helper previously closed over the caller's own cancellationToken when
        // building its validateReadyAsync callback instead of receiving BoundedExponentialPolling's per-attempt
        // token, so a hung call inside the listing would not have been bounded by the per-attempt deadline. Every
        // ListAsync call made while polling must therefore observe a token that is always cancellable
        // (CanBeCanceled == true), proving it is the bounded per-attempt token and never the caller's un-cancellable
        // default(CancellationToken).
        //
        // Differs from the double: the index is a real one, and how soon it is queryable depends on server load. The first
        // two inspections are therefore replaced with a BUILDING listing (a long BUILDING phase can't be produced on
        // demand), so there are always at least three inspections whatever the load. Each of the first twelve is observed
        // (a call has one rule, so the observer rides on the replacement for calls 1 and 2); the fake clock only moves
        // between real calls.
        await CreateRealVectorAsync(waitQueryable: false);
        var injector = FaultInjector.Over(Collection);
        var tokens = new ConcurrentQueue<CancellationToken>();
        Func<object?[], Task> capture = args =>
        {
            tokens.Enqueue(args.OfType<CancellationToken>().LastOrDefault());
            return Task.CompletedTask;
        };
        for (int call = 1; call <= 12; call++)
        {
            if (call <= 2)
            {
                injector.ReplaceResult<IAsyncCursor<BsonDocument>>(List, call, capture, Listing(BuildingVector()));
            }
            else
            {
                injector.OnCall(List, call, capture);
            }
        }

        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);
        var clock = new ObservedClock();
        manager.TimeProvider = clock;
        TimeSpan interval = TimeSpan.FromSeconds(1);

        // A day-long deadline keeps every per-attempt deadline timer far from any poll delay.
        Task<MongoDBIndexInfo> wait = manager.WaitUntilVectorSearchIndexReadyAsync(
            timeout: TimeSpan.FromDays(1),
            pollInterval: interval,
            cancellationToken: CancellationToken.None);
        await AdvancePollsUntilCompletedAsync(clock, wait, interval);
        MongoDBIndexInfo info = await wait;

        Assert.Equal(MongoDBIndexStatus.Ready, info.Status);
        int inspections = injector.CallCount(List);
        Assert.True(inspections >= 3, $"Expected at least three inspections, saw {inspections}.");
        // Only the first twelve inspections are observed; a slow index can need more, and those are simply not captured.
        Assert.Equal(Math.Min(inspections, 12), tokens.Count);
        Assert.All(tokens, token => Assert.True(token.CanBeCanceled));
    }

    [Fact]
    public async Task WaitUntilVectorSearchIndexReadyMakesExactlyOneInspectionPerAttemptAndReturnsTheValidatedSnapshot()
    {
        // A prior version validated the index and then performed a second, separate re-fetch of the same index just to
        // build the returned MongoDBIndexInfo. If a concurrent mutation landed between those two fetches, the returned info
        // would silently reflect a *different* document than the one actually proven ready. The real index is READY on
        // the very first inspection, so a double fetch shows up as a call count of 2 instead of 1. (The double also queued a
        // not-queryable second document to catch the re-fetch; a real server has no such state to queue.)
        await CreateRealVectorAsync();
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);

        MongoDBIndexInfo info = await manager.WaitUntilVectorSearchIndexReadyAsync(
            timeout: TimeSpan.FromSeconds(30),
            pollInterval: TimeSpan.FromSeconds(1));

        Assert.Equal(MongoDBIndexStatus.Ready, info.Status);
        Assert.True(info.Queryable);
        Assert.Equal(1, injector.CallCount(List));
    }

    [Fact]
    public async Task WaitUntilSearchIndexReadyMakesExactlyOneInspectionPerAttemptAndReturnsTheValidatedSnapshot()
    {
        // Mirrors the vector test above for the Search index's independent ValidateSearchSnapshotAsync helper.
        await CreateRealSearchAsync();
        var injector = FaultInjector.Over(Collection);
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection, vector: false, search: true);

        MongoDBIndexInfo info = await manager.WaitUntilSearchIndexReadyAsync(
            timeout: TimeSpan.FromSeconds(30),
            pollInterval: TimeSpan.FromSeconds(1));

        Assert.Equal(MongoDBIndexStatus.Ready, info.Status);
        Assert.True(info.Queryable);
        Assert.Equal(1, injector.CallCount(List));
    }

    [Fact]
    public async Task EnsureVectorThrowsFailedExceptionWithoutAutomaticallyRepairingIt()
    {
        await CreateRealVectorAsync();
        var injector = FaultInjector.Over(Collection);
        // Simulates a FAILED index build whose definition still matches; the server can't be made to fail one on demand.
        injector.ReplaceResultFromCall(List, 1, Listing(FailedVector()));
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);

        // The Failed index's definition still matches, so isCompatible is true and Ensure never attempts an
        // update -- a terminal build failure is never something Ensure silently repairs; that must be explicit.
        await Assert.ThrowsAsync<MongoDBIndexFailedException>(() => manager.EnsureVectorSearchIndexAsync());

        Assert.Equal(0, injector.CallCount(Update));
        Assert.Equal(0, injector.CallCount(Create));
    }

    [Fact]
    public async Task EnsureVectorThrowsFailedExceptionForMismatchedDefinitionWithoutAttemptingUpdate()
    {
        // Unlike the test above (a Failed index whose definition still happens to match), here the Failed index's
        // definition also does NOT match (different dimensions). Before the fix, Ensure's reconciliation only inspected
        // isCompatible -- a mismatched definition -- and would call UpdateAsync attempting to automatically "repair" a
        // terminal Failed build. The real index has the 99-dimension definition.
        await CreateRealVectorAsync(VectorDef(dimensions: 99));
        var injector = FaultInjector.Over(Collection);
        // Simulates a FAILED index build with that (real) 99-dimension definition; the server can't be made to fail one.
        injector.ReplaceResultFromCall(List, 1, Listing(FailedVector(99)));
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);

        await Assert.ThrowsAsync<MongoDBIndexFailedException>(() => manager.EnsureVectorSearchIndexAsync());

        Assert.Equal(0, injector.CallCount(Update));
        Assert.Equal(0, injector.CallCount(Create));
    }

    [Fact]
    public async Task EnsureSearchThrowsFailedExceptionWithoutAutomaticallyRepairingIt()
    {
        await CreateRealSearchAsync();
        var injector = FaultInjector.Over(Collection);
        // Simulates a FAILED index build whose definition still matches; the server can't be made to fail one on demand.
        injector.ReplaceResultFromCall(List, 1, Listing(FailedSearch()));
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection, vector: false, search: true);

        // The Failed index's definition still matches, so isCompatible is true and Ensure never attempts an
        // update -- a terminal build failure is never something Ensure silently repairs; that must be explicit.
        await Assert.ThrowsAsync<MongoDBIndexFailedException>(() => manager.EnsureSearchIndexAsync());

        Assert.Equal(0, injector.CallCount(Update));
        Assert.Equal(0, injector.CallCount(Create));
    }

    [Fact]
    public async Task EnsureSearchThrowsFailedExceptionForMismatchedDefinitionWithoutAttemptingUpdate()
    {
        // Unlike the test above (a Failed index whose definition still happens to match), here the Failed index's
        // definition also does NOT match (a different mapped text field). Ensure must never attempt an update on a
        // Failed index regardless of whether its definition happens to be compatible or mismatched.
        await CreateRealSearchAsync(FieldMappings(("other_text", "string")));
        var injector = FaultInjector.Over(Collection);
        // Simulates a FAILED index build with that (real) other_text definition; the server can't be made to fail one.
        injector.ReplaceResultFromCall(List, 1, Listing(FailedSearch("other_text")));
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection, vector: false, search: true);

        await Assert.ThrowsAsync<MongoDBIndexFailedException>(() => manager.EnsureSearchIndexAsync());

        Assert.Equal(0, injector.CallCount(Update));
        Assert.Equal(0, injector.CallCount(Create));
    }

    // ---- Server errors the real server can't be made to produce (privilege and others), injected before the call.

    [Fact]
    public async Task EnsureSurfacesPrivilegeErrorTightlyOnCreateFailure()
    {
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(Create, 1, Unauthorized("not authorized on db"));
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);

        await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => manager.EnsureVectorSearchIndexAsync());

        Assert.Equal(1, injector.CallCount(Create));
        Assert.Empty(await RAGSearchHelpers.ListIndexesAsync(Collection));
    }

    [Fact]
    public async Task EnsureSurfacesPersistenceErrorForNonPrivilegeFailure()
    {
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(Create, 1, ServerErrors.CommandFailed(999, "InternalError", "server exploded"));
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);

        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => manager.EnsureVectorSearchIndexAsync());

        Assert.Equal(1, injector.CallCount(Create));
    }

    [Fact]
    public async Task UpdateSurfacesPrivilegeErrorTightly()
    {
        await CreateRealVectorAsync();
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(Update, 1, Unauthorized());
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);

        await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => manager.UpdateVectorSearchIndexAsync());

        Assert.Equal(1, injector.CallCount(Update));
    }

    [Fact]
    public async Task DropSearchSurfacesPrivilegeErrorTightly()
    {
        await CreateRealSearchAsync();
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(Drop, 1, Unauthorized());
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection, vector: false, search: true);

        await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => manager.DropSearchIndexAsync());

        Assert.Equal(1, injector.CallCount(Drop));
        Assert.Equal(SearchName, (await RealIndexAsync(SearchName))["name"].AsString);
    }

    [Fact]
    public async Task UpdateSearchSurfacesPrivilegeErrorTightly()
    {
        await CreateRealSearchAsync();
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(Update, 1, Unauthorized());
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection, vector: false, search: true);

        await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => manager.UpdateSearchIndexAsync());

        Assert.Equal(1, injector.CallCount(Update));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateVectorMapsAServerFailureToAPrivilegeOrPersistenceError(bool unauthorized)
    {
        var injector = FaultInjector.Over(Collection);
        MongoCommandException failure = unauthorized
            ? Unauthorized()
            : ServerErrors.CommandFailed(999, "InternalError", "server exploded");
        injector.FailBefore(Create, 1, failure);
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);

        Exception exception = unauthorized
            ? await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => manager.CreateVectorSearchIndexAsync())
            : await Assert.ThrowsAsync<MongoDBPersistenceException>(() => manager.CreateVectorSearchIndexAsync());

        Assert.Same(failure, exception.InnerException);
        Assert.Equal(1, injector.CallCount(Create));
        Assert.Empty(await RAGSearchHelpers.ListIndexesAsync(Collection));
    }

    [Fact]
    public async Task DropVectorSurfacesPrivilegeErrorTightlyAndLeavesTheIndex()
    {
        await CreateRealVectorAsync();
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(Drop, 1, Unauthorized());
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);

        await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => manager.DropVectorSearchIndexAsync());

        Assert.Equal(1, injector.CallCount(Drop));
        Assert.Equal(VectorName, (await RealIndexAsync(VectorName))["name"].AsString);
    }

    [Fact]
    public async Task DropSurfacesAPersistenceErrorForAFailureThatIsNeitherMissingNorUnauthorized()
    {
        await CreateRealSearchAsync();
        var injector = FaultInjector.Over(Collection);
        MongoCommandException failure = ServerErrors.CommandFailed(999, "InternalError", "server exploded");
        injector.FailBefore(Drop, 1, failure);
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection, vector: false, search: true);

        MongoDBPersistenceException exception =
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => manager.DropSearchIndexAsync());

        Assert.Same(failure, exception.InnerException);
        Assert.Equal(1, injector.CallCount(Drop));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateSearchMapsAServerFailureToAPrivilegeOrPersistenceError(bool unauthorized)
    {
        var injector = FaultInjector.Over(Collection);
        MongoCommandException failure = unauthorized
            ? Unauthorized()
            : ServerErrors.CommandFailed(999, "InternalError", "server exploded");
        injector.FailBefore(Create, 1, failure);
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection, vector: false, search: true);

        Exception exception = unauthorized
            ? await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => manager.CreateSearchIndexAsync())
            : await Assert.ThrowsAsync<MongoDBPersistenceException>(() => manager.CreateSearchIndexAsync());

        Assert.Same(failure, exception.InnerException);
        Assert.Equal(1, injector.CallCount(Create));
        Assert.Empty(await RAGSearchHelpers.ListIndexesAsync(Collection));
    }

    [Fact(Timeout = 60_000)]
    public async Task EnsureHybridReportsTheSharedDeadlineAsExhaustedWhenTheVectorWaitUsedTheWholeBudget()
    {
        // The vector index exists and is queryable, so its wait succeeds on the first poll (listing calls 1 and 2 are the lookup and re-inspection, call 3 the poll). The
        // clock reads one hour later from then on: the vector wait consumed the whole 30 s shared budget, so the search index
        // is never inspected and the manager must report the exhausted deadline (a plain TimeoutException context), not poll.
        await CreateRealVectorAsync();
        var clock = new LeapingClock();
        var injector = FaultInjector.Over(Collection);
        // The leap is set after the real polling listing has completed, so no real call is in flight while the clock moves.
        injector.OnCallCompleted(List, 3, () =>
        {
            clock.Leap(TimeSpan.FromHours(1));
            return Task.CompletedTask;
        });
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection, search: true);
        manager.TimeProvider = clock;

        MongoDBTimeoutException exception = await Assert.ThrowsAsync<MongoDBTimeoutException>(
            () => manager.EnsureHybridAsync(
                waitUntilReady: true, timeout: TimeSpan.FromSeconds(30), pollInterval: TimeSpan.FromSeconds(1)));

        Assert.Contains(SearchName, exception.Message);
        Assert.Contains("already exhausted", exception.Message);
        Assert.IsType<TimeoutException>(exception.InnerException);
        // Only the vector index was inspected (lookup, re-inspection, wait poll); the search index was never touched.
        Assert.Equal(3, injector.CallCount(List));
        Assert.Equal(0, injector.CallCount(Create));
        Assert.Equal(0, injector.CallCount(Update));
        Assert.DoesNotContain(await RAGSearchHelpers.ListIndexesAsync(Collection), index => index["name"] == SearchName);
    }

    /// <summary>A system clock whose reading can be moved forward at once; its timers and delays stay real.</summary>
    private sealed class LeapingClock : TimeProvider
    {
        private long _offsetTicks;

        public void Leap(TimeSpan by) => Interlocked.Add(ref _offsetTicks, (long)(by.TotalSeconds * TimestampFrequency));

        public override long GetTimestamp() => System.GetTimestamp() + Interlocked.Read(ref _offsetTicks);
    }

    [Fact]
    public async Task ListSurfacesPrivilegeErrorDistinctlyFromCapabilityError()
    {
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(List, 1, Unauthorized());
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection, search: true);

        await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => manager.ListIndexesAsync());
    }

    [Fact]
    public async Task ListSurfacesCapabilityErrorForNonPrivilegeFailure()
    {
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(List, 1, ServerErrors.CommandFailed(999, "InternalError", "server exploded"));
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection, search: true);

        await Assert.ThrowsAsync<MongoDBCapabilityException>(() => manager.ListIndexesAsync());
    }

    [Fact(Timeout = 30_000)]
    public async Task WaitUntilReadyPropagatesCancellation()
    {
        var injector = FaultInjector.Over(Collection);
        injector.Hang(List, 1);
        MongoDBRAGIndexManager manager = CreateManager(injector.Collection);
        var clock = new FakeTimeProvider();
        manager.TimeProvider = clock;
        using var cancellation = new CancellationTokenSource();

        // The clock never advances, so only the caller's cancellation can end the wait. The double was cancelled before
        // the first call; here the real first inspection is in flight (hung) when the token is cancelled.
        Task poll = manager.WaitUntilVectorSearchIndexReadyAsync(
            timeout: TimeSpan.FromMinutes(5),
            pollInterval: TimeSpan.FromSeconds(1),
            cancellationToken: cancellation.Token);
        await injector.WaitUntilReachedAsync(List, 1, poll);
        cancellation.Cancel();

        Exception exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll);
        ExceptionChain.AssertNoTimeout(exception);
    }
}
