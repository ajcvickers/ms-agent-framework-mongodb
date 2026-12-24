using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// The operation deadline and the caller's token reach every server call of a load, save and clear, not only the
/// first. Each test holds one call with <see cref="FaultInjector.Hang"/>, which fails loudly when the call was made
/// without a cancellable token, then moves the provider's fake clock past the deadline or cancels the caller's token.
/// The calls before the held one run on the real server, and the clock only moves once the call is held. The call
/// numbers come from a no-rule run's <see cref="FaultInjector.Calls"/>.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryDeadlineReachTests : HistoryRealServerTestBase
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    [Fact(Timeout = 60_000)]
    public async Task TheRetrievalDeadlineElapsesOnTheProvidersClock()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection).Hang("FindAsync", 1);
        var clock = new FakeTimeProvider();
        await using MongoDBChatHistoryProvider provider = CreateProvider(
            injector.Collection,
            Options() with { RetrievalTimeout = Deadline });
        provider.TimeProvider = clock;
        DateTimeOffset start = clock.GetUtcNow();

        Task load = provider.GetMessagesAsync(new("session"));
        await injector.WaitUntilReachedAsync("FindAsync", 1, load);

        MongoDBTimeoutException exception =
            await Assert.ThrowsAsync<MongoDBTimeoutException>(() => clock.RunAsync(() => load));
        Assert.Contains("retrieval deadline exceeded", exception.Message, StringComparison.Ordinal);
        Assert.True(clock.GetUtcNow() - start >= Deadline);
        Assert.Equal(["FindAsync"], injector.Calls);
    }

    // The retrieval deadline is set but never elapses (its clock never moves): the caller's cancellation is reported as
    // a cancellation, not as a timeout or a retrieval failure.
    [Fact(Timeout = 60_000)]
    public async Task ACallerCancellationDuringTheRetrievalSurfacesAsACancellation()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection).Hang("FindAsync", 1);
        await using MongoDBChatHistoryProvider provider = CreateProvider(
            injector.Collection,
            Options() with { RetrievalTimeout = Deadline });
        provider.TimeProvider = new FakeTimeProvider();
        using var cancellation = new CancellationTokenSource();

        Task load = provider.GetMessagesAsync(new("session"), cancellation.Token);
        await injector.WaitUntilReachedAsync("FindAsync", 1, load);
        cancellation.Cancel();
        await HangGuard.WaitAsync(Task.WhenAny(load), "the load to end after its token was cancelled");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load);
        Assert.Equal(["FindAsync"], injector.Calls);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(HeldCall.SavePreCheck)]
    [InlineData(HeldCall.SaveDuplicateReRead)]
    [InlineData(HeldCall.SaveRepairRead)]
    [InlineData(HeldCall.SaveRepairUpsert)]
    [InlineData(HeldCall.ClearBatchRead)]
    [InlineData(HeldCall.ClearBatchDelete)]
    public async Task ThePersistenceDeadlineElapsingAtAServerCallIsATimeout(HeldCall call)
    {
        Held held = await ArrangeAsync(call);
        var clock = new FakeTimeProvider();
        await using MongoDBChatHistoryProvider provider = CreateProvider(
            held.Injector.Collection,
            Options() with { PersistenceTimeout = Deadline });
        provider.TimeProvider = clock;
        DateTimeOffset start = clock.GetUtcNow();

        Task operation = held.Run(provider, CancellationToken.None);
        await held.Injector.WaitUntilReachedAsync(held.Method, held.Nth, operation);

        MongoDBTimeoutException exception =
            await Assert.ThrowsAsync<MongoDBTimeoutException>(() => clock.RunAsync(() => operation));
        Assert.Contains("persistence deadline exceeded", exception.Message, StringComparison.Ordinal);
        Assert.True(clock.GetUtcNow() - start >= Deadline);
        Assert.Equal(held.Calls, held.Injector.Calls);
        Assert.Equal(held.StoredMessages, (await MessageDocumentsAsync()).Count);
    }

    // The persistence deadline is set but never elapses (its clock never moves): the caller's cancellation is reported
    // as a cancellation, not as a timeout or a persistence failure.
    [Theory(Timeout = 60_000)]
    [InlineData(HeldCall.SavePreCheck)]
    [InlineData(HeldCall.SaveDuplicateReRead)]
    [InlineData(HeldCall.SaveRepairRead)]
    [InlineData(HeldCall.SaveRepairUpsert)]
    [InlineData(HeldCall.ClearBatchRead)]
    [InlineData(HeldCall.ClearBatchDelete)]
    public async Task ACallerCancellationAtAServerCallSurfacesAsACancellation(HeldCall call)
    {
        Held held = await ArrangeAsync(call);
        await using MongoDBChatHistoryProvider provider = CreateProvider(
            held.Injector.Collection,
            Options() with { PersistenceTimeout = Deadline });
        provider.TimeProvider = new FakeTimeProvider();
        using var cancellation = new CancellationTokenSource();

        Task operation = held.Run(provider, cancellation.Token);
        await held.Injector.WaitUntilReachedAsync(held.Method, held.Nth, operation);
        cancellation.Cancel();
        await HangGuard.WaitAsync(Task.WhenAny(operation), "the operation to end after its token was cancelled");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(held.Calls, held.Injector.Calls);
        Assert.Equal(held.StoredMessages, (await MessageDocumentsAsync()).Count);
    }

    public enum HeldCall
    {
        SavePreCheck,
        SaveDuplicateReRead,
        SaveRepairRead,
        SaveRepairUpsert,
        ClearBatchRead,
        ClearBatchDelete,
    }

    private sealed record Held(
        FaultInjector Injector,
        string Method,
        int Nth,
        Func<MongoDBChatHistoryProvider, CancellationToken, Task> Run,
        string[] Calls,
        int StoredMessages);

    private async Task<Held> ArrangeAsync(HeldCall call)
    {
        await PrepareAsync();
        Func<MongoDBChatHistoryProvider, CancellationToken, Task> save =
            (provider, token) => provider.SaveMessagesAsync(new("session"), [Message("d")], token);
        Func<MongoDBChatHistoryProvider, CancellationToken, Task> clear =
            (provider, token) => provider.ClearMessagesAsync(new("session"), token);
        switch (call)
        {
            case HeldCall.SavePreCheck:
                // The save's first server call.
                return new Held(
                    FaultInjector.Over(Collection).Hang("FindAsync", 1),
                    "FindAsync",
                    1,
                    save,
                    ["FindAsync"],
                    StoredMessages: 0);

            case HeldCall.SaveDuplicateReRead:
                // Another writer stores, outside the transaction, exactly the documents the save is about to insert:
                // the server reports a write conflict, the driver runs the transaction again, its insert is the
                // duplicate key, and FindAsync call 2 is the read that decides whether the batch is already stored.
                return new Held(
                    FaultInjector.Over(Collection)
                        .OnCall("InsertManyAsync", 1, async args => await Collection.InsertManyAsync(Pending(args)))
                        .Hang("FindAsync", 2),
                    "FindAsync",
                    2,
                    save,
                    ["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync", "FindOneAndUpdateAsync", "InsertManyAsync", "FindAsync"],
                    StoredMessages: 1);

            case HeldCall.SaveRepairRead:
            case HeldCall.SaveRepairUpsert:
                // A deleted counter: the save's insert is a sequence-index duplicate, its re-read (FindAsync call 2)
                // finds none of the batch, and the repair reads the highest stored sequence (FindAsync call 3), then
                // upserts the counter outside a transaction (FindOneAndUpdateAsync call 2; call 1 is the save's own
                // counter, in the transaction that was aborted).
                await using (MongoDBChatHistoryProvider setup = CreateProvider())
                {
                    await setup.SaveMessagesAsync(new("session"), [Message("a"), Message("b"), Message("c")]);
                }

                await Collection.DeleteOneAsync(new BsonDocument("_kind", "sequence"));
                string[] beforeRepair = ["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync", "FindAsync", "FindAsync"];
                return call == HeldCall.SaveRepairRead
                    ? new Held(
                        FaultInjector.Over(Collection).Hang("FindAsync", 3),
                        "FindAsync",
                        3,
                        save,
                        beforeRepair,
                        StoredMessages: 3)
                    : new Held(
                        FaultInjector.Over(Collection).Hang("FindOneAndUpdateAsync", 2),
                        "FindOneAndUpdateAsync",
                        2,
                        save,
                        [.. beforeRepair, "FindOneAndUpdateAsync"],
                        StoredMessages: 3);

            case HeldCall.ClearBatchRead:
                // The batch read, the transaction-support check (FindAsync call 2), the first batch's delete, then the
                // second batch read (FindAsync call 3): the first batch is gone, the rest stays.
                await SeedAsync(TwoBatchesAndFive);
                return new Held(
                    FaultInjector.Over(Collection).Hang("FindAsync", 3),
                    "FindAsync",
                    3,
                    clear,
                    ["FindAsync", "FindAsync", "DeleteManyAsync", "FindAsync"],
                    StoredMessages: TwoBatchesAndFive - MongoDBChatHistoryProvider.ClearBatchSize);

            case HeldCall.ClearBatchDelete:
                // The first batch's delete is held before it is sent, so nothing is deleted.
                await SeedAsync(TwoBatchesAndFive);
                return new Held(
                    FaultInjector.Over(Collection).Hang("DeleteManyAsync", 1),
                    "DeleteManyAsync",
                    1,
                    clear,
                    ["FindAsync", "FindAsync", "DeleteManyAsync"],
                    StoredMessages: TwoBatchesAndFive);

            default:
                throw new ArgumentOutOfRangeException(nameof(call), call, null);
        }
    }

    private async Task SeedAsync(int total)
    {
        await using (MongoDBChatHistoryProvider setup = CreateProvider())
        {
            await setup.SaveMessagesAsync(new("session"), [Message("seed")]);
        }

        await LargeHistory.SeedAsync(Collection, total);
    }

    private static ChatMessage Message(string id) => new(ChatRole.User, id) { MessageId = id };

    // The documents an InsertManyAsync call is about to insert, copied.
    private static BsonDocument[] Pending(object?[] args) =>
        args.OfType<IEnumerable<BsonDocument>>().First().Select(d => d.DeepClone().AsBsonDocument).ToArray();
}
