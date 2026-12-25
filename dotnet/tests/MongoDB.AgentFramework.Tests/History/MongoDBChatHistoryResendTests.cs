using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// Each message is saved on its own terms: one with an id is stored once, whatever it is sent with, and one without an id
/// is always new. A client that sends a turn again after a failure sends the same user message, and gets another answer.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryResendTests : HistoryRealServerTestBase
{
    private static ChatMessage User(string text, string? id = null) => new(ChatRole.User, text) { MessageId = id };

    private static ChatMessage Assistant(string text, string? id = null) => new(ChatRole.Assistant, text) { MessageId = id };

    private async Task<IEnumerable<string>> TextsAsync(MongoDBChatHistoryProvider provider) =>
        (await provider.GetMessagesAsync(new("session"))).Select(static message => message.Text);

    [Theory]
    [InlineData("b")]
    [InlineData(null)]
    public async Task ATurnSentAgainAddsOnlyItsNewAnswer(string? answerId)
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.SaveMessagesAsync(new("session"), [User("question", "u"), Assistant("first", "a")]);

        await provider.SaveMessagesAsync(new("session"), [User("question", "u"), Assistant("second", answerId)]);

        Assert.Equal(["question", "first", "second"], await TextsAsync(provider));
        Assert.Equal([1L, 2L, 3L], (await MessageDocumentsAsync()).Select(static d => d["sequence"].AsInt64));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAgentCanRunTheSameMessageAgain(bool perServiceCall)
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var agent = new ChatClientAgent(
            new ScriptedChatClient(
                new ChatResponse(Assistant("first", "a")),
                new ChatResponse(Assistant("second", "b")),
                new ChatResponse(Assistant("third", "c"))),
            new ChatClientAgentOptions
            {
                ChatHistoryProvider = provider,
#pragma warning disable MAAI001
                RequirePerServiceCallChatHistoryPersistence = perServiceCall,
#pragma warning restore MAAI001
            });
        AgentSession session = await agent.CreateSessionAsync();
        session.SetMongoDBIdentity(new("session"));

        await agent.RunAsync([User("question", "u")], session);
        await agent.RunAsync([User("question", "u")], session);
        await agent.RunAsync([User("next", "u2")], session);

        Assert.Equal(["question", "first", "second", "next", "third"], await TextsAsync(provider));
    }

    [Fact]
    public async Task AMessageThatIsTwiceInOneBatchIsStoredOnce()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();

        await provider.SaveMessagesAsync(new("session"), [User("question", "u"), Assistant("answer"), User("question", "u")]);

        Assert.Equal(["question", "answer"], await TextsAsync(provider));
        Assert.Equal([1L, 2L], (await MessageDocumentsAsync()).Select(static d => d["sequence"].AsInt64));
    }

    [Fact]
    public async Task AMessageThatAnotherSaveStoresMeanwhileIsNotStoredAgain()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider other = CreateProvider();
        FaultInjector injector = FaultInjector.Over(Collection).OnCall(
            "FindOneAndUpdateAsync", 1, _ => other.SaveMessagesAsync(new("session"), [User("question", "u"), Assistant("first", "a")]));
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        await provider.SaveMessagesAsync(new("session"), [User("question", "u"), Assistant("second", "b")]);

        Assert.Equal(["question", "first", "second"], await TextsAsync(provider));
        Assert.Equal([1L, 2L, 3L], (await MessageDocumentsAsync()).Select(static d => d["sequence"].AsInt64));
    }

    // The driver runs a transaction again after a transient error, and the first run may have been committed after all. The
    // hook stands in for that run: the same documents are stored when this one inserts them.
    [Fact]
    public async Task ATransactionThatWasCommittedAndRunsAgainStoresAMessageWithoutAnIdOnce()
    {
        await PrepareAsync();
        FaultInjector injector = FaultInjector.Over(Collection).OnCall(
            "InsertManyAsync",
            1,
            args => Collection.InsertManyAsync(
                args.OfType<IEnumerable<BsonDocument>>().First().Select(static d => d.DeepClone().AsBsonDocument).ToArray()));
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        await provider.SaveMessagesAsync(new("session"), [User("question"), Assistant("answer", "a")]);

        Assert.Equal(["question", "answer"], await TextsAsync(provider));
    }

    [Fact]
    public async Task MessagesWithoutAnIdAreNotLookedUp()
    {
        await PrepareAsync();
        FaultInjector injector = FaultInjector.Over(Collection);
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        await provider.SaveMessagesAsync(new("session"), [User("question"), Assistant("answer")]);

        Assert.Equal(["FindOneAndUpdateAsync", "InsertManyAsync"], injector.Calls);
    }

    // The other writer's document took a sequence number without raising the counter, so this save meets both kinds of
    // duplicate: first the message, then the number.
    [Fact]
    public async Task AStoredMessageAndATakenSequenceNumberAreBothHandled()
    {
        await PrepareAsync();
        FaultInjector injector = FaultInjector.Over(Collection).OnCall("InsertManyAsync", 1, async args =>
        {
            BsonDocument first = args.OfType<IEnumerable<BsonDocument>>().First().First();
            await Collection.InsertOneAsync(first.DeepClone().AsBsonDocument);
        });
        await using MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        await provider.SaveMessagesAsync(new("session"), [User("question", "u"), Assistant("answer", "a")]);
        await provider.SaveMessagesAsync(new("session"), [User("next")]);

        Assert.Equal(["question", "answer", "next"], await TextsAsync(provider));
        Assert.Equal([1L, 2L, 3L], (await MessageDocumentsAsync()).Select(static d => d["sequence"].AsInt64));
    }

    [Fact]
    public async Task ARunLeavesNothingInTheSession()
    {
        await PrepareAsync();
        await using MongoDBChatHistoryProvider provider = CreateProvider();
        var agent = new ChatClientAgent(
            new ScriptedChatClient(new ChatResponse(Assistant("ok")), new ChatResponse(Assistant("ok"))),
            new ChatClientAgentOptions { ChatHistoryProvider = provider });
        AgentSession session = await agent.CreateSessionAsync();
        session.SetMongoDBIdentity(new("session"));
        string before = session.StateBag.Serialize().GetRawText();

        await agent.RunAsync("ok", session);
        await agent.RunAsync("ok", session);

        Assert.Empty(provider.StateKeys);
        Assert.Equal(before, session.StateBag.Serialize().GetRawText());
        Assert.Equal(["ok", "ok", "ok", "ok"], await TextsAsync(provider));
    }
}
