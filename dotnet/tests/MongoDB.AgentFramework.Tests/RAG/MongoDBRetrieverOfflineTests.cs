using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Search failures that happen before the provider touches the collection: no server call is reached, so these run
/// over <see cref="LazyCollection"/> (a real collection with no server behind it) and need no Docker. A search that did
/// reach the server would fail after the server-selection timeout instead of with the expected exception.
/// </summary>
public sealed class MongoDBRetrieverOfflineTests
{
    private static MongoDBRetriever CreateProvider(RecordingEmbeddingGenerator? embeddings = null) =>
        new(
            LazyCollection.Create(),
            embeddings ?? new RecordingEmbeddingGenerator(),
            new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.VectorAnn });

    [Fact]
    public async Task RawEmbeddingGeneratorFailuresAreWrappedAsEmbeddingExceptions()
    {
        var embeddings = new RecordingEmbeddingGenerator
        {
            FailWith = new InvalidOperationException("embedding service unavailable"),
        };
        MongoDBRetriever provider = CreateProvider(embeddings);

        MongoDBEmbeddingException exception = await Assert.ThrowsAsync<MongoDBEmbeddingException>(
            () => provider.SearchAsync("query"));

        Assert.IsType<InvalidOperationException>(exception.InnerException);
    }

    [Fact]
    public async Task EmptyQueryIsRejected()
    {
        MongoDBRetriever provider = CreateProvider();

        await Assert.ThrowsAsync<ArgumentException>(() => provider.SearchAsync("   "));
    }

    [Fact]
    public async Task EmbeddingDimensionMismatchIsRejected()
    {
        MongoDBRetriever provider = CreateProvider(new RecordingEmbeddingGenerator { Dimensions = 2 });

        await Assert.ThrowsAsync<MongoDBEmbeddingException>(() => provider.SearchAsync("query"));
    }

    [Fact]
    public async Task NonFiniteEmbeddingValuesAreRejected()
    {
        var embeddings = new RecordingEmbeddingGenerator
        {
            EmbeddingFactory = _ => [float.NaN, 0.1f, 0.2f],
        };
        MongoDBRetriever provider = CreateProvider(embeddings);

        await Assert.ThrowsAsync<MongoDBEmbeddingException>(() => provider.SearchAsync("query"));
    }

    private const string Aggregate = "AggregateAsync";

    // The embedding phase runs before any collection call: a search that ends there must leave the injector untouched.
    private static (MongoDBRetriever Provider, FaultInjector Injector) CreateProviderOverInjector(
        RecordingEmbeddingGenerator embeddings,
        TimeSpan? retrievalTimeout = null,
        TimeProvider? clock = null)
    {
        var injector = FaultInjector.Over(LazyCollection.Create());
        var provider = new MongoDBRetriever(
            injector.Collection,
            embeddings,
            new MongoDBRetrieverOptions
            {
                SearchMode = MongoDBSearchMode.VectorAnn,
                RetrievalTimeout = retrievalTimeout,
            });
        if (clock is not null)
        {
            provider.TimeProvider = clock;
        }

        return (provider, injector);
    }

    [Fact(Timeout = 30_000)]
    public async Task APreCancelledTokenDuringEmbeddingThrowsOperationCanceledNotAnEmbeddingOrTimeoutException()
    {
        var embeddings = new RecordingEmbeddingGenerator { Delay = TimeSpan.FromSeconds(5) };
        (MongoDBRetriever provider, FaultInjector injector) = CreateProviderOverInjector(embeddings);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        OperationCanceledException exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.SearchAsync("query", cancellation.Token));

        for (Exception? inner = exception; inner is not null; inner = inner.InnerException)
        {
            Assert.IsNotType<MongoDBTimeoutException>(inner);
            Assert.IsNotType<MongoDBEmbeddingException>(inner);
        }

        Assert.Equal(0, injector.CallCount(Aggregate));
        Assert.Empty(injector.Calls);
        Assert.Empty(embeddings.Calls);
    }

    [Fact(Timeout = 30_000)]
    public async Task ACallerWhoCancelsDuringEmbeddingGetsOperationCanceledRatherThanAWrappedError()
    {
        using var cancel = new CancellationTokenSource();
        var embeddings = new RecordingEmbeddingGenerator { Cancel = cancel };
        (MongoDBRetriever provider, FaultInjector injector) = CreateProviderOverInjector(embeddings);

        Exception exception = await Assert.ThrowsAnyAsync<Exception>(() => provider.SearchAsync("query", cancel.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(exception);
        Assert.IsNotType<MongoDBEmbeddingException>(exception);
        Assert.Empty(injector.Calls);
    }

    // What HttpClient throws when its own timeout passes. As a cancellation it would end the agent's run: the framework
    // answers without passages after any other failure.
    [Fact]
    public async Task AnEmbeddingTimeoutIsAnEmbeddingError()
    {
        var embeddings = new RecordingEmbeddingGenerator { FailWith = new TaskCanceledException("timed out", new TimeoutException()) };
        (MongoDBRetriever provider, FaultInjector injector) = CreateProviderOverInjector(embeddings);

        MongoDBEmbeddingException exception =
            await Assert.ThrowsAsync<MongoDBEmbeddingException>(() => provider.SearchAsync("query"));

        Assert.IsType<TaskCanceledException>(exception.InnerException);
        Assert.Empty(injector.Calls);
    }

    [Fact(Timeout = 30_000)]
    public async Task TheRetrievalDeadlineElapsingDuringEmbeddingThrowsATimeoutException()
    {
        // The embedder's 5 minute delay and the 30 second retrieval deadline both run on one fake clock. No real server
        // call is in flight (the embedding phase precedes the collection), so advancing the clock is safe.
        var clock = new ObservedClock();
        var embeddings = new RecordingEmbeddingGenerator { Delay = TimeSpan.FromMinutes(5), Clock = clock };
        var timeout = TimeSpan.FromSeconds(30);
        (MongoDBRetriever provider, FaultInjector injector) =
            CreateProviderOverInjector(embeddings, timeout, clock);

        Task<IReadOnlyList<MongoDBSearchResult>> search = provider.SearchAsync("query");
        await WaitForTimerAsync(clock, TimeSpan.FromMinutes(5));
        Assert.Equal(1, clock.CountTimersDue(timeout));
        clock.Advance(timeout + TimeSpan.FromSeconds(1));

        MongoDBTimeoutException exception = await Assert.ThrowsAsync<MongoDBTimeoutException>(
            () => HangGuard.WaitAsync(search, "the search", TimeSpan.FromSeconds(10)));

        Assert.IsAssignableFrom<OperationCanceledException>(exception.InnerException);
        Assert.Empty(injector.Calls);
        Assert.Empty(embeddings.Calls);
    }

    [Fact(Timeout = 30_000)]
    public async Task TheCallersTokenReleasesAHungEmbedder()
    {
        // The embedder waits on the real clock for 5 minutes; only the caller's token reaching GenerateAsync can end it.
        var embeddings = new RecordingEmbeddingGenerator { Delay = TimeSpan.FromMinutes(5) };
        (MongoDBRetriever provider, FaultInjector injector) = CreateProviderOverInjector(embeddings);
        using var cancellation = new CancellationTokenSource();

        Task<IReadOnlyList<MongoDBSearchResult>> search = provider.SearchAsync("query", cancellation.Token);
        DateTime limit = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (embeddings.Started == 0)
        {
            Assert.True(DateTime.UtcNow < limit, "The embedder was not reached within 10 s.");
            await Task.Delay(TimeSpan.FromMilliseconds(5));
        }

        // The embedder is parked in its real-clock delay: nothing but the token can end the search.
        Assert.False(search.IsCompleted);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HangGuard.WaitAsync(search, "the search", TimeSpan.FromSeconds(10)));

        Assert.Empty(injector.Calls);
    }

    // The driver reports a failed server selection as a TimeoutException, which is no MongoException. Hybrid search meets
    // it in its capability check, before the search itself.
    [Theory]
    [InlineData(MongoDBSearchMode.VectorAnn)]
    [InlineData(MongoDBSearchMode.VectorEnn)]
    [InlineData(MongoDBSearchMode.FullText)]
    [InlineData(MongoDBSearchMode.HybridRrf)]
    public async Task AnUnreachableServerIsReportedAsUnavailableAndTheAgentRunGoesOnWithoutContext(MongoDBSearchMode mode)
    {
        MongoDBRetriever provider = CreateProvider(LazyCollection.Create(), mode);

        MongoDBUnavailableException failure = await Assert.ThrowsAsync<MongoDBUnavailableException>(() => provider.SearchAsync("query"));

        Assert.IsType<TimeoutException>(failure.InnerException);
        await AssertSuppliesNothingAsync(provider);
    }

    [Fact]
    public async Task AConnectionLostDuringTheVersionCheckOfAHybridSearchIsReportedAsUnavailableToo()
    {
        var offline = new MongoConnectionException(
            new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))), "offline");
        FaultInjector injector = FaultInjector.Over(LazyCollection.Create())
            .FailBefore("Database.RunCommandAsync", 1, offline)
            .FailBefore("Database.RunCommandAsync", 2, offline);
        MongoDBRetriever provider = CreateProvider(injector.Collection, MongoDBSearchMode.HybridRrf);

        MongoDBUnavailableException failure = await Assert.ThrowsAsync<MongoDBUnavailableException>(() => provider.SearchAsync("query"));

        Assert.Same(offline, failure.InnerException);
        await AssertSuppliesNothingAsync(provider);
    }

    private static MongoDBRetriever CreateProvider(IMongoCollection<BsonDocument> collection, MongoDBSearchMode mode) =>
        new(collection, new RecordingEmbeddingGenerator(), new MongoDBRetrieverOptions { SearchMode = mode });

    private static async Task AssertSuppliesNothingAsync(MongoDBRetriever provider)
    {
        var model = new RecordingChatClient("answer");
        var agent = new ChatClientAgent(
            model, new ChatClientAgentOptions { AIContextProviders = [provider.CreateTextSearchProvider()] });

        await agent.RunAsync("query");

        Assert.Equal("query", Assert.Single(Assert.Single(model.Requests)).Text);
    }

    private static async Task WaitForTimerAsync(ObservedClock clock, TimeSpan dueTime)
    {
        DateTime limit = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!clock.HasTimerDue(dueTime))
        {
            Assert.True(DateTime.UtcNow < limit, "The embedder did not start its delay within 10 s.");
            await Task.Delay(TimeSpan.FromMilliseconds(5));
        }
    }
}
