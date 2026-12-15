using MongoDB.Bson;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
public sealed class FaultInjectorTests : IAsyncLifetime
{
    private RealDatabase _db = null!;

    public async ValueTask InitializeAsync() =>
        _db = await RealDatabase.ForSharedTestAsync(GetType(), "records");

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    public async Task ForwardsToTheRealCollection()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        var injector = FaultInjector.Over(real);

        await injector.Collection.InsertOneAsync(new BsonDocument("_id", 1));

        Assert.Equal(1, await real.CountDocumentsAsync(new BsonDocument()));
        Assert.Equal(["InsertOneAsync"], injector.Calls);
    }

    [Fact]
    public async Task FailBeforeThrowsAndTheServerNeverSeesTheCall()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        var boom = new MongoClientException("injected");
        var injector = FaultInjector.Over(real).FailBefore("InsertOneAsync", 1, boom);

        MongoClientException thrown = await Assert.ThrowsAsync<MongoClientException>(() =>
            injector.Collection.InsertOneAsync(new BsonDocument("_id", 1)));

        Assert.Same(boom, thrown);
        Assert.Equal(0, await real.CountDocumentsAsync(new BsonDocument()));
    }

    [Fact]
    public async Task FailAfterThrowsButTheServerCommittedTheWrite()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        var injector = FaultInjector.Over(real).FailAfter("InsertOneAsync", 1, new MongoClientException("lost reply"));

        await Assert.ThrowsAsync<MongoClientException>(() =>
            injector.Collection.InsertOneAsync(new BsonDocument("_id", 1)));

        Assert.Equal(1, await real.CountDocumentsAsync(new BsonDocument()));
    }

    [Fact]
    public async Task OnlyTheNthCallIsFailed()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        var injector = FaultInjector.Over(real).FailBefore("InsertOneAsync", 2, new MongoClientException("second"));

        await injector.Collection.InsertOneAsync(new BsonDocument("_id", 1));
        await Assert.ThrowsAsync<MongoClientException>(() =>
            injector.Collection.InsertOneAsync(new BsonDocument("_id", 2)));
        await injector.Collection.InsertOneAsync(new BsonDocument("_id", 3));

        Assert.Equal(2, await real.CountDocumentsAsync(new BsonDocument()));
        Assert.Equal(3, injector.CallCount("InsertOneAsync"));
    }

    [Fact]
    public async Task SessionAndNonSessionOverloadsShareOneCount()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        var injector = FaultInjector.Over(real).FailBefore("InsertOneAsync", 2, new MongoClientException("second"));
        using IClientSessionHandle session = await _db.Client.StartSessionAsync();

        await injector.Collection.InsertOneAsync(new BsonDocument("_id", 1));
        await Assert.ThrowsAsync<MongoClientException>(() =>
            injector.Collection.InsertOneAsync(session, new BsonDocument("_id", 2)));
        Assert.Equal(1, await real.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
    }

    [Fact]
    public async Task FailAfterInsideATransactionRollsTheWriteBack()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        var injector = FaultInjector.Over(real).FailAfter("InsertOneAsync", 1, new MongoClientException("lost reply"));
        using IClientSessionHandle session = await _db.Client.StartSessionAsync();

        await Assert.ThrowsAsync<MongoClientException>(() => session.WithTransactionAsync(
            async (txn, token) =>
            {
                await injector.Collection.InsertOneAsync(txn, new BsonDocument("_id", 1), cancellationToken: token);
                return 0;
            }));

        Assert.Equal(0, await real.CountDocumentsAsync(new BsonDocument()));
    }

    [Fact]
    public async Task HangCompletesOnlyWhenTheCallerCancels()
    {
        var injector = FaultInjector.Over(_db.Collection()).Hang("FindAsync", 1);
        using var cts = new CancellationTokenSource();

        Task<IAsyncCursor<BsonDocument>> call = injector.Collection.FindAsync(
            Builders<BsonDocument>.Filter.Empty, cancellationToken: cts.Token);

        Assert.False(call.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    [Fact]
    public async Task HangOnACallWithNoCancellableTokenFailsFastInsteadOfHangingForever()
    {
        var injector = FaultInjector.Over(_db.Collection()).Hang("FindAsync", 1);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            injector.Collection.FindAsync(Builders<BsonDocument>.Filter.Empty));

        Assert.Contains("FindAsync", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReachedCompletesWhenTheNthCallStarts()
    {
        var injector = FaultInjector.Over(_db.Collection()).Hang("FindAsync", 2);
        using var cts = new CancellationTokenSource();
        Task reached = injector.Reached("FindAsync", 2);

        await injector.Collection.FindAsync(Builders<BsonDocument>.Filter.Empty, cancellationToken: cts.Token);
        Assert.False(reached.IsCompleted);
        Task<IAsyncCursor<BsonDocument>> hung = injector.Collection.FindAsync(
            Builders<BsonDocument>.Filter.Empty, cancellationToken: cts.Token);

        await HangGuard.WaitAsync(reached, "call 2 to FindAsync");
        Assert.False(hung.IsCompleted);
        Assert.True(injector.Reached("FindAsync", 1).IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hung);
    }

    [Fact]
    public async Task WaitUntilReachedReturnsOnceTheOperationIsHeldAtTheNthCall()
    {
        var injector = FaultInjector.Over(_db.Collection()).Hang("FindAsync", 1);
        using var cts = new CancellationTokenSource();
        Task<IAsyncCursor<BsonDocument>> operation = injector.Collection.FindAsync(
            Builders<BsonDocument>.Filter.Empty, cancellationToken: cts.Token);

        await injector.WaitUntilReachedAsync("FindAsync", 1, operation);

        Assert.False(operation.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
    }

    [Fact]
    public async Task WaitUntilReachedFailsTheTestWhenTheOperationCompletesFirst()
    {
        var injector = FaultInjector.Over(_db.Collection());
        Task<IAsyncCursor<BsonDocument>> operation = injector.Collection.FindAsync(Builders<BsonDocument>.Filter.Empty);

        Xunit.Sdk.FailException failure = await Assert.ThrowsAsync<Xunit.Sdk.FailException>(() =>
            injector.WaitUntilReachedAsync("FindAsync", 2, operation));

        Assert.Contains("call 2 to FindAsync", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WaitUntilReachedRethrowsTheOperationsOwnFailureWhenItFailsFirst()
    {
        var boom = new MongoClientException("injected");
        var injector = FaultInjector.Over(_db.Collection()).FailBefore("FindAsync", 1, boom);
        Task<IAsyncCursor<BsonDocument>> operation = injector.Collection.FindAsync(Builders<BsonDocument>.Filter.Empty);

        MongoClientException thrown = await Assert.ThrowsAsync<MongoClientException>(() =>
            injector.WaitUntilReachedAsync("FindAsync", 2, operation));

        Assert.Same(boom, thrown);
    }

    [Fact]
    public void ASecondRuleForTheSameCallIsRejected()
    {
        var injector = FaultInjector.Over(_db.Collection()).FailBefore("InsertOneAsync", 1, new MongoClientException("first"));

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            injector.OnCall("InsertOneAsync", 1, () => Task.CompletedTask));

        Assert.Contains("Call 1 to InsertOneAsync", exception.Message, StringComparison.Ordinal);
        // Another call, or another method, still takes a rule.
        injector.Hang("InsertOneAsync", 2).Hang("FindAsync", 1);
    }

    [Fact]
    public async Task OnCallRunsTheHookBeforeForwarding()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        long seenByHook = -1;
        var injector = FaultInjector.Over(real).OnCall("InsertOneAsync", 1, async () =>
            seenByHook = await real.CountDocumentsAsync(new BsonDocument()));

        await injector.Collection.InsertOneAsync(new BsonDocument("_id", 1));

        Assert.Equal(0, seenByHook);
        Assert.Equal(1, await real.CountDocumentsAsync(new BsonDocument()));
    }

    [Fact]
    public async Task OnCallCompletedRunsAfterTheServerCommittedTheWrite()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        long seenByHook = -1;
        var injector = FaultInjector.Over(real).OnCallCompleted(
            "InsertOneAsync",
            1,
            async () => seenByHook = await real.CountDocumentsAsync(new BsonDocument()));

        await injector.Collection.InsertOneAsync(new BsonDocument("_id", 1));

        Assert.Equal(1, seenByHook);
    }

    [Fact]
    public async Task AnExceptionFromOnCallCompletedFailsTheCallButTheWriteStays()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        var boom = new InvalidOperationException("hook");
        var injector = FaultInjector.Over(real).OnCallCompleted("InsertOneAsync", 1, () => throw boom);

        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            injector.Collection.InsertOneAsync(new BsonDocument("_id", 1)));

        Assert.Same(boom, thrown);
        Assert.Equal(1, await real.CountDocumentsAsync(new BsonDocument()));
    }

    [Fact]
    public async Task OnCallCompletedOnACallWithAResultRunsAfterTheRealCallAndBeforeTheCallerGetsIt()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        await real.InsertOneAsync(new BsonDocument("_id", 1));
        bool hookRan = false;
        var injector = FaultInjector.Over(real).OnCallCompleted("CountDocumentsAsync", 1, async () =>
        {
            // Removing the document here can't change the count the caller sees: the real call already completed.
            await real.DeleteOneAsync(new BsonDocument("_id", 1));
            hookRan = true;
        });

        long count = await injector.Collection.CountDocumentsAsync(new BsonDocument());

        Assert.True(hookRan);
        Assert.Equal(1, count);
        Assert.Equal(0, await real.CountDocumentsAsync(new BsonDocument()));
    }

    [Fact]
    public async Task AnExceptionFromOnCallCompletedOnACallWithAResultPropagates()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        var boom = new InvalidOperationException("hook");
        var injector = FaultInjector.Over(real).OnCallCompleted("CountDocumentsAsync", 1, () => throw boom);

        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            injector.Collection.CountDocumentsAsync(new BsonDocument()));

        Assert.Same(boom, thrown);
    }

    [Fact]
    public async Task ReplaceResultReturnsTheSubstituteButTheServerDidTheWork()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        await real.InsertOneAsync(new BsonDocument("_id", 1));
        var injector = FaultInjector.Over(real)
            .ReplaceResult<DeleteResult>("DeleteOneAsync", 1, _ => DeleteResult.Unacknowledged.Instance);

        DeleteResult result = await injector.Collection.DeleteOneAsync(new BsonDocument("_id", 1));

        Assert.False(result.IsAcknowledged);
        Assert.Equal(0, await real.CountDocumentsAsync(new BsonDocument()));
    }

    [Fact]
    public async Task ReplaceResultWithAnObserverSeesTheCallArgumentsAndReplacesTheResult()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        await real.InsertOneAsync(new BsonDocument("_id", 1));
        using var cancellation = new CancellationTokenSource();
        CancellationToken? seen = null;
        var injector = FaultInjector.Over(real).ReplaceResult<DeleteResult>(
            "DeleteOneAsync",
            1,
            args =>
            {
                seen = args.OfType<CancellationToken>().LastOrDefault();
                return Task.CompletedTask;
            },
            _ => DeleteResult.Unacknowledged.Instance);

        DeleteResult result = await injector.Collection.DeleteOneAsync(new BsonDocument("_id", 1), cancellation.Token);

        Assert.Equal(cancellation.Token, seen);
        Assert.False(result.IsAcknowledged);
        Assert.Equal(1, injector.CallCount("DeleteOneAsync"));
    }

    [Fact]
    public async Task ReplaceResultOnACallWithoutAResultFailsTheTest()
    {
        var injector = FaultInjector.Over(_db.Collection())
            .ReplaceResult<DeleteResult>("InsertOneAsync", 1, result => result);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            injector.Collection.InsertOneAsync(new BsonDocument("_id", 1)));
    }

    [Fact]
    public async Task OnCallReceivesTheCallArguments()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        BsonDocument? seen = null;
        var injector = FaultInjector.Over(real).OnCall(
            "InsertOneAsync",
            1,
            args =>
            {
                seen = args.OfType<BsonDocument>().Single();
                return Task.CompletedTask;
            });

        await injector.Collection.InsertOneAsync(new BsonDocument("_id", 7));

        Assert.Equal(7, seen!["_id"].AsInt32);
    }

    [Fact]
    public async Task OnCallCompletedReceivesTheCallArguments()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        BsonDocument? seen = null;
        var injector = FaultInjector.Over(real).OnCallCompleted(
            "InsertOneAsync",
            1,
            args =>
            {
                seen = args.OfType<BsonDocument>().Single();
                return Task.CompletedTask;
            });

        await injector.Collection.InsertOneAsync(new BsonDocument("_id", 8));

        Assert.Equal(8, seen!["_id"].AsInt32);
    }

    [Fact]
    public void OnlyOneRuleCanTargetACall()
    {
        var injector = FaultInjector.Over(_db.Collection())
            .OnCallCompleted("InsertOneAsync", 1, () => Task.CompletedTask);

        Assert.Throws<InvalidOperationException>(() =>
            injector.OnCall("InsertOneAsync", 1, () => Task.CompletedTask));
    }

    [Fact]
    public async Task WithReadPreferenceKeepsTheRulesAndCounts()
    {
        var injector = FaultInjector.Over(_db.Collection()).FailBefore("FindAsync", 2, new MongoClientException("second"));

        await injector.Collection.FindAsync(Builders<BsonDocument>.Filter.Empty);
        IMongoCollection<BsonDocument> primary = injector.Collection.WithReadPreference(ReadPreference.Primary);

        await Assert.ThrowsAsync<MongoClientException>(() => primary.FindAsync(Builders<BsonDocument>.Filter.Empty));
    }

    [Fact]
    public async Task DatabaseAndClientPassThroughSoTransactionsWork()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        var injector = FaultInjector.Over(real);

        using IClientSessionHandle session = await injector.Collection.Database.Client.StartSessionAsync();
        await session.WithTransactionAsync(async (txn, token) =>
        {
            await injector.Collection.InsertOneAsync(txn, new BsonDocument("_id", 1), cancellationToken: token);
            return 0;
        });

        Assert.Equal(1, await real.CountDocumentsAsync(new BsonDocument()));
    }
}

