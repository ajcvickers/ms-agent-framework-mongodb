using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// Memory provider behavior that needs no server, so it runs in the Docker-free loop (the Windows <c>net472</c> job
/// runs only that loop). The collection is a real one with nothing behind it (<see cref="LazyCollection"/>) wrapped in
/// a <see cref="FaultInjector"/>: embedding and argument checks happen before any collection call, and every server
/// call a test reaches is failed, hung or captured by the injector before it leaves the process. What the server
/// stores and returns is tested in the real-server classes.
/// </summary>
public sealed class MongoDBMemoryProviderOfflineTests
{
    private const string Insert = "InsertManyAsync";
    private const string Aggregate = "AggregateAsync";
    private const string Find = "FindAsync";
    private const string DeleteMany = "DeleteManyAsync";
    private const string ListIndexes = "SearchIndexes.ListAsync";

    private static readonly MongoDBMemoryScope Scope = new(userId: "user");

    private static (MongoDBMemoryProvider Provider, FaultInjector Injector, RecordingEmbeddingGenerator Embeddings) Create(
        Action<FaultInjector>? rules = null,
        MongoDBMemoryProviderOptions? options = null,
        int dimensions = 3,
        TimeProvider? clock = null,
        RecordingEmbeddingGenerator? embeddings = null)
    {
        FaultInjector injector = FaultInjector.Over(LazyCollection.Create());
        rules?.Invoke(injector);
        embeddings ??= new RecordingEmbeddingGenerator();
        options ??= new MongoDBMemoryProviderOptions { NumCandidates = 10 };
        if (options.ApplicationId is null)
        {
            options.StateFactory ??= _ => new MongoDBMemoryProvider.State(Scope);
        }

        var provider = new MongoDBMemoryProvider(
            injector.Collection,
            embeddings,
            dimensions,
            options);
        if (clock is not null)
        {
            provider.TimeProvider = clock;
        }

        return (provider, injector, embeddings);
    }

    /// <summary>The framework merges the caller's own messages into the context; no recalled memory may be among them.</summary>
    private static void AssertNoMemories(AIContext context)
    {
        Assert.Null(context.Instructions);
        Assert.DoesNotContain(
            context.Messages ?? [],
            message => message.AdditionalProperties?.ContainsKey(MongoDBMemoryProvider.GeneratedTagKey) is true);
    }

