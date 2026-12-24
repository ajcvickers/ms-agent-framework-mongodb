#pragma warning disable MAAI001 // Agent framework evaluation-purposes-only APIs in this package version.

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// R-028: a message without a MessageId takes its identity from a position reserved in the session's retry state, so a
/// retry of a batch of such messages is idempotent, while two genuinely identical batches are both stored.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryIdlessIdentityTests : HistoryRealServerTestBase
{
    private static readonly ChatClientAgent Agent = new(
        new ScriptedChatClient(new ChatResponse(new ChatMessage(ChatRole.Assistant, "unused"))),
        new ChatClientAgentOptions());

    private sealed class Session : AgentSession
    {
        public Session() => this.SetMongoDBIdentity(new("session"));

        public Session(AgentSessionStateBag stateBag)
            : base(stateBag)
        {
        }
    }

    private static ChatHistoryProvider.InvokedContext Invoked(AgentSession session, string text) =>
        new(Agent, session, [new ChatMessage(ChatRole.User, text)], []);

    private static string[] StableIds(IEnumerable<BsonDocument> stored) =>
        [.. stored.Select(d => d["stable_message_id"].AsString)];

    [Fact]
    public async Task AnIdlessMessageIsStoredUnderAPositionIdentity()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new Session();

        await provider.InvokedAsync(Invoked(session, "ok"), default);

        BsonDocument stored = Assert.Single(await MessageDocumentsAsync());
        Assert.Matches("^~pos:[0-9a-f]{32}:0$", stored["stable_message_id"].AsString);
        Assert.Equal(BsonNull.Value, stored["message_id"]);
    }

    [Fact]
    public async Task TheSameTextSavedTwiceInOneSessionIsStoredTwice()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new Session();

        await provider.InvokedAsync(Invoked(session, "ok"), default);
        await provider.InvokedAsync(Invoked(session, "ok"), default);
        await provider.InvokedAsync(Invoked(session, "ok"), default);

        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal(3, stored.Count);
        Assert.Equal(3, StableIds(stored).Distinct().Count());
        Assert.Equal(["ok", "ok", "ok"], (await provider.GetMessagesAsync(new("session"))).Select(m => m.Text));
    }

    [Fact]
    public async Task ABatchWithOnlyMessageIdsLeavesNoStateInTheSession()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new Session();

        await provider.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                Agent, session, [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }], []),
            default);

        Assert.Equal(1, session.StateBag.Count);
    }

    [Fact]
    public async Task AnIdlessSaveKeepsOnlyTheLineageAndPositionInTheSession()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new Session();

        await provider.InvokedAsync(Invoked(session, "ok"), default);

        Assert.Equal(2, session.StateBag.Count);
        System.Text.Json.JsonElement state = session.StateBag.Serialize().GetProperty(provider.StateKeys.Single());
        Assert.False(string.IsNullOrEmpty(state.GetProperty("lineage").GetString()));
        Assert.Equal(1L, state.GetProperty("next").GetInt64());
        Assert.Empty(state.GetProperty("batches").EnumerateObject());
    }

    [Fact]
    public async Task ARetryAfterALostCommitReplyFromARestoredOlderBagStoresOnce()
    {
        await PrepareAsync();
        var session = new Session();
        await using (MongoDBChatHistoryProvider warm = CreateProvider())
        {
            await warm.InvokedAsync(Invoked(session, "warm"), default);
        }

        // The bag as a durable store would have kept it before the next run.
        JsonElement older = session.StateBag.Serialize();

        var injector = FaultInjector.Over(Collection);
        await using (var lost = new MongoDBChatHistoryProvider(LostCommitReply.Wrap(injector.Collection), Options()))
        {
            await Assert.ThrowsAsync<MongoDBPersistenceException>(
                async () => await lost.InvokedAsync(Invoked(session, "ok"), default));
        }

        Assert.Equal(2, (await MessageDocumentsAsync()).Count); // the commit applied

        // Another process restores the older bag and retries the same batch with a new provider.
        var restored = new Session(AgentSessionStateBag.Deserialize(older));
        await using MongoDBChatHistoryProvider retry = CreateProvider();
        await retry.InvokedAsync(Invoked(restored, "ok"), default);

        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal(["warm", "ok"], (await retry.GetMessagesAsync(new("session"))).Select(m => m.Text));
        Assert.Equal(2, stored.Count);
        Assert.Equal(2, StableIds(stored).Distinct().Count());
    }

    [Fact]
    public async Task ARetryAfterADifferentBatchCommittedInBetweenStoresOnce()
    {
        await PrepareAsync();
        var session = new Session();

        var injector = FaultInjector.Over(Collection);
        await using (var lost = new MongoDBChatHistoryProvider(LostCommitReply.Wrap(injector.Collection), Options()))
        {
            await Assert.ThrowsAsync<MongoDBPersistenceException>(
                async () => await lost.InvokedAsync(Invoked(session, "A"), default));
        }

        await using MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.InvokedAsync(Invoked(session, "B"), default);
        await provider.InvokedAsync(Invoked(session, "A"), default); // the retry of the batch whose reply was lost

        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal(["A", "B"], (await provider.GetMessagesAsync(new("session"))).Select(m => m.Text));
        Assert.Equal(2, stored.Count);
    }

    [Fact]
    public async Task ABatchRetriedAfterARolledBackAttemptReusesItsPositions()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection).FailAfter("InsertManyAsync", 1, OfflineException());
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);
        var session = new Session();

        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            async () => await provider.InvokedAsync(Invoked(session, "same"), default));
        Assert.Empty(await MessageDocumentsAsync());
        string lineage = session.StateBag.Serialize().GetProperty(provider.StateKeys.Single()).GetProperty("lineage").GetString()!;
        await provider.InvokedAsync(Invoked(session, "same"), default);

        BsonDocument stored = Assert.Single(await MessageDocumentsAsync());
        Assert.Equal(PositionMessageId(lineage, 0), stored["stable_message_id"].AsString);
    }

    [Fact]
    public async Task ConcurrentIdenticalBatchesReserveDistinctRanges()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new Session();

        await Task.WhenAll(
            provider.InvokedAsync(Invoked(session, "same"), default).AsTask(),
            provider.InvokedAsync(Invoked(session, "same"), default).AsTask());

        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal(2, stored.Count);
        Assert.Equal(2, StableIds(stored).Distinct().Count());
        Assert.All(StableIds(stored), id => Assert.Matches("^~pos:[0-9a-f]{32}:[0-9]+$", id));
    }

    [Fact]
    public async Task AFreshBagOnASessionThatAlreadyHoldsTheSameTextStoresIt()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        await provider.InvokedAsync(Invoked(new Session(), "ok"), default);
        await provider.InvokedAsync(Invoked(new Session(), "ok"), default); // an app that lost its session state

        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal(2, stored.Count);
        Assert.Equal(2, StableIds(stored).Distinct().Count());
        Assert.All(StableIds(stored), id => Assert.Matches("^~pos:[0-9a-f]{32}:[0-9]+$", id));
    }

    [Fact]
    public async Task AMixedBatchCountsEveryMessageAndKeepsIdentitiesWithIds()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new Session();
        ChatMessage withId = new(ChatRole.User, "with id") { MessageId = "m-1" };

        await provider.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                Agent, session, [new ChatMessage(ChatRole.User, "first"), withId, new ChatMessage(ChatRole.User, "last")], []),
            default);
        await provider.InvokedAsync(Invoked(session, "next"), default);

        List<BsonDocument> stored = await MessageDocumentsAsync();
        string[] ids = StableIds(stored);
        string lineage = ids[0].Split(':')[1];
        Assert.Equal(PositionMessageId(lineage, 0), ids[0]);
        Assert.Matches("^m-1#[0-9a-f]{64}$", ids[1]);
        Assert.Equal(PositionMessageId(lineage, 2), ids[2]);
        Assert.Equal(PositionMessageId(lineage, 3), ids[3]); // the first batch reserved three positions
    }

    [Fact]
    public async Task ARejectedOversizedBatchBurnsItsPositionsAndTheNextSaveStillWorks()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new Session();

        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            async () => await provider.InvokedAsync(Invoked(session, new string('a', 17 * 1024 * 1024)), default));
        await provider.InvokedAsync(Invoked(session, "next"), default);

        string lineage = session.StateBag.Serialize().GetProperty(provider.StateKeys.Single()).GetProperty("lineage").GetString()!;
        BsonDocument stored = Assert.Single(await MessageDocumentsAsync());
        Assert.Equal(PositionMessageId(lineage, 1), stored["stable_message_id"].AsString);
        Assert.Equal(1L, stored["sequence"].AsInt64);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAgentRunWithoutMessageIdsStoresRepeatedTextAndReplaysIt(bool perServiceCall)
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var client = new ScriptedChatClient(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "one")),
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "one")));
        var agent = new ChatClientAgent(
            client,
            new ChatClientAgentOptions
            {
                ChatHistoryProvider = provider,
                RequirePerServiceCallChatHistoryPersistence = perServiceCall,
            });
        AgentSession session = await agent.CreateSessionAsync();
        session.SetMongoDBIdentity(new("session"));

        await agent.RunAsync("ok", session);
        await agent.RunAsync("ok", session);

        Assert.Equal(
            ["ok", "one", "ok", "one"],
            (await provider.GetMessagesAsync(new("session"))).Select(m => m.Text));
        string[] ids = StableIds(await MessageDocumentsAsync());
        Assert.Equal(4, ids.Distinct().Count());
        Assert.All(ids, id => Assert.Matches(@"^~pos:[0-9a-f]{32}:\d+$", id));
        Assert.Single(ids.Select(id => id.Split(':')[1]).Distinct());
    }

    // C1: the application restores the state from before a run whose commit applied but whose reply was lost, and runs
    // the turn again; the model answers differently. The batch reserves the positions the committed rows hold, so the
    // state is stale: the save starts a new lineage and appends, and the turns after it continue that lineage.
    [Fact]
    public async Task ARestoredOlderStateWithADifferentReplyStartsANewLineageAndAppends()
    {
        await PrepareAsync();
        var session = new Session();
        await using (MongoDBChatHistoryProvider warm = CreateProvider())
        {
            await warm.InvokedAsync(Turn(session, "warm", "w"), default);
        }

        string lineage = Lineage(session);
        JsonElement older = session.StateBag.Serialize();
        await LoseTheCommitReplyAsync(Turn(session, "hi", "hello"));

        var restored = new Session(AgentSessionStateBag.Deserialize(older));
        await using MongoDBChatHistoryProvider retry = CreateProvider();
        await retry.InvokedAsync(Turn(restored, "hi", "hello there"), default);

        string rotated = Lineage(restored);
        Assert.NotEqual(lineage, rotated);
        Assert.Matches("^[0-9a-f]{32}$", rotated);
        Assert.Equal(2L, Next(restored));
        Assert.Empty(RetryState(restored).GetProperty("batches").EnumerateObject());

        await retry.InvokedAsync(Turn(restored, "q1", "a1"), default);
        await retry.InvokedAsync(Turn(restored, "q2", "a2"), default);

        Assert.Equal(
            ["warm", "w", "hi", "hello", "hi", "hello there", "q1", "a1", "q2", "a2"],
            (await retry.GetMessagesAsync(new("session"))).Select(m => m.Text));
        string[] storedIds = StableIds(await MessageDocumentsAsync());
        Assert.Equal(
            [
                PositionMessageId(lineage, 0), PositionMessageId(lineage, 1),
                PositionMessageId(lineage, 2), PositionMessageId(lineage, 3),
                PositionMessageId(rotated, 0), PositionMessageId(rotated, 1),
                PositionMessageId(rotated, 2), PositionMessageId(rotated, 3),
                PositionMessageId(rotated, 4), PositionMessageId(rotated, 5),
            ],
            storedIds);
        Assert.Equal(rotated, Lineage(restored));
        Assert.Equal(6L, Next(restored));
    }

    // C1, partly stored: the restored state's longer batch repeats the stored rows' content at their positions and adds
    // one. The state is stale, so the whole batch is appended under a new lineage, the same-content prefix included.
    [Fact]
    public async Task ARestoredOlderStateWithALongerBatchStartsANewLineageAndAppendsAllOfIt()
    {
        await PrepareAsync();
        var session = new Session();
        await using (MongoDBChatHistoryProvider warm = CreateProvider())
        {
            await warm.InvokedAsync(Turn(session, "warm", "w"), default);
        }

        string lineage = Lineage(session);
        JsonElement older = session.StateBag.Serialize();
        await LoseTheCommitReplyAsync(Turn(session, "hi", "hello"));

        var restored = new Session(AgentSessionStateBag.Deserialize(older));
        await using MongoDBChatHistoryProvider retry = CreateProvider();
        await retry.InvokedAsync(Turn(restored, "hi", "hello", "and more"), default);

        string rotated = Lineage(restored);
        Assert.NotEqual(lineage, rotated);
        Assert.Equal(3L, Next(restored));
        Assert.Equal(
            ["warm", "w", "hi", "hello", "hi", "hello", "and more"],
            (await retry.GetMessagesAsync(new("session"))).Select(m => m.Text));
        Assert.Equal(
            [PositionMessageId(rotated, 0), PositionMessageId(rotated, 1), PositionMessageId(rotated, 2)],
            StableIds(await MessageDocumentsAsync()).Skip(4));
    }

    // C1, forks: three copies of one persisted state (concurrent requests for one session) save different content. The
    // first keeps the lineage; each later one finds the positions taken and starts a lineage of its own.
    [Fact]
    public async Task ForksOfOneStateWithDifferentContentAreAllStoredWithTheirOwnContent()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new Session();
        await provider.InvokedAsync(Turn(session, "warm", "w"), default);
        string lineage = Lineage(session);
        JsonElement snapshot = session.StateBag.Serialize();

        var a = new Session(AgentSessionStateBag.Deserialize(snapshot));
        var b = new Session(AgentSessionStateBag.Deserialize(snapshot));
        var c = new Session(AgentSessionStateBag.Deserialize(snapshot));
        await provider.InvokedAsync(Turn(a, "from tab A", "ra"), default);
        await provider.InvokedAsync(Turn(b, "from tab B", "rb"), default);
        await provider.InvokedAsync(Turn(c, "from tab C", "rc"), default);

        Assert.Equal(lineage, Lineage(a));
        Assert.Equal(3, new[] { Lineage(a), Lineage(b), Lineage(c) }.Distinct().Count());
        Assert.Equal(
            ["warm", "w", "from tab A", "ra", "from tab B", "rb", "from tab C", "rc"],
            (await provider.GetMessagesAsync(new("session"))).Select(m => m.Text));
        string[] storedIds = StableIds(await MessageDocumentsAsync());
        Assert.Equal(
            [
                PositionMessageId(lineage, 0), PositionMessageId(lineage, 1),
                PositionMessageId(lineage, 2), PositionMessageId(lineage, 3),
                PositionMessageId(Lineage(b), 0), PositionMessageId(Lineage(b), 1),
                PositionMessageId(Lineage(c), 0), PositionMessageId(Lineage(c), 1),
            ],
            storedIds);
    }

    // A failed attempt keeps the lineage it reserved under: when a later save in the same state starts a new lineage, the
    // retry of the failed batch still derives its first identities, finds them stored, and is not stored again.
    [Fact]
    public async Task ARetryOfAnAttemptReservedBeforeANewLineageKeepsItsIdentities()
    {
        await PrepareAsync();
        var session = new Session();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.InvokedAsync(Invoked(session, "warm"), default);
        string lineage = Lineage(session);
        await LoseTheCommitReplyAsync(Invoked(session, "A")); // stored at position 1; the attempt is kept

        var fork = new Session(AgentSessionStateBag.Deserialize(session.StateBag.Serialize()));
        await provider.InvokedAsync(Invoked(fork, "X"), default); // takes position 2
        await provider.InvokedAsync(Invoked(session, "C"), default); // position 2 is taken: a new lineage
        string rotated = Lineage(session);
        await provider.InvokedAsync(Invoked(session, "A"), default); // the retry of the lost reply

        Assert.NotEqual(lineage, rotated);
        Assert.Equal(["warm", "A", "X", "C"], (await provider.GetMessagesAsync(new("session"))).Select(m => m.Text));
        string[] storedIds = StableIds(await MessageDocumentsAsync());
        Assert.Equal(
            [
                PositionMessageId(lineage, 0), PositionMessageId(lineage, 1), PositionMessageId(lineage, 2),
                PositionMessageId(rotated, 0),
            ],
            storedIds);
        Assert.Empty(RetryState(session).GetProperty("batches").EnumerateObject());
    }

    // Only a position identity can make a state stale. A batch partly stored because of a message with an ID fails as
    // before, and the session keeps its lineage.
    [Fact]
    public async Task AMixedBatchPartlyStoredThroughItsMessageIdStillFailsAndKeepsTheLineage()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new Session();
        await provider.InvokedAsync(Invoked(session, "warm"), default);
        string lineage = Lineage(session);
        ChatMessage withId = new(ChatRole.User, "a") { MessageId = "m-1" };
        await provider.InvokedAsync(new ChatHistoryProvider.InvokedContext(Agent, session, [withId], []), default);

        MongoDBPersistenceException failure = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            async () => await provider.InvokedAsync(
                new ChatHistoryProvider.InvokedContext(
                    Agent, session, [withId, new ChatMessage(ChatRole.User, "b")], []),
                default));

        Assert.Contains("partly stored", failure.Message, StringComparison.Ordinal);
        Assert.Equal(lineage, Lineage(session));
        Assert.Equal(["warm", "a"], (await provider.GetMessagesAsync(new("session"))).Select(m => m.Text));
    }

    private async Task LoseTheCommitReplyAsync(ChatHistoryProvider.InvokedContext context)
    {
        var injector = FaultInjector.Over(Collection);
        await using var lost = new MongoDBChatHistoryProvider(LostCommitReply.Wrap(injector.Collection), Options());
        int before = (await MessageDocumentsAsync()).Count;
        await Assert.ThrowsAsync<MongoDBPersistenceException>(async () => await lost.InvokedAsync(context, default));
        Assert.True((await MessageDocumentsAsync()).Count > before); // the commit applied
    }

    private static ChatHistoryProvider.InvokedContext Turn(AgentSession session, string user, params string[] replies) =>
        new(
            Agent,
            session,
            [new ChatMessage(ChatRole.User, user)],
            [.. replies.Select(reply => new ChatMessage(ChatRole.Assistant, reply))]);

    private static JsonElement RetryState(AgentSession session) =>
        session.StateBag.Serialize().GetProperty("mongodb_history_pending_batches");

    private static string Lineage(AgentSession session) => RetryState(session).GetProperty("lineage").GetString()!;

    private static long Next(AgentSession session) => RetryState(session).GetProperty("next").GetInt64();

    private static string PositionMessageId(string lineage, long position) =>
        MongoDBChatHistoryProvider.PositionMessageId(lineage, position);

    private static MongoConnectionException OfflineException() =>
        new(
            new ConnectionId(
                new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            "offline");
}
