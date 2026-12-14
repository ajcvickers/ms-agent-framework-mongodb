using MongoDB.Bson;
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
