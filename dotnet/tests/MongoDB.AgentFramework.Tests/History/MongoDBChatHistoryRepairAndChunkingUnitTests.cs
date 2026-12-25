using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>The chunked pre-check, message identity and deadline paths of the save transaction, on a real server.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryRepairAndChunkingUnitTests : HistoryRealServerTestBase
{
    // The chunk boundaries: one read per started 5,000 ids, no empty trailing read.
    [Theory(Timeout = 60_000)]
    [InlineData(1, 1)]
    [InlineData(5_000, 1)]
    [InlineData(5_001, 2)]
    [InlineData(10_000, 2)]
    public async Task ThePreCheckReadsOnceForEachStartedChunkOfFiveThousandIds(int count, int reads)
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection, HistoryOptions());

        await provider.SaveMessagesAsync(
            new("session"),
            Enumerable.Range(0, count).Select(i => new ChatMessage(ChatRole.User, "m") { MessageId = "id-" + i }));

        Assert.Equal(reads, injector.CallCount("FindAsync"));
        // The pre-check reads, then the transaction's counter and one insert of the whole batch.
        Assert.Equal(
            [.. Enumerable.Repeat("FindAsync", reads), "FindOneAndUpdateAsync", "InsertManyAsync"],
            injector.Calls);
        Assert.Equal(count, (await MessageDocumentsAsync()).Count);
    }

    // Message ids are case-sensitive identities (the stored _id hashes them ordinally), so ids that differ only by
    // case are distinct messages, not duplicates.
    [Fact]
    public async Task IdsThatDifferOnlyByCaseAreDistinctMessages()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider(options: HistoryOptions());

        await provider.SaveMessagesAsync(
            new("session"),
            [new ChatMessage(ChatRole.User, "upper") { MessageId = "Id" }, new ChatMessage(ChatRole.User, "lower") { MessageId = "id" }]);

        Assert.Equal(["Id", "id"], (await provider.GetMessagesAsync(new("session"))).Select(m => m.MessageId));
    }

    // Messages with blank and missing ids are always new, so several in one batch never count as duplicates of each other.
    [Fact]
    public async Task BlankAndMissingIdsInOneBatchNeverCollide()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider(options: HistoryOptions());

        await provider.SaveMessagesAsync(
            new("session"),
            [
                new ChatMessage(ChatRole.User, "1") { MessageId = " " },
                new ChatMessage(ChatRole.User, "2") { MessageId = " " },
                new ChatMessage(ChatRole.User, "3") { MessageId = "" },
                new ChatMessage(ChatRole.User, "4") { MessageId = "" },
                new ChatMessage(ChatRole.User, "5"),
                new ChatMessage(ChatRole.User, "6"),
            ]);

        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal(6, stored.Count);
        Assert.Equal(6, stored.Select(d => d["stable_message_id"].AsString).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task PersistenceDeadlineElapsesOnTheProvidersClock()
    {
        await PrepareAsync();
        TimeSpan timeout = TimeSpan.FromSeconds(30);
        // The save's pre-check read and counter run on the real server; the insert, inside the transaction, hangs until
        // the deadline on the provider's clock cancels it.
        var injector = FaultInjector.Over(Collection).Hang("InsertManyAsync", 1);
        var clock = new FakeTimeProvider();
        await using MongoDBChatHistoryProvider provider = CreateProvider(
            injector.Collection,
            HistoryOptions() with { PersistenceTimeout = timeout });
        provider.TimeProvider = clock;
        DateTimeOffset start = clock.GetUtcNow();

        Task save = provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "hello") { MessageId = "m1" }]);
        await injector.WaitUntilReachedAsync("InsertManyAsync", 1, save);

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => clock.RunAsync(() => save));
        Assert.True(clock.GetUtcNow() - start >= timeout);
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"], injector.Calls);
        // Nothing was committed: no message, and no counter (it would have been created inside the transaction).
        Assert.Empty(await AllDocumentsAsync());
    }

    private static MongoDBChatHistoryProviderOptions HistoryOptions() => Options() with { MaxMessages = 100 };
}
