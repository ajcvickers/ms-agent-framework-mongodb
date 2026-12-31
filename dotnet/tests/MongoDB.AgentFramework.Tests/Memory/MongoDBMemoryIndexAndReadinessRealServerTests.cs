using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// The provider's own index methods (<c>EnsureVectorSearchIndexAsync</c>, <c>ValidateVectorSearchIndexAsync</c>) against a
/// real Atlas Local server. Readiness polling runs on a <see cref="FakeTimeProvider"/> over a
/// <see cref="FaultInjector"/>; the only server state ever replaced is an index listing (missing or BUILDING), and each
/// use says what it simulates.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
[FreshDatabase("Its tests create, validate and wait for a vector search index.")]
public sealed class MongoDBMemoryIndexAndReadinessRealServerTests : MemoryRealServerTestBase
{
    private const string List = "SearchIndexes.ListAsync";
    private const string Create = "SearchIndexes.CreateOneAsync";

    private static Func<IAsyncCursor<BsonDocument>, IAsyncCursor<BsonDocument>> Listing(params BsonDocument[] indexes) =>
        real =>
        {
            real.Dispose();
            return new ListCursor<BsonDocument>(indexes);
        };

    private static BsonDocument Building() =>
        MemoryIndexDocuments.ValidVectorIndex(
            IndexName, "content_embedding", 3, status: "BUILDING", queryable: false,
            "tenant_id", "application_id", "agent_id", "user_id", "session_id");

    private static Task WaitForPollDelayAsync(ObservedClock clock, TimeSpan pollInterval, int count = 1) =>
        ObservedClock.WaitForPollDelayAsync(clock, pollInterval, count);

    [Fact]
    public async Task EnsureCreatesStructuredVectorDefinitionOnlyWhenExplicitlyCalled()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        MongoDBMemoryProvider provider = CreateProvider(injector.Collection);

