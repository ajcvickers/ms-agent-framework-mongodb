using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;
using static MongoDB.AgentFramework.Tests.RAG.RAGChunkDocuments;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Vector-mode search failures and read-only guarantees. Every call goes through a <see cref="FaultInjector"/> over the
/// real collection: it hangs or fails the <c>aggregate</c> call (a connection failure or a call that never returns can't
/// be made on demand) or just counts the calls a search makes.
/// </summary>
/// <remarks>
/// Differences from the hand-written double: its read-only guard threw for any call other than <c>AggregateAsync</c>; here
/// the injector's call list must contain nothing but <c>AggregateAsync</c> (writes and index management would show up by
/// name). The old cancellation test cancelled before the embedding call; here the real aggregate is in flight (held by
/// <c>Hang</c>) when the token is cancelled. A search against a missing index returns an empty list on a real server, with
/// no error.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag")]
public sealed class MongoDBRAGProviderSearchFaultTests : RAGRealServerTestBase
{
    private const string Aggregate = "AggregateAsync";
    private const string CreateIndex = "SearchIndexes.CreateOneAsync";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static MongoDBRAGProviderOptions Options(MongoDBSearchMode mode = MongoDBSearchMode.VectorAnn) =>
        new()
        {
            SearchMode = mode,
            MandatoryFilter = MongoDBRAGFilter.Equal("tenant_id", "tenant-a"),
        };

    [Fact(Timeout = 30_000)]
    public async Task RetrievalFailuresAreTranslatedToAnActionableException()
    {
        var failure = new MongoConnectionException(
            new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            "offline");
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(Aggregate, 1, failure);
        await using MongoDBRAGProvider provider = CreateProvider(Options(), collection: injector.Collection);

        MongoDBRetrievalException exception = await Assert.ThrowsAsync<MongoDBRetrievalException>(
            () => provider.SearchAsync("query"));

        Assert.Same(failure, exception.InnerException);
        Assert.Equal(1, injector.CallCount(Aggregate));
    }

    [Fact(Timeout = 30_000)]
    public async Task CancellationPropagatesRatherThanBeingTranslated()
    {
        var injector = FaultInjector.Over(Collection);
        injector.Hang(Aggregate, 1);
        // A timeout is configured on a clock that never moves, so only the caller's cancellation can end the search.
        var clock = new FakeTimeProvider();
        MongoDBRAGProviderOptions options = Options();
        options.RetrievalTimeout = TimeSpan.FromSeconds(30);
        await using MongoDBRAGProvider provider = CreateProvider(options, collection: injector.Collection, clock: clock);
        using var cancellation = new CancellationTokenSource();

        Task<IReadOnlyList<MongoDBRAGResult>> search = provider.SearchAsync("query", cancellation.Token);
        await injector.WaitUntilReachedAsync(Aggregate, 1, search);
        cancellation.Cancel();

        Exception exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);
        ExceptionChain.AssertNoTimeout(exception);
        Assert.Equal(1, injector.CallCount(Aggregate));
    }

    [Fact(Timeout = 30_000)]
    public async Task RetrievalTimeoutIsTranslatedToATimeoutException()
    {
        var injector = FaultInjector.Over(Collection);
        injector.Hang(Aggregate, 1);
        var clock = new ObservedClock();
        var timeout = TimeSpan.FromSeconds(30);
        MongoDBRAGProviderOptions options = Options();
        options.RetrievalTimeout = timeout;
        await using MongoDBRAGProvider provider = CreateProvider(options, collection: injector.Collection, clock: clock);

        Task<IReadOnlyList<MongoDBRAGResult>> search = provider.SearchAsync("query");
        // The clock moves only once the search sits in the held aggregate call, with its deadline timer registered.
        await injector.WaitUntilReachedAsync(Aggregate, 1, search);
        Assert.Equal(1, clock.CountTimersDue(timeout));
        clock.Advance(timeout);

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => search);
        Assert.Equal(1, injector.CallCount(Aggregate));
    }

    [Theory(Timeout = 60_000)]
    [InlineData(MongoDBSearchMode.VectorAnn)]
    [InlineData(MongoDBSearchMode.VectorEnn)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task SearchNeverIssuesAWriteOperation(MongoDBSearchMode mode)
    {
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: false);
        var injector = FaultInjector.Over(Collection);
        await using MongoDBRAGProvider provider = CreateProvider(Options(mode), collection: injector.Collection);

        await RAGSearchHelpers.SearchUntilCountAsync(provider, "blue widgets", 1, Deadline);

        // Allow-list: the collection calls a search makes are aggregates and nothing else (no insert, update, delete,
        // replace, bulk write or index call).
        Assert.NotEmpty(injector.Calls);
        Assert.All(injector.Calls, call => Assert.Equal(Aggregate, call));
        // Nothing was written: the one stored document is unchanged.
        Assert.Equal(1, await Collection.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        Assert.Equal(Chunk("chunk-1"), await Collection.Find(new BsonDocument("_id", "chunk-1")).SingleAsync());
    }

    [Theory(Timeout = 60_000)]
    [InlineData(MongoDBSearchMode.VectorAnn)]
    [InlineData(MongoDBSearchMode.VectorEnn)]
    [FreshDatabase("It creates a vector search index and lists the indexes before and after a search.")]
    public async Task SearchNeverCreatesAnIndex(MongoDBSearchMode mode)
    {
        // Retrieval is read-only with respect to index management: only the explicit MongoDBRAGIndexManager
        // provisioning methods create indexes.
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: false);
        List<BsonDocument> before = await RAGSearchHelpers.ListIndexesAsync(Collection);
        var injector = FaultInjector.Over(Collection);
        await using MongoDBRAGProvider provider = CreateProvider(Options(mode), collection: injector.Collection);

        await RAGSearchHelpers.SearchUntilCountAsync(provider, "blue widgets", 1, Deadline);

        Assert.Equal(0, injector.CallCount(CreateIndex));
        Assert.Equal(
            before.Select(index => index["name"].AsString),
            (await RAGSearchHelpers.ListIndexesAsync(Collection)).Select(index => index["name"].AsString));
    }

    [Theory(Timeout = 60_000)]
    [InlineData(MongoDBSearchMode.VectorAnn)]
    [InlineData(MongoDBSearchMode.VectorEnn)]
    [FreshDatabase("It asserts that a search of a collection with no vector search index creates none.")]
    public async Task SearchWithNoIndexReturnsAnEmptyListAndDoesNotCreateTheIndex(MongoDBSearchMode mode)
    {
        // Review Focus 1. A real server answers a search on a missing index with no documents and no error, and the
        // provider must not "helpfully" create the index. The collection holds a matching document, so the empty list
        // is the missing index's, not an empty collection's.
        await SeedAsync(Chunk("chunk-1"));
        var injector = FaultInjector.Over(Collection);
        await using MongoDBRAGProvider provider = CreateProvider(Options(mode), collection: injector.Collection);

        IReadOnlyList<MongoDBRAGResult> results = await provider.SearchAsync("blue widgets");

        Assert.Empty(results);
        Assert.Equal(1, injector.CallCount(Aggregate));
        Assert.Equal(0, injector.CallCount(CreateIndex));
        Assert.Empty(await RAGSearchHelpers.ListIndexesAsync(Collection));
    }
}