    private static MongoConnectionException Offline() =>
        new(new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))), "offline");

    private static string[] IdsOf(object?[] args) =>
        args.OfType<IEnumerable<BsonDocument>>().First().Select(document => document["_id"].AsString).ToArray();

    private static GeneratedEmbeddings<Embedding<float>> Vectors(params float[][] vectors) =>
        new(vectors.Select(vector => new Embedding<float>(vector)));

    private static AIContextProvider.InvokedContext Invoked(AgentSession? session, string text = "remember this") =>
        new(new StubAgent(), session, [new ChatMessage(ChatRole.User, text)], []);

    private static AIContextProvider.InvokingContext Invoking(string text) =>
        new(new StubAgent(), null, new AIContext { Messages = [new ChatMessage(ChatRole.User, text)] });

    // ---- Which messages are stored ----

    [Fact]
    public async Task ARunWithoutAUserFailsBeforeAnyModelOrMongoDbCall()
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, RecordingEmbeddingGenerator embeddings) =
            Create(options: new MongoDBMemoryProviderOptions { ApplicationId = "app" });
        var noUser = new TestSession();
        noUser.SetMongoDBIdentity(new("session", tenantId: "tenant"));

        foreach ((AgentSession? session, string advice) in new (AgentSession?, string)[]
                 { (null, "SetMongoDBIdentity"), (new TestSession(), "SetMongoDBIdentity"), (noUser, "userId") })
        {
            MongoDBConfigurationException search = await Assert.ThrowsAsync<MongoDBConfigurationException>(async () =>
                await provider.InvokingAsync(
                    new AIContextProvider.InvokingContext(
                        new StubAgent(), session, new AIContext { Messages = [new ChatMessage(ChatRole.User, "hi")] }),
                    default));
            MongoDBConfigurationException store = await Assert.ThrowsAsync<MongoDBConfigurationException>(async () =>
                await provider.InvokedAsync(
                    new AIContextProvider.InvokedContext(
                        new StubAgent(), session, [new ChatMessage(ChatRole.User, "hi")], []),
                    default));

            Assert.Contains(advice, search.Message, StringComparison.Ordinal);
            Assert.Contains(advice, store.Message, StringComparison.Ordinal);
        }

        Assert.Empty(injector.Calls);
        Assert.Empty(embeddings.Calls);
    }

    [Theory]
    [InlineData("blank")]
    [InlineData("tool")]
    [InlineData("generated")]
    [InlineData("attributed")]
    public async Task StoreSkipsIneligibleMessagesWithoutEmbeddingOrWriting(string kind)
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, RecordingEmbeddingGenerator embeddings) = Create();
        ChatMessage message = kind switch
        {
            "blank" => new ChatMessage(ChatRole.User, "   "),
            "tool" => new ChatMessage(ChatRole.Tool, "a result"),
            "generated" => new ChatMessage(ChatRole.User, "recalled")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { [MongoDBMemoryProvider.GeneratedTagKey] = true },
            },
            _ => new ChatMessage(ChatRole.Assistant, "recalled")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { ["_memory_id"] = "m1" },
            },
        };

        int stored = await provider.StoreAsync([message], Scope);

        Assert.Equal(0, stored);
        Assert.Empty(embeddings.Calls);
        Assert.Empty(injector.Calls);
    }

    // ---- Embedding failures stop the operation before any server call ----

    [Fact]
    public async Task StoreRejectsAnEmbeddingBatchOfTheWrongLength()
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, RecordingEmbeddingGenerator embeddings) = Create();
        embeddings.Respond = _ => Vectors([1, 0, 0]);

        MongoDBEmbeddingException exception = await Assert.ThrowsAsync<MongoDBEmbeddingException>(
            () => provider.StoreAsync([new ChatMessage(ChatRole.User, "one"), new ChatMessage(ChatRole.User, "two")], Scope));

        Assert.Contains("does not match input count 2", exception.Message, StringComparison.Ordinal);
        Assert.Empty(injector.Calls);
    }

    [Fact]
    public async Task StoreRejectsAVectorOfTheWrongSize()
    {
        // The provider expects four dimensions; the generator answers with three.
        (MongoDBMemoryProvider provider, FaultInjector injector, _) = Create(dimensions: 4);

        MongoDBEmbeddingException exception = await Assert.ThrowsAsync<MongoDBEmbeddingException>(
            () => provider.StoreAsync([new ChatMessage(ChatRole.User, "one")], Scope));

        Assert.Contains("4 finite values", exception.Message, StringComparison.Ordinal);
        Assert.Empty(injector.Calls);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public async Task StoreRejectsAVectorWithANonFiniteValue(float bad)
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, RecordingEmbeddingGenerator embeddings) = Create();
        embeddings.Respond = _ => Vectors([1, bad, 0]);

        MongoDBEmbeddingException exception = await Assert.ThrowsAsync<MongoDBEmbeddingException>(
            () => provider.StoreAsync([new ChatMessage(ChatRole.User, "one")], Scope));

        Assert.Contains("3 finite values", exception.Message, StringComparison.Ordinal);
        Assert.Empty(injector.Calls);
    }

    [Fact]
    public async Task StoreWrapsAFailureOfTheEmbeddingGeneratorWithoutItsMessage()
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, RecordingEmbeddingGenerator embeddings) = Create();
        var failure = new InvalidOperationException("model key sk-secret rejected");
        embeddings.Respond = _ => throw failure;

        MongoDBEmbeddingException exception = await Assert.ThrowsAsync<MongoDBEmbeddingException>(
            () => provider.StoreAsync([new ChatMessage(ChatRole.User, "one")], Scope));

        Assert.Same(failure, exception.InnerException);
        Assert.DoesNotContain("sk-secret", exception.Message, StringComparison.Ordinal);
        Assert.Empty(injector.Calls);
    }

    [Fact]
    public async Task SearchWrapsAFailureOfTheEmbeddingGenerator()
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, RecordingEmbeddingGenerator embeddings) = Create();
        var failure = new InvalidOperationException("model down");
        embeddings.Respond = _ => throw failure;

        MongoDBEmbeddingException exception = await Assert.ThrowsAsync<MongoDBEmbeddingException>(
            () => provider.SearchAsync("blue", Scope));

        Assert.Same(failure, exception.InnerException);
        Assert.Empty(injector.Calls);
    }

    // ---- Bounds and arguments ----

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(101)]
    public async Task SearchRejectsAResultLimitOutsideOneToOneHundred(int maxResults)
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, RecordingEmbeddingGenerator embeddings) = Create();

        await Assert.ThrowsAsync<MongoDBConfigurationException>(
            () => provider.SearchAsync("blue", Scope, maxResults));

        Assert.Empty(embeddings.Calls);
        Assert.Empty(injector.Calls);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    public async Task SearchAcceptsTheLowestAndHighestResultLimit(int maxResults)
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, _) =
            Create(rules: rules => rules.FailBefore(Aggregate, 1, Offline()));

        // The limit passes the check, so the search reaches the (failed) server call and is mapped.
        await Assert.ThrowsAsync<MongoDBRetrievalException>(() => provider.SearchAsync("blue", Scope, maxResults));

        Assert.Equal(1, injector.CallCount(Aggregate));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(101)]
    public async Task ListRejectsAPageSizeOutsideOneToOneHundred(int pageSize)
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, _) = Create();

        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => provider.ListAsync(Scope, pageSize));

        Assert.Empty(injector.Calls);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    public async Task ListAcceptsTheLowestAndHighestPageSize(int pageSize)
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, _) =
            Create(rules: rules => rules.FailBefore(Find, 1, Offline()));

        await Assert.ThrowsAsync<MongoDBRetrievalException>(() => provider.ListAsync(Scope, pageSize));

        Assert.Equal(1, injector.CallCount(Find));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ListRejectsABlankCursorBeforeTheServerIsCalled(string cursor)
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, _) = Create();

        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => provider.ListAsync(Scope, cursor: cursor));

        Assert.Empty(injector.Calls);
    }

    [Fact]
    public async Task ListMapsAServerFailureToARetrievalErrorWithTheCause()
    {
        MongoConnectionException failure = Offline();
        (MongoDBMemoryProvider provider, _, _) = Create(rules: rules => rules.FailBefore(Find, 1, failure));

        MongoDBRetrievalException exception =
            await Assert.ThrowsAsync<MongoDBRetrievalException>(() => provider.ListAsync(Scope));

        Assert.Same(failure, exception.InnerException);
    }

    [Fact]
    public async Task ListLetsCancellationThroughUnmapped()
    {
        (MongoDBMemoryProvider provider, _, _) =
            Create(rules: rules => rules.FailBefore(Find, 1, new OperationCanceledException()));

        await Assert.ThrowsAsync<OperationCanceledException>(() => provider.ListAsync(Scope));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task DeleteByIdAndClearSessionRejectABlankIdBeforeTheServerIsCalled(string id)
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, _) = Create();

        await Assert.ThrowsAsync<MongoDBConfigurationException>(async () => await provider.DeleteByIdAsync(id, Scope));
        await Assert.ThrowsAsync<MongoDBConfigurationException>(async () => await provider.ClearSessionAsync(id, Scope));

        Assert.Empty(injector.Calls);
    }

    [Theory]
    [InlineData(null, null, "user")]
    [InlineData("app", null, null)]
    [InlineData(null, "agent", null)]
    public async Task ClearUserNeedsAUserAndAnApplicationOrAnAgent(string? application, string? agent, string? user)
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, _) = Create();
        var scope = new MongoDBMemoryScope(application, agent, user);

        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => provider.ClearUserAsync(scope));

        Assert.Empty(injector.Calls);
    }

    [Theory]
    [InlineData("app", null)]
    [InlineData(null, "agent")]
    public async Task ClearUserAcceptsAUserWithEitherAnApplicationOrAnAgent(string? application, string? agent)
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, _) =
            Create(rules: rules => rules.FailBefore(DeleteMany, 1, Offline()));

        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.ClearUserAsync(new MongoDBMemoryScope(application, agent, "user")));

        Assert.Equal(1, injector.CallCount(DeleteMany));
    }

    [Fact]
    public async Task DeleteMapsAServerFailureToAPersistenceErrorWithTheCause()
    {
        MongoConnectionException failure = Offline();
        (MongoDBMemoryProvider provider, _, _) = Create(rules: rules => rules.FailBefore(DeleteMany, 1, failure));

        MongoDBPersistenceException exception =
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.ClearSessionAsync("s1", Scope));

        Assert.Same(failure, exception.InnerException);
    }

    [Fact]
    public async Task DeleteLetsCancellationThroughUnmapped()
    {
        (MongoDBMemoryProvider provider, _, _) =
            Create(rules: rules => rules.FailBefore(DeleteMany, 1, new OperationCanceledException()));

        await Assert.ThrowsAsync<OperationCanceledException>(() => provider.ClearSessionAsync("s1", Scope));
    }

    // ---- Failed writes keep their ids for the next attempt ----

    [Fact]
    public async Task AFailedStoreKeepsItsIdsForTheNextAttemptOfTheSameBatch()
    {
        var attempts = new List<string[]>();
        (MongoDBMemoryProvider provider, _, _) = Create(rules: rules =>
        {
            rules.OnCall(Insert, 1, args => { attempts.Add(IdsOf(args)); throw Offline(); });
            rules.OnCall(Insert, 2, args => { attempts.Add(IdsOf(args)); throw Offline(); });
        });
        ChatMessage[] messages = [new(ChatRole.User, "same"), new(ChatRole.Assistant, "again")];

        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.StoreAsync(messages, Scope));
        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.StoreAsync(messages, Scope));

        Assert.Equal(attempts[0], attempts[1]);
        Assert.Equal(2, attempts[0].Distinct().Count());
    }

    [Fact]
    public async Task AStoreThatFailsInAnyOtherWayKeepsItsIdsToo()
    {
        var attempts = new List<string[]>();
        (MongoDBMemoryProvider provider, _, _) = Create(rules: rules =>
        {
            rules.OnCall(Insert, 1, args => { attempts.Add(IdsOf(args)); throw new TimeoutException(); });
            rules.OnCall(Insert, 2, args => { attempts.Add(IdsOf(args)); throw new InvalidOperationException("unexpected"); });
            rules.OnCall(Insert, 3, args => { attempts.Add(IdsOf(args)); throw Offline(); });
        });
        ChatMessage[] messages = [new(ChatRole.User, "same")];

        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.StoreAsync(messages, Scope));
        // Not a failure of the write as such, so it keeps its own type; the attempt has still ended.
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.StoreAsync(messages, Scope));
        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.StoreAsync(messages, Scope));

        Assert.Equal(attempts[0], attempts[1]);
        Assert.Equal(attempts[0], attempts[2]);
    }

    [Fact]
    public async Task TheSearchFilterChoosesTheTextToSearchFor()
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, RecordingEmbeddingGenerator embeddings) = Create(
            rules => rules.FailBefore(Aggregate, 1, Offline()),
            new MongoDBMemoryProviderOptions { SearchInputMessageFilter = static messages => messages.TakeLast(1) });

        await provider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext { Messages = [new ChatMessage(ChatRole.User, "first"), new ChatMessage(ChatRole.User, "last")] }),
            default);

        Assert.Equal(["last"], Assert.Single(embeddings.Calls));
        Assert.Equal(1, injector.CallCount(Aggregate));
    }

    [Fact]
    public async Task FiltersThatReturnNothingNeitherSearchNorStore()
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, RecordingEmbeddingGenerator embeddings) = Create(
            options: new MongoDBMemoryProviderOptions
            {
                SearchInputMessageFilter = static _ => [],
                StorageInputRequestMessageFilter = static _ => [],
                StorageInputResponseMessageFilter = static _ => [],
            });

        AssertNoMemories(await provider.InvokingAsync(Invoking("query"), default));
        await provider.InvokedAsync(
            new AIContextProvider.InvokedContext(
                new StubAgent(), null, [new ChatMessage(ChatRole.User, "said")], [new ChatMessage(ChatRole.Assistant, "answered")]),
            default);

        Assert.Empty(embeddings.Calls);
        Assert.Empty(injector.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMessageOverTheDocumentSizeLimitIsAPersistenceFailureBeforeAnyWrite(bool throughTheFramework)
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, _) = Create();
        string text = new('a', 16 * 1024 * 1024);

        if (throughTheFramework)
        {
            await provider.InvokedAsync(Invoked(null, text), default);
        }
        else
        {
            MongoDBPersistenceException failure = await Assert.ThrowsAsync<MongoDBPersistenceException>(
                () => provider.StoreAsync([new ChatMessage(ChatRole.User, "short"), new ChatMessage(ChatRole.User, text)], Scope));
            Assert.Contains("16,777,216 bytes", failure.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("aaaa", failure.Message, StringComparison.Ordinal);
        }

        Assert.Empty(injector.Calls);
    }

    // One provider serves everyone, so an outage must not leave every failed save in it for good (R-088).
    [Fact]
    public async Task OnlyTheMostRecentFailedStoresKeepTheirIds()
    {
        const int kept = AbandonedSaves.Max;
        string[] ids = [];
        (MongoDBMemoryProvider provider, _, _) = Create(rules: rules =>
        {
            for (int call = 1; call <= kept + 4; call++)
            {
                rules.OnCall(Insert, call, args => { ids = IdsOf(args); throw Offline(); });
            }
        });
        string oldest = await FailAsync("oldest");
        string second = await FailAsync("second");
        for (int i = 2; i <= kept; i++)
        {
            await FailAsync($"message {i}");
        }

        // One more than is kept. The second is now the oldest one kept: this attempt reuses its id and makes it the newest.
        Assert.Equal(second, await FailAsync("second"));
        Assert.NotEqual(oldest, await FailAsync("oldest"));
        Assert.Equal(second, await FailAsync("second"));

        async Task<string> FailAsync(string text)
        {
            await Assert.ThrowsAsync<MongoDBPersistenceException>(
                () => provider.StoreAsync([new ChatMessage(ChatRole.User, text)], Scope));
            return Assert.Single(ids);
        }
    }

    [Fact]
    public async Task ACancelledStoreKeepsItsIdsForTheNextAttemptToo()
    {
        var attempts = new List<string[]>();
        (MongoDBMemoryProvider provider, _, _) = Create(rules: rules =>
        {
            rules.OnCall(Insert, 1, args => { attempts.Add(IdsOf(args)); throw new OperationCanceledException(); });
            rules.OnCall(Insert, 2, args => { attempts.Add(IdsOf(args)); throw Offline(); });
        });
        ChatMessage[] messages = [new(ChatRole.User, "same")];

        await Assert.ThrowsAsync<OperationCanceledException>(() => provider.StoreAsync(messages, Scope));
        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.StoreAsync(messages, Scope));

        Assert.Equal(attempts[0], attempts[1]);
    }

    [Fact]
    public async Task AMessageWithAnIdGetsTheSameDocumentIdOnEveryAttemptAndAcrossProviders()
    {
        var attempts = new List<string[]>();
        void Rules(FaultInjector rules) => rules.OnCall(Insert, 1, args => { attempts.Add(IdsOf(args)); throw Offline(); });
        (MongoDBMemoryProvider first, _, _) = Create(Rules);
        (MongoDBMemoryProvider second, _, _) = Create(Rules);
        ChatMessage[] messages = [new(ChatRole.User, "same") { MessageId = "msg-1" }];

        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => first.StoreAsync(messages, Scope));
        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => second.StoreAsync(messages, Scope));

        Assert.Equal(attempts[0], attempts[1]);
        // A different scope is a different memory, so it must not collide.
        var third = Create(Rules);
        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => third.Provider.StoreAsync(messages, new MongoDBMemoryScope(userId: "someone-else")));
        Assert.NotEqual(attempts[0], attempts[2]);
    }

    [Fact]
    public async Task AnAttemptAnotherProviderLeftInFlightIsTakenOverByTheNextAttempt()
    {
        // Provider A starts storing and is then stuck (its process, in real life, died). Its attempt stays recorded in
        // the shared session state as in flight. Provider B does not know that attempt, so it treats it as abandoned
        // and reuses its ids, which is what makes a lost write safe to retry.
        var session = new TestSession();
        string[]? stuckIds = null;
        string[]? takenOverIds = null;
        (MongoDBMemoryProvider stuck, FaultInjector stuckInjector, _) = Create(rules: rules =>
            rules.OnCall(Insert, 1, async args =>
            {
                stuckIds = IdsOf(args);
                await Task.Delay(Timeout.Infinite, args.OfType<CancellationToken>().Last());
            }));
        (MongoDBMemoryProvider taker, _, _) = Create(rules: rules =>
            rules.OnCall(Insert, 1, args => { takenOverIds = IdsOf(args); throw Offline(); }));
        using var cancel = new CancellationTokenSource();

        try
        {
            Task stuckStore = stuck.InvokedAsync(Invoked(session), cancel.Token).AsTask();
            await stuckInjector.WaitUntilReachedAsync(Insert, 1, stuckStore);
            await taker.InvokedAsync(Invoked(session), default); // the failure is swallowed (fail-open)

            Assert.NotNull(stuckIds);
            Assert.Equal(stuckIds, takenOverIds);

            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stuckStore);
        }
        finally
        {
            // Release the hook that waits on the token for ever, even when an assertion above failed.
            cancel.Cancel();
        }
    }

    [Fact]
    public async Task AnAttemptStillInFlightInTheSameProviderIsNotTakenOver()
    {
        var session = new TestSession();
        string[]? first = null;
        string[]? second = null;
        (MongoDBMemoryProvider provider, FaultInjector injector, _) = Create(rules =>
        {
            rules.OnCall(Insert, 1, async args =>
            {
                first = IdsOf(args);
                await HangGuard.WaitAsync(rules.Reached(Insert, 2), "the second attempt to reach its insert");
                throw Offline();
            });
            rules.OnCall(Insert, 2, args => { second = IdsOf(args); throw Offline(); });
        });

        await Task.WhenAll(
            provider.InvokedAsync(Invoked(session), default).AsTask(),
            provider.InvokedAsync(Invoked(session), default).AsTask());

        Assert.Equal(2, injector.CallCount(Insert));
        Assert.NotEqual(first!, second!);
    }

    // ---- Stored retry state that is not valid is refused, never repaired ----

    [Theory]
    [InlineData("""{"version":1,"batches":{" ":{"failed":[],"inFlight":{}}}}""")]
    [InlineData("""{"version":1,"batches":{"fp":{"failed":null,"inFlight":{}}}}""")]
    [InlineData("""{"version":1,"batches":{"fp":{"failed":[],"inFlight":null}}}""")]
    [InlineData("""{"version":1,"batches":{"fp":null}}""")]
    [InlineData("""{"version":1,"batches":{"fp":{"failed":[],"inFlight":{" ":{"a":"b"}}}}}""")]
    [InlineData("""{"version":1,"batches":{"fp":{"failed":[{}],"inFlight":{}}}}""")]
    [InlineData("""{"version":1,"batches":{"fp":{"failed":[{"a":" "}],"inFlight":{}}}}""")]
    [InlineData("""{"version":1,"batches":{"fp":{"failed":[],"inFlight":{"attempt":null}}}}""")]
    public async Task RetryStateWithAnInvalidShapeIsRejectedBeforeTheServerIsCalled(string stateJson)
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, _) = Create();
        var session = new TestSession(AgentSessionStateBag.Deserialize(
            System.Text.Json.JsonDocument.Parse($$"""{"mongodb_memory_pending_batches":{{stateJson}}}""").RootElement));

        MongoDBConfigurationException exception = await Assert.ThrowsAsync<MongoDBConfigurationException>(
            async () => await provider.InvokedAsync(Invoked(session), default));

        Assert.Contains("mongodb_memory_pending_batches", exception.Message, StringComparison.Ordinal);
        Assert.Empty(injector.Calls);
        Assert.Equal(1, session.StateBag.Count);
    }

    // ---- The framework lifecycle ----

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task InvokingWithNoTextReturnsAnEmptyContextWithoutEmbeddingOrSearching(string text)
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, RecordingEmbeddingGenerator embeddings) = Create();

        AIContext context = await provider.InvokingAsync(Invoking(text), default);

        AssertNoMemories(context);
        Assert.Empty(embeddings.Calls);
        Assert.Empty(injector.Calls);
    }

    [Fact]
    public async Task InvokingFailsOpenWhenTheEmbeddingGeneratorFails()
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, RecordingEmbeddingGenerator embeddings) = Create();
        embeddings.Respond = _ => throw new InvalidOperationException("model down");

        AIContext context = await provider.InvokingAsync(Invoking("blue"), default);

        AssertNoMemories(context);
        Assert.Empty(injector.Calls);
    }

    [Fact]
    public async Task InvokingFailsOpenWhenTheRetrievalDeadlinePasses()
    {
        var clock = new FakeTimeProvider();
        (MongoDBMemoryProvider provider, FaultInjector injector, _) = Create(
            rules: rules => rules.Hang(Aggregate, 1),
            options: new MongoDBMemoryProviderOptions { RetrievalTimeout = TimeSpan.FromSeconds(30) },
            clock: clock);

        Task<AIContext> invoking = provider.InvokingAsync(Invoking("blue"), default).AsTask();
        await injector.WaitUntilReachedAsync(Aggregate, 1, invoking);
        clock.Advance(TimeSpan.FromSeconds(31));
        AIContext context = await invoking;

        AssertNoMemories(context);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokedTreatsAnEmbeddingFailureAccordingToThePersistencePolicy(bool failFast)
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, RecordingEmbeddingGenerator embeddings) =
            Create(options: new MongoDBMemoryProviderOptions { PersistenceFailFast = failFast });
        embeddings.Respond = _ => throw new InvalidOperationException("model down");

        if (failFast)
        {
            await Assert.ThrowsAsync<MongoDBEmbeddingException>(
                async () => await provider.InvokedAsync(Invoked(null), default));
        }
        else
        {
            await provider.InvokedAsync(Invoked(null), default);
        }

        Assert.Empty(injector.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokedTreatsAPassedPersistenceDeadlineAccordingToThePersistencePolicy(bool failFast)
    {
        var clock = new FakeTimeProvider();
        (MongoDBMemoryProvider provider, FaultInjector injector, _) = Create(
            rules: rules => rules.Hang(Insert, 1),
            options: new MongoDBMemoryProviderOptions
            {
                PersistenceFailFast = failFast,
                PersistenceTimeout = TimeSpan.FromSeconds(30),
            },
            clock: clock);

        Task invoked = provider.InvokedAsync(Invoked(null), default).AsTask();
        await injector.WaitUntilReachedAsync(Insert, 1, invoked);
        clock.Advance(TimeSpan.FromSeconds(31));

        if (failFast)
        {
            await Assert.ThrowsAsync<MongoDBTimeoutException>(() => invoked);
        }
        else
        {
            await invoked;
        }
    }

    [Fact]
    public async Task InvokedLetsCancellationThroughEvenWhenPersistenceFailuresAreSwallowed()
    {
        (MongoDBMemoryProvider provider, _, _) =
            Create(rules: rules => rules.FailBefore(Insert, 1, new OperationCanceledException()));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await provider.InvokedAsync(Invoked(null), default));
    }

    // ---- No server: the driver reports a failed server selection as a TimeoutException, which is no MongoException ----

    [Fact]
    public async Task InvokingWithAnUnreachableServerRecallsNothing()
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, _) = Create();

        AIContext context = await provider.InvokingAsync(Invoking("blue"), default);

        AssertNoMemories(context);
        Assert.Equal(1, injector.CallCount(Aggregate));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokedTreatsAnUnreachableServerAccordingToThePersistencePolicy(bool failFast)
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, _) =
            Create(options: new MongoDBMemoryProviderOptions { PersistenceFailFast = failFast });

        if (failFast)
        {
            MongoDBPersistenceException failure = await Assert.ThrowsAsync<MongoDBPersistenceException>(
                async () => await provider.InvokedAsync(Invoked(null), default));
            Assert.IsType<TimeoutException>(failure.InnerException);
        }
        else
        {
            await provider.InvokedAsync(Invoked(null), default);
        }

        Assert.Equal(1, injector.CallCount(Insert));
    }

    [Fact]
    public async Task TheDirectApiReportsAnUnreachableServerAsItsOwnFailure()
    {
        (MongoDBMemoryProvider provider, _, _) = Create();

        Exception[] failures =
        [
            await Assert.ThrowsAsync<MongoDBRetrievalException>(() => provider.SearchAsync("blue", Scope)),
            await Assert.ThrowsAsync<MongoDBRetrievalException>(() => provider.ListAsync(Scope)),
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.DeleteByIdAsync("m1", Scope)),
        ];

        Assert.All(failures, static failure => Assert.IsType<TimeoutException>(failure.InnerException));
    }

    // ---- Index inspection errors ----

    [Fact]
    public async Task ValidateMapsAnAuthorizationFailureToAPrivilegeError()
    {
        MongoCommandException failure = ServerErrors.CommandFailed(13, "Unauthorized", "not authorized");
        (MongoDBMemoryProvider provider, _, _) = Create(rules: rules => rules.FailBefore(ListIndexes, 1, failure));

        MongoDBIndexPrivilegeException exception =
            await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => provider.ValidateVectorSearchIndexAsync());

        Assert.Same(failure, exception.InnerException);
    }

    [Fact]
    public async Task ValidateMapsAnyOtherServerFailureToARetrievalError()
    {
        MongoCommandException failure = ServerErrors.CommandFailed(999, "InternalError", "boom");
        (MongoDBMemoryProvider provider, _, _) = Create(rules: rules => rules.FailBefore(ListIndexes, 1, failure));

        MongoDBRetrievalException exception =
            await Assert.ThrowsAsync<MongoDBRetrievalException>(() => provider.ValidateVectorSearchIndexAsync());

        Assert.Same(failure, exception.InnerException);
    }

    [Fact]
    public async Task EnsureMapsAnAuthorizationFailureWhileLookingForTheIndexToAPrivilegeError()
    {
        (MongoDBMemoryProvider provider, FaultInjector injector, _) = Create(rules: rules =>
            rules.FailBefore(ListIndexes, 1, ServerErrors.CommandFailed(13, "Unauthorized", "not authorized")));

        await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => provider.EnsureVectorSearchIndexAsync());

        Assert.Equal(1, injector.CallCount(ListIndexes));
    }
}
