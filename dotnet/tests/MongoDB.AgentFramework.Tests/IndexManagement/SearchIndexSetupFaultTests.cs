using System.Collections.Concurrent;
using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.AgentFramework.Tests.RAG;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.IndexManagement;

/// <summary>
/// Setup and validation of search indexes in the states a real Atlas Local server can't be made to produce on demand: a
/// rival caller that wins a create race, an index stuck BUILDING or FAILED, a privilege or server error, a listing that
/// never returns. Every call goes through a <see cref="FaultInjector"/> over a real collection. The only server state ever
/// replaced is an index listing, and each use says what it simulates. The setup engine is one for every component, so it is
/// tested here through the retriever, which has both kinds of index.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-index-management")]
[FreshDatabase("Its tests create search indexes and collections, some through failing calls.")]
public sealed class SearchIndexSetupFaultTests : RAGRealServerTestBase
{
    private const string VectorName = "agent_framework_rag_vector";
    private const string SearchName = "agent_framework_rag_search";
    private const string List = "SearchIndexes.ListAsync";
    private const string Create = "SearchIndexes.CreateOneAsync";
    private const string CreateCollection = "Database.CreateCollectionAsync";

    private static readonly TimeSpan IndexDeadline = TimeSpan.FromSeconds(60);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static MongoDBIndexSetupOptions NoWait => new() { WaitUntilReady = false };

    private MongoDBRetriever Retriever(
        IMongoCollection<BsonDocument> collection,
        MongoDBSearchMode mode = MongoDBSearchMode.VectorAnn,
        TimeProvider? clock = null) =>
        CreateProvider(new() { SearchMode = mode }, collection: collection, clock: clock);

    private async Task CreateRealAsync(string name, SearchIndexType type, BsonDocument definition, bool waitQueryable = false)
    {
        await Collection.SearchIndexes.CreateOneAsync(new CreateSearchIndexModel(name, type, definition), Token);
        await RAGSearchHelpers.WaitForIndexAsync(Collection, name, waitQueryable, IndexDeadline);
    }

    private Task CreateRealVectorAsync(int dimensions = 3, bool waitQueryable = false, params string[] filters) =>
        CreateRealAsync(
            VectorName,
            SearchIndexType.VectorSearch,
            VectorSearchIndexEquivalence.BuildDefinition(
                new MongoDBVectorSearchIndexDefinition(VectorName, "embedding", dimensions, filterFieldPaths: filters)),
            waitQueryable);

    private Task CreateRealSearchAsync(BsonDocument? mappings = null, string name = SearchName, bool waitQueryable = false) =>
        CreateRealAsync(
            name,
            SearchIndexType.Search,
            new BsonDocument(
                "mappings",
                mappings ?? new BsonDocument
                {
                    { "dynamic", false },
                    { "fields", new BsonDocument("text", new BsonDocument("type", "string")) },
                }),
            waitQueryable);

    private static Func<IAsyncCursor<BsonDocument>, IAsyncCursor<BsonDocument>> Listing(params BsonDocument[] indexes) =>
        RAGIndexDocuments.Listing(indexes);

    private static BsonDocument WithStatus(BsonDocument index, string status)
    {
        index["status"] = status;
        index["queryable"] = false;
        return index;
    }

    private static BsonDocument Vector(string status, int dimensions = 3) =>
        WithStatus(RAGIndexDocuments.ValidVectorIndex(VectorName, "embedding", dimensions), status);

    private static BsonDocument Search(string status) =>
        WithStatus(RAGIndexDocuments.ValidSearchIndex(SearchName), status);

    private static MongoCommandException Unauthorized() =>
        ServerErrors.CommandFailed(13, "Unauthorized", "not authorized");

    private async Task<BsonDocument> RealIndexAsync(string name) =>
        Assert.Single(await RAGSearchHelpers.ListIndexesAsync(Collection), index => index["name"] == name);

    // ---- A rival creates the index between the lookup and the create. It must differ from ours, because Atlas Local
    // treats an identical duplicate create as a no-op; a differing one is the server's code 68.