[Trait("Category", "Integration")]
[Trait("Category", "integration-index-management")]
[FreshDatabase("Every test creates, updates or drops search indexes, which belong to a collection of the test's own.")]
public sealed class FaultInjectorSearchIndexTests : IAsyncLifetime
{
    private RealDatabase _db = null!;

    private IMongoCollection<BsonDocument> Collection => _db.Collection();

    public async ValueTask InitializeAsync() =>
        _db = await RealDatabase.ForTestAsync(GetType());

    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    private static CreateSearchIndexModel VectorModel(string name, int numDimensions = 3) =>
        new(name, SearchIndexType.VectorSearch, new BsonDocument
        {
            {
                "fields",
                new BsonArray
                {
                    new BsonDocument
                    {
                        { "type", "vector" }, { "path", "embedding" }, { "numDimensions", numDimensions }, { "similarity", "cosine" },
                    },
                }
            },
        });

    [Fact]
    public async Task SearchIndexCallsAreCountedAndForwarded()
    {
        FaultInjector injector = FaultInjector.Over(Collection);
        await injector.Collection.InsertOneAsync(new BsonDocument("_id", 1)); // the collection must exist
        await injector.Collection.SearchIndexes.CreateOneAsync(VectorModel("idx"));
        IReadOnlyList<BsonDocument> listed =
            await (await injector.Collection.SearchIndexes.ListAsync()).ToListAsync();

        Assert.Contains(listed, index => index["name"] == "idx");
        Assert.Equal(1, injector.CallCount("SearchIndexes.CreateOneAsync"));
        Assert.Equal(1, injector.CallCount("SearchIndexes.ListAsync"));
        Assert.Equal(0, injector.CallCount("InsertManyAsync"));
    }

