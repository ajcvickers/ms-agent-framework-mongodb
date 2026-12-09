using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>Unit tests (no Docker) for the counter repair, chunked pre-check and clear paths of the save and clear transactions.</summary>
public sealed class MongoDBChatHistoryRepairAndChunkingUnitTests
{
    // The chunk boundaries: one read per started 5,000 ids, no empty trailing read.
    [Theory]
    [InlineData(1, 1)]
    [InlineData(5_000, 1)]
    [InlineData(5_001, 2)]
    [InlineData(10_000, 2)]
    public async Task ThePreCheckReadsOnceForEachStartedChunkOfFiveThousandIds(int count, int reads)
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);

        await provider.SaveMessagesAsync(
            "session",
            Enumerable.Range(0, count).Select(i => new ChatMessage(ChatRole.User, "m") { MessageId = "id-" + i }));

        Assert.Equal(reads, state.FindCount);
    }

    // Message ids are case-sensitive identities (the stored _id hashes them ordinally), so ids that differ only by
    // case are distinct messages, not duplicates.
    [Fact]
    public async Task IdsThatDifferOnlyByCaseAreDistinctMessages()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);

        await provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "upper") { MessageId = "Id" }, new ChatMessage(ChatRole.User, "lower") { MessageId = "id" }]);

        Assert.Equal(["Id", "id"], (await provider.GetMessagesAsync("session")).Select(m => m.MessageId));
    }

    // Blank and missing ids get fallback ids, so several in one batch never count as duplicates of each other.
    [Fact]
    public async Task BlankAndMissingIdsInOneBatchNeverCollide()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);

        await provider.SaveMessagesAsync(
            "session",
            [
                new ChatMessage(ChatRole.User, "1") { MessageId = " " },
                new ChatMessage(ChatRole.User, "2") { MessageId = " " },
                new ChatMessage(ChatRole.User, "3") { MessageId = "" },
                new ChatMessage(ChatRole.User, "4") { MessageId = "" },
                new ChatMessage(ChatRole.User, "5"),
                new ChatMessage(ChatRole.User, "6"),
            ]);

        BsonDocument[] stored = state.Documents.Where(d => d["_kind"] == "message").ToArray();
        Assert.Equal(6, stored.Length);
        Assert.Equal(6, stored.Select(d => d["stable_message_id"].AsString).Distinct(StringComparer.Ordinal).Count());
    }

    // A duplicate id is reported even when a blank-id message sits between the two copies.
    [Fact]
    public async Task ADuplicateIdSeparatedByIdlessMessagesIsStillRejected()
    {
        var state = new HistoryCollectionState();
        MongoDBChatHistoryProvider provider = CreateProvider(state);

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(
                "session",
                [
                    new ChatMessage(ChatRole.User, "a") { MessageId = "dup" },
                    new ChatMessage(ChatRole.User, "b"),
                    new ChatMessage(ChatRole.User, "c") { MessageId = "dup" },
                ]));

        Assert.Contains("duplicate message ID", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, state.TransactionAttempts);
    }

    [Fact]
    public async Task PersistenceDeadlineElapsesOnTheProvidersClock()
    {
        var clock = new FakeTimeProvider();
        var state = new HistoryCollectionState
        {
            InsertHandler = async (_, token) => await Task.Delay(Timeout.InfiniteTimeSpan, token),
        };
        var provider = new MongoDBChatHistoryProvider(
            HistoryCollectionProxy.Create(state),
            new MongoDBChatHistoryProviderOptions
            {
                ApplicationId = "app",
                AgentId = "agent",
                SessionId = "session",
                MaxMessages = 100,
                PersistenceTimeout = TimeSpan.FromSeconds(30),
            })
        {
            TimeProvider = clock,
        };

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => clock.RunAsync(() => provider.SaveMessagesAsync(
            "session",
            [new ChatMessage(ChatRole.User, "hello") { MessageId = "m1" }])));
    }

    private static MongoDBChatHistoryProvider CreateProvider(HistoryCollectionState state) =>
        new(HistoryCollectionProxy.Create(state), new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "app",
            AgentId = "agent",
            SessionId = "session",
            MaxMessages = 100,
        });
}