    [Fact]
    public async Task ARivalThatCreatedACompatibleIndexFirstIsASuccess()
    {
        var injector = FaultInjector.Over(Collection);
        injector.OnCall(Create, 1, () => CreateRealVectorAsync(filters: "extra_field"));

        await Retriever(injector.Collection).EnsureIndexesAsync(cancellationToken: Token);

        Assert.Equal(1, injector.CallCount(Create));
        Assert.Contains("extra_field", (await RealIndexAsync(VectorName))["latestDefinition"].ToJson(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARivalThatCreatedAnotherDefinitionFirstIsAMismatch(bool wait)
    {
        var injector = FaultInjector.Over(Collection);
        injector.OnCall(Create, 1, () => CreateRealVectorAsync(dimensions: 99));

        MongoDBIndexMismatchException mismatch = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => Retriever(injector.Collection).EnsureIndexesAsync(new() { WaitUntilReady = wait }, Token));

        Assert.Contains("99", mismatch.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARivalThatWinsTheSecondIndexOfThePairIsStillChecked()
    {
        var injector = FaultInjector.Over(Collection);
        injector.OnCall(Create, 2, () => CreateRealSearchAsync(
            new BsonDocument
            {
                { "dynamic", false },
                { "fields", new BsonDocument("other_text", new BsonDocument("type", "string")) },
            }));

        MongoDBIndexMismatchException mismatch = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => Retriever(injector.Collection, MongoDBSearchMode.HybridRrf).EnsureIndexesAsync(NoWait, Token));

        Assert.Contains("'text'", mismatch.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConcurrentSetupCallsAllSucceedAndLeaveOneIndexOfEachKind()
    {
        MongoDBRetriever retriever = Retriever(Collection, MongoDBSearchMode.HybridRrf);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => retriever.EnsureIndexesAsync(NoWait, Token)));

        await RealIndexAsync(VectorName);
        await RealIndexAsync(SearchName);
    }

    // ---- An existing index is checked and never changed.

    [Fact]
    public async Task AnIndexOfTheOtherKindUnderTheNameIsAMismatchThatOffersNoRecreate()
    {
        await CreateRealSearchAsync(new BsonDocument("dynamic", true), VectorName);
        var injector = FaultInjector.Over(Collection);

        MongoDBIndexMismatchException mismatch = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => Retriever(injector.Collection).EnsureIndexesAsync(NoWait, Token));

        Assert.Contains("found type 'search'", mismatch.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("drop it", mismatch.Message, StringComparison.Ordinal);
        Assert.Equal(0, injector.CallCount(Create));
    }

    [Fact]
    public async Task ASearchIndexThatLacksAFieldIsLeftAsItIs()
    {
        await CreateRealSearchAsync(new BsonDocument
        {
            { "dynamic", false },
            { "fields", new BsonDocument("other_text", new BsonDocument { { "type", "string" }, { "analyzer", "lucene.english" } }) },
        });
        var injector = FaultInjector.Over(Collection);

        MongoDBIndexMismatchException mismatch = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => Retriever(injector.Collection, MongoDBSearchMode.FullText).EnsureIndexesAsync(NoWait, Token));

        Assert.Contains("'text'", mismatch.Message, StringComparison.Ordinal);
        Assert.Contains("drop it and call EnsureIndexesAsync again", mismatch.Message, StringComparison.Ordinal);
        Assert.Equal(0, injector.CallCount(Create));
        Assert.Equal(
            "lucene.english",
            (await RealIndexAsync(SearchName))["latestDefinition"]["mappings"]["fields"]["other_text"]["analyzer"]);
    }

    [Fact]
    public async Task ASearchIndexWithSettingsOfItsOwnIsAccepted()
    {
        await CreateRealSearchAsync(new BsonDocument
        {
            { "dynamic", false },
            {
                "fields", new BsonDocument
                {
                    { "text", new BsonDocument { { "type", "string" }, { "analyzer", "lucene.english" } } },
                    { "priority", new BsonDocument("type", "number") },
                }
            },
        });
        var injector = FaultInjector.Over(Collection);
        MongoDBRetriever retriever = Retriever(injector.Collection, MongoDBSearchMode.FullText);

        await retriever.EnsureIndexesAsync(cancellationToken: Token);
        await retriever.ValidateIndexesAsync(Token);

        Assert.Equal(0, injector.CallCount(Create));
    }

    [Fact]
    public async Task ValidationRequiresTheMandatoryFilterFieldAsAFilterAndCreatesNothing()
    {
        await CreateRealVectorAsync(waitQueryable: true);
        var injector = FaultInjector.Over(Collection);
        MongoDBRetriever retriever = CreateProvider(
            new() { MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a") }, collection: injector.Collection);

        MongoDBIndexMismatchException mismatch = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => retriever.ValidateIndexesAsync(Token));

        Assert.Contains("tenant_id", mismatch.Message, StringComparison.Ordinal);
        Assert.Equal(0, injector.CallCount(Create));
        Assert.Equal(0, injector.CallCount(CreateCollection));
    }

    [Fact]
    public async Task HybridValidationNeedsBothIndexes()
    {
        await CreateRealSearchAsync(waitQueryable: true);

        MongoDBIndexMissingException missing = await Assert.ThrowsAsync<MongoDBIndexMissingException>(
            () => Retriever(Collection, MongoDBSearchMode.HybridRrf).ValidateIndexesAsync(Token));

        Assert.Contains(VectorName, missing.Message, StringComparison.Ordinal);
    }

    // ---- BUILDING and FAILED, which the server can't be held in.

    [Fact]
    public async Task WithoutWaitingABuildingIndexIsAcceptedButDoesNotValidate()
    {
        await CreateRealVectorAsync();
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult(List, 1, Listing(Vector("BUILDING")));
        injector.ReplaceResult(List, 2, Listing(Vector("BUILDING")));
        MongoDBRetriever retriever = Retriever(injector.Collection);

        await retriever.EnsureIndexesAsync(NoWait, Token);
        await Assert.ThrowsAsync<MongoDBIndexNotReadyException>(() => retriever.ValidateIndexesAsync(Token));
    }

    [Theory]
    [InlineData(MongoDBSearchMode.VectorAnn, 3)]
    [InlineData(MongoDBSearchMode.VectorAnn, 99)]
    [InlineData(MongoDBSearchMode.FullText, 3)]
    public async Task AFailedIndexFailsAtOnceAndIsNotRepaired(MongoDBSearchMode mode, int dimensions)
    {
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult(
            List, 1, Listing(mode == MongoDBSearchMode.FullText ? Search("FAILED") : Vector("FAILED", dimensions)));

        await Assert.ThrowsAsync<MongoDBIndexFailedException>(
            () => Retriever(injector.Collection, mode).EnsureIndexesAsync(cancellationToken: Token));

        Assert.Equal(1, injector.CallCount(List));
        Assert.Equal(0, injector.CallCount(Create));
    }

    [Fact]
    public async Task ValidationReportsAFailedIndex()
    {
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult(List, 1, Listing(Vector("FAILED")));

        await Assert.ThrowsAsync<MongoDBIndexFailedException>(
            () => Retriever(injector.Collection).ValidateIndexesAsync(Token));
    }

    [Fact(Timeout = 60_000)]
    public async Task SetupWaitsThroughAListingThatLagsAndABuildUntilTheIndexIsReady()
    {
        // Call 1 (the lookup) is real and finds nothing, so the index is created. Call 2 simulates the new index not being
        // listed yet, call 3 it still BUILDING; call 4 is real, once the index is queryable.
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult(List, 2, Listing());
        injector.ReplaceResult(List, 3, Listing(Vector("BUILDING")));
        var clock = new ObservedClock();
        TimeSpan first = TimeSpan.FromSeconds(1);

        Task ensure = Retriever(injector.Collection, clock: clock).EnsureIndexesAsync(cancellationToken: Token);

        await ObservedClock.WaitForPollDelayAsync(clock, first);
        clock.Advance(first);
        await ObservedClock.WaitForPollDelayAsync(clock, first + first);
        await RAGSearchHelpers.WaitForIndexAsync(Collection, VectorName, queryable: true, IndexDeadline);
        clock.Advance(first + first);
        await HangGuard.WaitAsync(ensure, "the readiness wait");
        await ensure;

        Assert.Equal(4, injector.CallCount(List));
        Assert.Equal(1, injector.CallCount(Create));
    }

    // ---- DELETING and DOES_NOT_EXIST, which MongoDB documents and Atlas Local, where a drop is over at once, never shows.

    // The advice about an index that differs is to drop it and run the setup again, so the old definition can still be listed.
    [Fact(Timeout = 60_000)]
    public async Task SetupWaitsForAnIndexThatIsBeingDeletedAndCreatesItAgain()
    {
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult(List, 1, Listing(Vector("DELETING", dimensions: 99)));
        var states = new List<string>();
        var progress = new Recorder(states);

        await Retriever(injector.Collection).EnsureIndexesAsync(new() { Progress = progress }, Token);

        Assert.Equal(1, injector.CallCount(Create));
        Assert.Equal("DELETING", states[0]);
        Assert.Equal("READY", states[^1]);
        Assert.True((await RealIndexAsync(VectorName))["queryable"].ToBoolean());
    }

    // The listing lagged behind the drop, and the create said that the index exists.
    [Fact(Timeout = 60_000)]
    public async Task AnIndexSeenToBeDeletedOnlyAfterTheCreateIsCreatedAgain()
    {
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(Create, 1, ServerErrors.CommandFailed(68, "IndexAlreadyExists", "index already exists"));
        injector.ReplaceResult(List, 2, Listing(Vector("DELETING", dimensions: 99)));

        await Retriever(injector.Collection).EnsureIndexesAsync(cancellationToken: Token);

        Assert.Equal(2, injector.CallCount(Create));
        Assert.True((await RealIndexAsync(VectorName))["queryable"].ToBoolean());
    }

    // The create said that the index exists, and it was gone before it was ever listed.
    [Fact(Timeout = 60_000)]
    public async Task AnIndexThatExistedOnlyForTheCreateIsCreatedAgain()
    {
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(Create, 1, ServerErrors.CommandFailed(68, "IndexAlreadyExists", "index already exists"));

        await Retriever(injector.Collection).EnsureIndexesAsync(new() { Timeout = TimeSpan.FromSeconds(30) }, Token);

        Assert.Equal(2, injector.CallCount(Create));
        Assert.True((await RealIndexAsync(VectorName))["queryable"].ToBoolean());
    }

    [Fact(Timeout = 60_000)]
    public async Task CreatingADeletedIndexAgainIsRetriedWhileTheSearchServiceStarts()
    {
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult(List, 1, Listing(Vector("DELETING")));
        injector.FailBefore(Create, 1, ServerErrors.CommandFailed(
            125, "CommandFailed", "Error connecting to Search Index Management service."));

        await Retriever(injector.Collection).EnsureIndexesAsync(new() { Timeout = TimeSpan.FromSeconds(30) }, Token);

        Assert.Equal(2, injector.CallCount(Create));
        Assert.True((await RealIndexAsync(VectorName))["queryable"].ToBoolean());
    }

    [Fact(Timeout = 60_000)]
    public async Task TheOtherIndexIsCreatedWhileOneIsStillBeingDeleted()
    {
        // Call 1 looks the vector index up and call 2 the search index, which is not there. The rest wait for the first.
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult(List, 1, Listing(Vector("DELETING")));
        injector.ReplaceResultFromCall(List, 3, Listing(Vector("DELETING")));

        var clock = new ObservedClock();

        Task ensure = Retriever(injector.Collection, MongoDBSearchMode.HybridRrf, clock)
            .EnsureIndexesAsync(new() { Timeout = TimeSpan.FromSeconds(100) }, Token);
        // The first wait between two looks. Only then does the time run out.
        await ObservedClock.WaitForPollDelayAsync(clock, TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(101));
        await HangGuard.WaitAsync(Task.WhenAny(ensure), "the deadline", TimeSpan.FromSeconds(10));

        MongoDBTimeoutException timeout = await Assert.ThrowsAsync<MongoDBTimeoutException>(() => ensure);
        Assert.Contains(VectorName, timeout.Message, StringComparison.Ordinal);
        await RealIndexAsync(SearchName);
    }

    [Fact]
    public async Task WithoutWaitingAnIndexThatIsBeingDeletedIsNotTakenForOneThatIsThere()
    {
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult(List, 1, Listing(Vector("DELETING", dimensions: 99)));

        MongoDBIndexNotReadyException deleting = await Assert.ThrowsAsync<MongoDBIndexNotReadyException>(
            () => Retriever(injector.Collection).EnsureIndexesAsync(NoWait, Token));

        Assert.Contains("being deleted", deleting.Message, StringComparison.Ordinal);
        Assert.Equal(0, injector.CallCount(Create));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIndexListedAsNotExistingIsCreated(bool wait)
    {
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult(List, 1, Listing(Vector("DOES_NOT_EXIST")));

        await Retriever(injector.Collection).EnsureIndexesAsync(new() { WaitUntilReady = wait }, Token);

        Assert.Equal(1, injector.CallCount(Create));
    }

    [Theory]
    [InlineData("DOES_NOT_EXIST")]
    [InlineData("DELETING")]
    public async Task ValidationReportsAnIndexThatIsGoneOrGoingAsMissing(string status)
    {
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult(List, 1, Listing(Vector(status, dimensions: 99)));

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(
            () => Retriever(injector.Collection).ValidateIndexesAsync(Token));
    }

    // The manager this replaces called this an error. The listing can lag behind the create, so it is not one.
    [Fact]
    public async Task WithoutWaitingAListingThatLagsBehindTheCreateIsNotAnError()
    {
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult(List, 2, Listing());

        await Retriever(injector.Collection).EnsureIndexesAsync(NoWait, Token);

        Assert.Equal(1, injector.CallCount(Create));
    }

    [Fact(Timeout = 60_000)]
    public async Task BothIndexesShareOneDeadline()
    {
        await CreateRealVectorAsync(waitQueryable: true);
        await CreateRealSearchAsync(waitQueryable: true);
        // Calls 1 and 2 look both up. Calls 3 and 4 simulate the vector index BUILDING, call 5 is real (READY). From call 6
        // on the search index is simulated BUILDING for ever.
        var injector = FaultInjector.Over(Collection);
        injector.ReplaceResult(List, 3, Listing(Vector("BUILDING")));
        injector.ReplaceResult(List, 4, Listing(Vector("BUILDING")));
        injector.ReplaceResultFromCall(List, 6, Listing(Search("BUILDING")));
        var clock = new ObservedClock();
        TimeSpan first = TimeSpan.FromSeconds(1);

        Task ensure = Retriever(injector.Collection, MongoDBSearchMode.HybridRrf, clock)
            .EnsureIndexesAsync(new() { Timeout = TimeSpan.FromSeconds(100) }, Token);

        await ObservedClock.WaitForPollDelayAsync(clock, first);
        clock.Advance(first);
        await ObservedClock.WaitForPollDelayAsync(clock, first + first);
        clock.Advance(first + first);
        // The search wait's first delay: the second timer due after one second.
        await ObservedClock.WaitForPollDelayAsync(clock, first, count: 2);
        // 3 s are used, so 97 s remain of the shared deadline; a deadline of its own would still have 100 s.
        clock.Advance(TimeSpan.FromSeconds(98));
        await HangGuard.WaitAsync(Task.WhenAny(ensure), "the shared deadline", TimeSpan.FromSeconds(10));

        MongoDBTimeoutException timeout = await Assert.ThrowsAsync<MongoDBTimeoutException>(() => ensure);
        Assert.Contains(SearchName, timeout.Message, StringComparison.Ordinal);
        Assert.IsType<MongoDBIndexNotReadyException>(timeout.InnerException);
    }

    [Fact]
    public async Task ADeadlineUsedUpByTheFirstIndexLeavesTheSecondUnpolled()
    {
        await CreateRealVectorAsync(waitQueryable: true);
        await CreateRealSearchAsync(waitQueryable: true);
        var clock = new LeapingClock();
        var injector = FaultInjector.Over(Collection);
        // Calls 1 and 2 look both up, call 3 finds the vector index READY. The clock then reads an hour later.
        injector.OnCallCompleted(List, 3, () =>
        {
            clock.Leap(TimeSpan.FromHours(1));
            return Task.CompletedTask;
        });

        MongoDBTimeoutException timeout = await Assert.ThrowsAsync<MongoDBTimeoutException>(
            () => Retriever(injector.Collection, MongoDBSearchMode.HybridRrf, clock)
                .EnsureIndexesAsync(new() { Timeout = TimeSpan.FromSeconds(30) }, Token));

        Assert.Contains(SearchName, timeout.Message, StringComparison.Ordinal);
        Assert.IsType<TimeoutException>(timeout.InnerException);
        Assert.Equal(3, injector.CallCount(List));
    }

    [Fact(Timeout = 30_000)]
    public async Task CancellationEndsAHungListingAsACancellationNotATimeout()
    {
        var injector = FaultInjector.Over(Collection).Hang(List, 1);
        using var cancellation = new CancellationTokenSource();

        Task ensure = Retriever(injector.Collection, clock: new ObservedClock())
            .EnsureIndexesAsync(cancellationToken: cancellation.Token);
        await injector.WaitUntilReachedAsync(List, 1, ensure);
        cancellation.Cancel();

        Exception exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ensure);
        ExceptionChain.AssertNoTimeout(exception);
    }

    [Fact(Timeout = 60_000)]
    public async Task EveryListingOfAWaitIsBoundedByTheDeadline()
    {
        await CreateRealVectorAsync(waitQueryable: true);
        var injector = FaultInjector.Over(Collection);
        var tokens = new ConcurrentQueue<CancellationToken>();
        for (int call = 1; call <= 2; call++)
        {
            injector.OnCall(List, call, args =>
            {
                tokens.Enqueue(args.OfType<CancellationToken>().LastOrDefault());
                return Task.CompletedTask;
            });
        }

        await Retriever(injector.Collection).EnsureIndexesAsync(cancellationToken: CancellationToken.None);

        Assert.Equal(2, tokens.Count);
        Assert.All(tokens, token => Assert.True(token.CanBeCanceled));
    }

    // ---- Server errors, injected before the call.

    [Theory]
    [InlineData(List, 13, typeof(MongoDBIndexPrivilegeException))]
    [InlineData(List, 999, typeof(MongoDBCapabilityException))]
    [InlineData(Create, 13, typeof(MongoDBIndexPrivilegeException))]
    [InlineData(Create, 999, typeof(MongoDBPersistenceException))]
    public async Task ServerErrorsOfRetrieverSetupAreMappedAndNotRetried(string method, int code, Type expected)
    {
        MongoCommandException failure = code == 13 ? Unauthorized() : ServerErrors.CommandFailed(code, "InternalError", "boom");
        var injector = FaultInjector.Over(Collection).FailBefore(method, 1, failure);

        Exception? thrown = await Record.ExceptionAsync(
            () => Retriever(injector.Collection).EnsureIndexesAsync(cancellationToken: Token));

        Assert.IsType(expected, thrown);
        Assert.Same(failure, thrown!.InnerException);
        Assert.Equal(1, injector.CallCount(method));
    }

    [Theory]
    [InlineData(List, 13, typeof(MongoDBIndexPrivilegeException))]
    [InlineData(List, 999, typeof(MongoDBRetrievalException))]
    [InlineData(Create, 13, typeof(MongoDBIndexPrivilegeException))]
    [InlineData(Create, 999, typeof(MongoDBPersistenceException))]
    public async Task ServerErrorsOfMemorySetupAreMappedAndNotRetried(string method, int code, Type expected)
    {
        MongoCommandException failure = code == 13 ? Unauthorized() : ServerErrors.CommandFailed(code, "InternalError", "boom");
        var injector = FaultInjector.Over(Collection).FailBefore(method, 1, failure);
        var memory = new MongoDBMemoryProvider(
            injector.Collection,
            new Memory.RecordingEmbeddingGenerator(),
            new MongoDBMemoryProviderOptions { ApplicationId = "app", VectorDimensions = 3 });

        Exception? thrown = await Record.ExceptionAsync(() => memory.EnsureIndexesAsync(cancellationToken: Token));

        Assert.IsType(expected, thrown);
        Assert.Same(failure, thrown!.InnerException);
        Assert.Equal(1, injector.CallCount(method));
    }

    // ---- A missing collection, which a search index needs.

    private IMongoCollection<BsonDocument> Missing => Db.Database.GetCollection<BsonDocument>("not_there_yet");

    private async Task<bool> ExistsAsync(string name) =>
        (await (await Db.Database.ListCollectionNamesAsync(cancellationToken: Token)).ToListAsync(Token)).Contains(name);

    [Fact]
    public async Task SetupCreatesAMissingCollectionAlsoWhenCalledConcurrently()
    {
        MongoDBRetriever retriever = Retriever(Missing);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => retriever.EnsureIndexesAsync(NoWait, Token)));

        Assert.True(await ExistsAsync("not_there_yet"));
        Assert.Single(await RAGSearchHelpers.ListIndexesAsync(Missing));
    }

    [Fact]
    public async Task AnotherCallerCreatingTheCollectionFirstIsASuccess()
    {
        var injector = FaultInjector.Over(Missing);
        injector.OnCall(CreateCollection, 1, () => Db.Database.CreateCollectionAsync("not_there_yet"));

        await Retriever(injector.Collection).EnsureIndexesAsync(NoWait, Token);

        Assert.Equal(1, injector.CallCount(CreateCollection));
        Assert.Single(await RAGSearchHelpers.ListIndexesAsync(Missing));
    }

    // A provisioner that may only manage search indexes must not start needing the createCollection privilege.
    [Fact]
    public async Task SetupNeverTriesToCreateACollectionThatExists()
    {
        var injector = FaultInjector.Over(Collection);
        MongoDBRetriever retriever = Retriever(injector.Collection);

        await retriever.EnsureIndexesAsync(NoWait, Token);
        await retriever.EnsureIndexesAsync(NoWait, Token);

        Assert.Equal(0, injector.CallCount(CreateCollection));
    }

    [Fact]
    public async Task AMissingPrivilegeToCreateTheCollectionIsAPrivilegeError()
    {
        // Simulates an identity without createCollection: the test server runs without authentication.
        MongoCommandException denied = Unauthorized();
        var injector = FaultInjector.Over(Missing).FailBefore(CreateCollection, 1, denied);

        MongoDBIndexPrivilegeException exception = await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(
            () => Retriever(injector.Collection).EnsureIndexesAsync(NoWait, Token));

        Assert.Same(denied, exception.InnerException);
    }

    /// <summary>A system clock whose reading can be moved forward at once; its timers and delays stay real.</summary>
    private sealed class LeapingClock : TimeProvider
    {
        private long _offsetTicks;

        public void Leap(TimeSpan by) => Interlocked.Add(ref _offsetTicks, (long)(by.TotalSeconds * TimestampFrequency));

        public override long GetTimestamp() => System.GetTimestamp() + Interlocked.Read(ref _offsetTicks);
    }

    private sealed class Recorder(List<string> states) : IProgress<MongoDBIndexSetupProgress>
    {
        public void Report(MongoDBIndexSetupProgress value) => states.Add(value.State);
    }
}