    [Fact]
    public async Task FailBeforeOnASearchIndexCallNeverReachesTheServer()
    {
        FaultInjector injector = FaultInjector.Over(Collection)
            .FailBefore("SearchIndexes.CreateOneAsync", 1, new InvalidOperationException("boom"));
        await Collection.InsertOneAsync(new BsonDocument("_id", 1));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => injector.Collection.SearchIndexes.CreateOneAsync(VectorModel("idx")));

        Assert.Empty(await (await Collection.SearchIndexes.ListAsync()).ToListAsync());
    }

    [Fact]
    public async Task OnCallOnASearchIndexCallSeesTheArgumentsAndCanCreateARivalForReal()
    {
        await Collection.InsertOneAsync(new BsonDocument("_id", 1));
        CreateSearchIndexModel? seen = null;
        FaultInjector injector = FaultInjector.Over(Collection)
            .OnCall("SearchIndexes.CreateOneAsync", 1, async args =>
            {
                seen = args.OfType<CreateSearchIndexModel>().Single();
                await Collection.SearchIndexes.CreateOneAsync(VectorModel("idx"));
            });

        MongoCommandException exception = await Assert.ThrowsAsync<MongoCommandException>(
            () => injector.Collection.SearchIndexes.CreateOneAsync(VectorModel("idx", numDimensions: 4)));

        // The hook saw the model about to be forwarded, not the rival it created itself.
        Assert.Equal("idx", seen!.Name);
        Assert.Equal(4, seen.Definition["fields"][0]["numDimensions"].AsInt32);
        Assert.Equal(68, exception.Code); // the real server's IndexAlreadyExists
    }

    [Fact]
    public async Task MembersThatReturnNoTaskAreForwardedWithoutBeingRecorded()
    {
        await Collection.InsertOneAsync(new BsonDocument("_id", 1));
        await Collection.SearchIndexes.CreateOneAsync(VectorModel("idx"));
        // A rule on a synchronous member would never fire, because the injector only sees calls that return a Task.
        FaultInjector injector = FaultInjector.Over(Collection)
            .FailBefore("SearchIndexes.List", 1, new InvalidOperationException("must not run"));

        List<BsonDocument> listed = injector.Collection.SearchIndexes.List().ToList();

        Assert.Contains(listed, index => index["name"] == "idx");
        Assert.Equal(0, injector.CallCount("SearchIndexes.List"));
        Assert.Empty(injector.Calls);
    }

    [Fact]
    public async Task ReplaceResultFromCallSubstitutesEveryCallFromTheNthOn()
    {
        await Collection.InsertOneAsync(new BsonDocument("_id", 1));
        await Collection.SearchIndexes.CreateOneAsync(VectorModel("idx"));
        FaultInjector injector = FaultInjector.Over(Collection).ReplaceResultFromCall<IAsyncCursor<BsonDocument>>(
            "SearchIndexes.ListAsync",
            2,
            _ => new ListCursor<BsonDocument>([new BsonDocument("name", "fake")]));

        var first = await (await injector.Collection.SearchIndexes.ListAsync()).ToListAsync();
        var second = await (await injector.Collection.SearchIndexes.ListAsync()).ToListAsync();
        var third = await (await injector.Collection.SearchIndexes.ListAsync()).ToListAsync();

        Assert.Equal("idx", first.Single()["name"]);
        Assert.Equal("fake", second.Single()["name"]);
        Assert.Equal("fake", third.Single()["name"]);
    }

    [Fact]
    public async Task FailAfterOnASearchIndexCallLeavesTheIndexCreatedOnTheServer()
    {
        await Collection.InsertOneAsync(new BsonDocument("_id", 1));
        FaultInjector injector = FaultInjector.Over(Collection)
            .FailAfter("SearchIndexes.CreateOneAsync", 1, new InvalidOperationException("lost reply"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => injector.Collection.SearchIndexes.CreateOneAsync(VectorModel("idx")));

        // The server did create the index; only the caller never saw the reply.
        Assert.Equal(1, injector.CallCount("SearchIndexes.CreateOneAsync"));
        Assert.Contains(await (await Collection.SearchIndexes.ListAsync()).ToListAsync(), index => index["name"] == "idx");
    }

    [Fact]
    public async Task OnCallCompletedOnASearchIndexCallRunsAfterTheServerCreatedTheIndex()
    {
        await Collection.InsertOneAsync(new BsonDocument("_id", 1));
        bool? listedInsideHook = null;
        object?[]? seen = null;
        FaultInjector injector = FaultInjector.Over(Collection)
            .OnCallCompleted("SearchIndexes.CreateOneAsync", 1, async args =>
            {
                seen = args;
                listedInsideHook = (await (await Collection.SearchIndexes.ListAsync()).ToListAsync())
                    .Any(index => index["name"] == "idx");
            });

        string name = await injector.Collection.SearchIndexes.CreateOneAsync(VectorModel("idx"));

        Assert.Equal("idx", name);
        Assert.True(listedInsideHook);
        Assert.Contains(seen!, argument => argument is CreateSearchIndexModel { Name: "idx" });
    }

    [Fact]
    public async Task ReplaceResultOnASearchIndexCallSubstitutesOnlyTheExactCall()
    {
        await Collection.InsertOneAsync(new BsonDocument("_id", 1));
        await Collection.SearchIndexes.CreateOneAsync(VectorModel("idx"));
        FaultInjector injector = FaultInjector.Over(Collection).ReplaceResult<IAsyncCursor<BsonDocument>>(
            "SearchIndexes.ListAsync",
            2,
            _ => new ListCursor<BsonDocument>([new BsonDocument("name", "fake")]));

        var first = await (await injector.Collection.SearchIndexes.ListAsync()).ToListAsync();
        var second = await (await injector.Collection.SearchIndexes.ListAsync()).ToListAsync();
        var third = await (await injector.Collection.SearchIndexes.ListAsync()).ToListAsync();

        Assert.Equal("idx", first.Single()["name"]);
        Assert.Equal("fake", second.Single()["name"]);
        Assert.Equal("idx", third.Single()["name"]);
    }

    [Fact]
    public async Task ARewrappedCollectionSharesCountsAndRulesWithTheInjector()
    {
        await Collection.InsertOneAsync(new BsonDocument("_id", 1));
        await Collection.SearchIndexes.CreateOneAsync(VectorModel("idx"));
        FaultInjector injector = FaultInjector.Over(Collection)
            .FailBefore("SearchIndexes.ListAsync", 2, new InvalidOperationException("second listing"));
        IMongoCollection<BsonDocument> rewrapped = injector.Collection.WithReadPreference(ReadPreference.Primary);

        var first = await (await injector.Collection.SearchIndexes.ListAsync()).ToListAsync();
        // The second call goes through the rewrapped collection, and still counts as the injector's second call.
        await Assert.ThrowsAsync<InvalidOperationException>(() => rewrapped.SearchIndexes.ListAsync());

        Assert.Contains(first, index => index["name"] == "idx");
        Assert.Equal(2, injector.CallCount("SearchIndexes.ListAsync"));
    }

    [Fact]
    public async Task HangOnASearchIndexCallEndsWithTheCallersToken()
    {
        await Collection.InsertOneAsync(new BsonDocument("_id", 1));
        FaultInjector injector = FaultInjector.Over(Collection).Hang("SearchIndexes.ListAsync", 1);
        using var cts = new CancellationTokenSource();

        Task<IAsyncCursor<BsonDocument>> call = injector.Collection.SearchIndexes.ListAsync(cancellationToken: cts.Token);
        await HangGuard.WaitAsync(injector.Reached("SearchIndexes.ListAsync", 1), "the call to start");
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    [Fact]
    public async Task DatabaseCommandsAreCountedAndForwarded()
    {
        FaultInjector injector = FaultInjector.Over(Collection);

        BsonDocument info = await injector.Collection.Database
            .RunCommandAsync<BsonDocument>(new BsonDocument("buildInfo", 1));

        Assert.True(info.Contains("version"));
        Assert.Equal(1, injector.CallCount("Database.RunCommandAsync"));
        Assert.Equal(0, injector.CallCount("InsertManyAsync"));
    }

    [Fact]
    public async Task ReplaceResultOnADatabaseCommandSubstitutesTheVersionButTheServerStillRan()
    {
        FaultInjector injector = FaultInjector.Over(Collection)
            // Simulates a server too old for the Hybrid floor: Atlas Local cannot report an old version.
            .ReplaceResult<BsonDocument>("Database.RunCommandAsync", 1, _ => new BsonDocument("version", "7.0.0"));

        BsonDocument first = await injector.Collection.Database
            .RunCommandAsync<BsonDocument>(new BsonDocument("buildInfo", 1));
        BsonDocument second = await injector.Collection.Database
            .RunCommandAsync<BsonDocument>(new BsonDocument("buildInfo", 1));

        Assert.Equal("7.0.0", first["version"].AsString);
        Assert.NotEqual("7.0.0", second["version"].AsString);
        Assert.Equal(2, injector.CallCount("Database.RunCommandAsync"));
    }

    [Fact]
    public async Task FailBeforeOnADatabaseCommandThrowsTheInjectedException()
    {
        FaultInjector injector = FaultInjector.Over(Collection)
            .FailBefore("Database.RunCommandAsync", 1, new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => injector.Collection.Database
            .RunCommandAsync<BsonDocument>(new BsonDocument("buildInfo", 1)));
    }

    [Fact]
    public async Task HangOnADatabaseCommandEndsWithTheCallersToken()
    {
        FaultInjector injector = FaultInjector.Over(Collection).Hang("Database.RunCommandAsync", 1);
        using var cts = new CancellationTokenSource();

        Task<BsonDocument> call = injector.Collection.Database.RunCommandAsync<BsonDocument>(
            new BsonDocument("buildInfo", 1), cancellationToken: cts.Token);
        await HangGuard.WaitAsync(injector.Reached("Database.RunCommandAsync", 1), "the call to start");
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    [Fact]
    public async Task DatabaseRulesDoNotTouchCollectionOrSearchIndexCalls()
    {
        await Collection.InsertOneAsync(new BsonDocument("_id", 1));
        FaultInjector injector = FaultInjector.Over(Collection)
            .FailBefore("Database.RunCommandAsync", 1, new InvalidOperationException("boom"));

        Assert.Equal(1, await injector.Collection.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        Assert.Empty(await (await injector.Collection.SearchIndexes.ListAsync()).ToListAsync());
    }
}

/// <summary>
/// The injector's rule bookkeeping. Rules are registered, never run, so no server is involved.
/// </summary>
public sealed class FaultInjectorRuleTests
{
    private const string Method = "SearchIndexes.ListAsync";

    private static FaultInjector NewInjector() => FaultInjector.Over(LazyCollection.Create());

    private static Exception Failure => new InvalidOperationException("injected");

    [Fact]
    public void AFromCallRuleIsRejectedWhenAnExactRuleAlreadyCoversALaterCall()
    {
        FaultInjector injector = NewInjector().FailBefore(Method, 3, Failure);

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            injector.ReplaceResultFromCall<IAsyncCursor<BsonDocument>>(Method, 2, cursor => cursor));

        Assert.Contains("from call 2 onward", exception.Message, StringComparison.Ordinal);
        Assert.Contains(Method, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnExactRuleIsRejectedWhenAFromCallRuleAlreadyCoversThatCall()
    {
        FaultInjector injector = NewInjector()
            .ReplaceResultFromCall<IAsyncCursor<BsonDocument>>(Method, 2, cursor => cursor);

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            injector.FailBefore(Method, 5, Failure));

        Assert.Contains("Call 5 to " + Method, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TwoFromCallRulesAlwaysOverlap()
    {
        FaultInjector injector = NewInjector()
            .ReplaceResultFromCall<IAsyncCursor<BsonDocument>>(Method, 4, cursor => cursor);

        Assert.Throws<InvalidOperationException>(() =>
            injector.ReplaceResultFromCall<IAsyncCursor<BsonDocument>>(Method, 1, cursor => cursor));
    }

    [Fact]
    public void AnExactRuleBeforeAFromCallRuleIsAllowed()
    {
        FaultInjector injector = NewInjector()
            .ReplaceResultFromCall<IAsyncCursor<BsonDocument>>(Method, 3, cursor => cursor);

        // Calls 1 and 2 sit before the open-ended rule, so they do not overlap it; another method never does.
        injector.FailBefore(Method, 2, Failure).FailBefore(Method, 1, Failure).Hang("SearchIndexes.DropOneAsync", 5);
    }
}