        // Storing a memory never creates an index.
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "blue preference")], new MongoDBMemoryScope
        {
            ApplicationId = "app",
            UserId = "u",
        });
        Assert.Equal(0, injector.CallCount(Create));
        Assert.Empty(await ListRealIndexesAsync());

        string name = await provider.EnsureVectorSearchIndexAsync();

        Assert.Equal(IndexName, name);
        Assert.Equal(1, injector.CallCount(Create));
        BsonDocument index = Assert.Single(await ListRealIndexesAsync(), i => i["name"] == IndexName);
        Assert.Equal("vectorSearch", index["type"].AsString);
        BsonArray fields = index["latestDefinition"]["fields"].AsBsonArray;
        BsonDocument vector = fields[0].AsBsonDocument;
        Assert.Equal("vector", vector["type"].AsString);
        Assert.Equal(3, vector["numDimensions"].ToInt32());
        Assert.Equal("content_embedding", vector["path"].AsString);
        Assert.Equal(
            ["tenant_id", "application_id", "agent_id", "user_id", "session_id"],
            fields.Skip(1).Select(f => f["path"].AsString).ToArray());
        Assert.All(fields.Skip(1), f => Assert.Equal("filter", f["type"].AsString));
    }

    // R-081: the first run of every app, before anything has been remembered.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnsureCreatesTheCollectionWhenItDoesNotExist(bool waitUntilReady)
    {
        MongoDBMemoryProvider provider = CreateProvider();

        await provider.EnsureVectorSearchIndexAsync(waitUntilReady, TimeSpan.FromMinutes(1));

        Assert.Single(await ListRealIndexesAsync(), i => i["name"] == IndexName);
        Assert.Equal([CollectionName], await (await Db.Database.ListCollectionNamesAsync()).ToListAsync());
    }

    [Fact]
    public async Task ValidateDoesNotCreateAMissingCollection()
    {
        MongoDBMemoryProvider provider = CreateProvider();

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => provider.ValidateVectorSearchIndexAsync());

        Assert.Empty(await (await Db.Database.ListCollectionNamesAsync()).ToListAsync());
    }

    [Fact]
    public async Task ValidateRejectsMissingAndMismatchedIndexes()
    {
        await PrepareAsync();
        MongoDBMemoryProvider provider = CreateProvider();

        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => provider.ValidateVectorSearchIndexAsync());

        // A real index under the provider's name whose vector path ("embedding") is not the provider's
        // ("content_embedding") and which lacks the scope filter fields.
        await CreateRealIndexAsync(IndexName, Dimensions);
        await WaitQueryableAsync(IndexName);

        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => provider.ValidateVectorSearchIndexAsync());
    }

    [Fact]
    public async Task ValidateRejectsNonVectorSearchIndexType()
    {
        await PrepareAsync();
        await Collection.SearchIndexes.CreateOneAsync(new CreateSearchIndexModel(
            IndexName,
            SearchIndexType.Search,
            new BsonDocument { { "mappings", new BsonDocument("dynamic", true) } }));
        await WaitForIndexListedAsync(IndexName);
        await WaitQueryableAsync(IndexName);
        MongoDBMemoryProvider provider = CreateProvider();

        // Atlas Local accepts a real `search`-type index under the provider's name (the double needed a faked type).
        // The message must name the wrong type: a definition mismatch would also throw MongoDBIndexMismatchException.
        MongoDBIndexMismatchException exception =
            await Assert.ThrowsAsync<MongoDBIndexMismatchException>(() => provider.ValidateVectorSearchIndexAsync());
        Assert.Contains("found type 'search'", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Timeout = 60_000)]
    public async Task ReadinessPollingToleratesMissingAndBuildingAfterCreate()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        // Call 1 is the provider's lookup (real: the index is missing, so it creates it). Calls 2 and 3 are polls that
        // simulate an index that is not listed yet (empty listing) and call 4 simulates one still BUILDING; real
        // Atlas Local lists a created index at once and is queryable after about a second, so those states can't be
        // held for a chosen number of polls. Call 5 reaches the real server.
        injector.ReplaceResult(List, 2, Listing());
        injector.ReplaceResult(List, 3, Listing());
        injector.ReplaceResult(List, 4, Listing(Building()));
        var clock = new ObservedClock();
        MongoDBMemoryProvider provider = CreateProvider(injector.Collection, clock: clock);
        TimeSpan interval = TimeSpan.FromSeconds(1);

        Task<string> ensure = provider.EnsureVectorSearchIndexAsync(
            waitUntilReady: true,
            timeout: TimeSpan.FromMinutes(30),
            pollInterval: interval);

        // The clock moves only while the provider sits in a poll delay, never during a real server call: after each
        // poll has been answered and its delay registered, advance one interval, which releases the next poll.
        for (int poll = 1; poll <= 3; poll++)
        {
            await WaitForPollDelayAsync(clock, interval, poll);
            if (poll == 3)
            {
                // Poll 4 (BUILDING) has been answered; the next poll is real, so let the real index finish building
                // first, on the real clock, then release it.
                await WaitQueryableAsync(IndexName);
            }

            clock.Advance(interval);
        }

        await HangGuard.WaitAsync(ensure, "the readiness wait");
        string name = await ensure;

        Assert.Equal(IndexName, name);
        Assert.Equal(1, injector.CallCount(Create));
        Assert.Equal(5, injector.CallCount(List));
        BsonDocument index = Assert.Single(await ListRealIndexesAsync(), i => i["name"] == IndexName);
        Assert.True(index["queryable"].ToBoolean());
    }

    // Timeout below the 30 s deadline: if the provider measured it on the real clock instead of the seam, the test would
    // only finish after 30 real seconds and fail here.
    [Fact(Timeout = 20_000)]
    public async Task ReadinessDeadlineThrowsStableTimeout()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        // Simulates an index that never appears in the listing: every poll (call 2 on) sees nothing. Call 1 is real.
        var firstPoll = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<IAsyncCursor<BsonDocument>, IAsyncCursor<BsonDocument>> empty = Listing();
        injector.ReplaceResultFromCall<IAsyncCursor<BsonDocument>>(List, 2, real =>
        {
            IAsyncCursor<BsonDocument> replaced = empty(real);
            firstPoll.TrySetResult(true);
            return replaced;
        });
        var clock = new ObservedClock();
        MongoDBMemoryProvider provider = CreateProvider(injector.Collection, clock: clock);

        Task<string> ensure = provider.EnsureVectorSearchIndexAsync(
            waitUntilReady: true,
            timeout: TimeSpan.FromSeconds(30),
            pollInterval: TimeSpan.FromSeconds(1));
        // The clock must not move while a real server call is in flight (the attempt deadline is on this clock): wait
        // until the first poll has been answered and the provider has registered its poll-interval delay on the clock,
        // then move past the deadline in one step.
        await HangGuard.WaitAsync(firstPoll.Task, "the first poll");
        await WaitForPollDelayAsync(clock, TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(31));

        MongoDBTimeoutException exception = await Assert.ThrowsAsync<MongoDBTimeoutException>(() => ensure);

        Assert.IsAssignableFrom<MongoDBIndexException>(exception.InnerException);
    }

    [Fact(Timeout = 60_000)]
    public async Task ReadinessPollingPropagatesCancellation()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        // Simulates an index that is BUILDING at the first poll (call 2), so the provider waits out its poll interval.
        var firstPoll = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<IAsyncCursor<BsonDocument>, IAsyncCursor<BsonDocument>> building = Listing(Building());
        injector.ReplaceResult<IAsyncCursor<BsonDocument>>(List, 2, real =>
        {
            IAsyncCursor<BsonDocument> replaced = building(real);
            firstPoll.TrySetResult(true);
            return replaced;
        });
        var clock = new ObservedClock();
        MongoDBMemoryProvider provider = CreateProvider(injector.Collection, clock: clock);
        using var cancellation = new CancellationTokenSource();

        // The clock never advances, so only the caller's cancellation can end the wait.
        Task<string> poll = provider.EnsureVectorSearchIndexAsync(
            waitUntilReady: true,
            timeout: TimeSpan.FromMinutes(5),
            pollInterval: TimeSpan.FromSeconds(1),
            cancellationToken: cancellation.Token);
        await HangGuard.WaitAsync(firstPoll.Task, "the first poll");
        await WaitForPollDelayAsync(clock, TimeSpan.FromSeconds(1));
        cancellation.Cancel();

        Exception exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll);
        ExceptionChain.AssertNoTimeout(exception);
    }
}
