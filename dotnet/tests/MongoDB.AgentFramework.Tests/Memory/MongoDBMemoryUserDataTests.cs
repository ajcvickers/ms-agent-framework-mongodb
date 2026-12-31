#pragma warning disable MAAI001 // InvokedContext is for evaluation.
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Observability;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>What an application does to show a user what is remembered about them, and to delete it.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
public sealed class MongoDBMemoryUserDataTests : MemoryRealServerTestBase
{
    private static readonly MongoDBMemoryScope UserScope = new() { ApplicationId = "app", UserId = "u" };

    // ---- Listing ----

    [Fact]
    public async Task AListShowsEachMemorysTextAndMessageId()
    {
        MongoDBMemoryProvider provider = CreateProvider();
        await provider.StoreAsync([Said("I ride a blue bike", "m1")], UserScope);
        await provider.StoreAsync([Said("My size is 54")], UserScope);

        MongoDBMemoryPage page = await provider.ListAsync(UserScope);

        Assert.Equal(
            [("I ride a blue bike", "m1"), ("My size is 54", null)],
            page.Items.Select(item => (item.Text, item.MessageId)).OrderBy(item => item.Text, StringComparer.Ordinal));
    }

    [Fact]
    public async Task AListShowsAnotherWritersDocumentWithoutTextAsAnEmptyOne()
    {
        await Collection.InsertOneAsync(new BsonDocument
        {
            { "_id", "foreign" }, { "content", 7 }, { "message_id", 8 },
            { "application_id", "app" }, { "user_id", "u" },
        });

        MongoDBMemoryEntry listed = Assert.Single((await CreateProvider().ListAsync(UserScope)).Items);

        Assert.Equal(string.Empty, listed.Text);
        Assert.Null(listed.MessageId);
    }

    // ---- Deleting by message ----

    [Fact]
    public async Task DeletingByMessageIdDeletesThoseMessagesOfThatUserOnly()
    {
        MongoDBMemoryProvider provider = CreateProvider();
        await provider.StoreAsync([Said("one", "m1"), Said("two", "m2"), Said("three", "m3")], UserScope);
        await provider.StoreAsync([Said("theirs", "m1")], new() { ApplicationId = "app", UserId = "v" });
        await provider.StoreAsync([Said("without an id")], UserScope);

        Assert.Equal(2, await provider.DeleteByMessageIdAsync(["m1", "m3", "missing"], UserScope));

        Assert.Equal(["theirs", "two", "without an id"], await TextsAsync());
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData("first", 1)]
    public async Task DeletingByMessageIdReachesEverySessionUnlessTheScopeNamesOne(string? sessionId, long expected)
    {
        MongoDBMemoryProvider provider = CreateProvider();
        await provider.StoreAsync([Said("said once", "m")], UserScope.WithSession("first"));
        await provider.StoreAsync([Said("said again", "m")], UserScope.WithSession("second"));

        Assert.Equal(expected, await provider.DeleteByMessageIdAsync(["m"], UserScope.WithSession(sessionId)));

        Assert.Equal(2 - expected, (await AllDocumentsAsync()).Count);
    }

    [Fact]
    public async Task DeletingNoMessageIdsDeletesNothing()
    {
        MongoDBMemoryProvider provider = CreateProvider();
        await provider.StoreAsync([Said("kept", "m")], UserScope);

        Assert.Equal(0, await provider.DeleteByMessageIdAsync([], UserScope));

        Assert.Equal(["kept"], await TextsAsync());
    }

    // Message ids are the application's, and need not be unique across users: the scope has to be as narrow as a clear's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletingByMessageIdNeedsAScopeNarrowEnoughToClear(bool anyUser)
    {
        MongoDBMemoryProvider provider = CreateProvider();
        await provider.StoreAsync([Said("shared", "m")], new() { ApplicationId = "app" });
        await provider.StoreAsync([Said("theirs", "m")], UserScope);

        await Assert.ThrowsAsync<ArgumentException>(
            () => provider.DeleteByMessageIdAsync(["m"], new() { ApplicationId = "app", AnyUser = anyUser }));

        Assert.Equal(["shared", "theirs"], await TextsAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task DeletingByMessageIdRefusesABlankId(string? id)
    {
        MongoDBMemoryProvider provider = CreateProvider();
        await provider.StoreAsync([Said("kept", "m")], UserScope);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => provider.DeleteByMessageIdAsync(["m", id!], UserScope));
        await Assert.ThrowsAsync<ArgumentNullException>(() => provider.DeleteByMessageIdAsync(null!, UserScope));

        Assert.Equal(["kept"], await TextsAsync());
    }

    // ---- Deleting by time ----

    private static readonly DateTimeOffset Noon = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    public static TheoryData<long?, long?, string[]> Windows => new()
    {
        // Bounds are in ticks after noon. A memory is stored to the millisecond; from includes, before excludes.
        { null, null, [] },
        { 0, null, ["earlier"] },
        { 1, null, ["earlier", "noon"] },
        { null, 0, ["later", "noon"] },
        { null, 1, ["later"] },
        { 0, 1, ["earlier", "later"] },
        { -1, 1, ["earlier", "later"] },
        { TimeSpan.TicksPerMillisecond, null, ["earlier", "noon"] },
        { null, TimeSpan.TicksPerMillisecond, ["later"] },
    };

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task AClearCanBeLimitedToWhenTheMemoriesWereStored(long? from, long? before, string[] kept)
    {
        MongoDBMemoryProvider provider = await StoreAtAsync(
            ("earlier", Noon.AddDays(-1)), ("noon", Noon), ("later", Noon.AddMilliseconds(1)));

        // Another offset than the stored one: a bound is a moment.
        long deleted = await provider.ClearAsync(
            UserScope,
            createdFrom: from is { } f ? Noon.AddTicks(f).ToOffset(TimeSpan.FromHours(5)) : null,
            createdBefore: before is { } b ? Noon.AddTicks(b).ToOffset(TimeSpan.FromHours(-7)) : null);

        Assert.Equal(3 - kept.Length, deleted);
        Assert.Equal(kept, await TextsAsync());
    }

    [Fact]
    public async Task TheFurthestBoundsReachEverything()
    {
        MongoDBMemoryProvider provider = await StoreAtAsync(("noon", Noon));

        Assert.Equal(1, await provider.ClearAsync(UserScope, DateTimeOffset.MinValue, DateTimeOffset.MaxValue));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task AClearRefusesBoundsWithNothingBetweenThem(long before)
    {
        MongoDBMemoryProvider provider = await StoreAtAsync(("noon", Noon));

        await Assert.ThrowsAsync<ArgumentException>(
            () => provider.ClearAsync(UserScope, Noon, Noon.AddTicks(before)));

        Assert.Equal(["noon"], await TextsAsync());
    }

    [Fact]
    public async Task ATimeBoundDoesNotWidenWhatAClearMayReach()
    {
        MongoDBMemoryProvider provider = await StoreAtAsync(("noon", Noon));

        await Assert.ThrowsAsync<ArgumentException>(
            () => provider.ClearAsync(new MongoDBMemoryScope { ApplicationId = "app" }, createdBefore: Noon.AddDays(1)));

        Assert.Equal(["noon"], await TextsAsync());
    }

    // ---- A collection whose collation ignores case ----

    [Fact]
    [FreshDatabase("It creates a collection with its own collation.")]
    public async Task ListingAndDeletingStayExactInACaseInsensitiveCollection()
    {
        await Db.Database.CreateCollectionAsync("collated", new CreateCollectionOptions
        {
            Collation = new Collation("en", strength: CollationStrength.Secondary),
        });
        IMongoCollection<BsonDocument> collated = Db.Collection("collated");
        MongoDBMemoryProvider provider = CreateProvider(collated);
        var shouted = new MongoDBMemoryScope { ApplicationId = "app", UserId = "U" };
        await provider.StoreAsync([Said("mine", "m")], UserScope);
        await provider.StoreAsync([Said("theirs", "M")], shouted);
        string theirId = Assert.Single(
            await collated.Find(new BsonDocument("content", "theirs")).ToListAsync())["_id"].AsString;

        Assert.Equal("mine", Assert.Single((await provider.ListAsync(UserScope)).Items).Text);
        Assert.False(await provider.DeleteByIdAsync(theirId, UserScope));
        Assert.Equal(1, await provider.DeleteByMessageIdAsync(["m", "M"], UserScope));
        await provider.StoreAsync([Said("mine again", "m2")], UserScope);
        Assert.Equal(1, await provider.ClearAsync(UserScope));

        Assert.Equal("theirs", Assert.Single(await collated.Find(new BsonDocument()).ToListAsync())["content"]);
    }

    // ---- Long messages ----

    [Fact]
    public async Task AMessageOverTheMaximumLengthIsNotRememberedAndTheOthersAre()
    {
        var embeddings = new RecordingEmbeddingGenerator();
        var logger = new RecordingLogger<MongoDBMemoryProvider>();
        MongoDBMemoryProvider provider = CreateProvider(
            embeddings: embeddings, options: new() { MaxMessageLength = 5 }, logger: logger);

        Assert.Equal(1, await provider.StoreAsync([Said("12345"), Said("123456")], UserScope));

        Assert.Equal(["12345"], await TextsAsync());
        Assert.Equal(["12345"], Assert.Single(embeddings.Calls));
        RecordedLogEntry warning = Assert.Single(logger.Entries, entry => entry.Level >= LogLevel.Warning);
        string message = warning.Message;
        Assert.Contains("1", message);
        Assert.Contains("MaxMessageLength", message);
        Assert.DoesNotContain("123456", message);
    }

    [Fact]
    public async Task WhenEveryMessageIsTooLongNothingIsEmbeddedOrStored()
    {
        var embeddings = new RecordingEmbeddingGenerator();
        MongoDBMemoryProvider provider = CreateProvider(embeddings: embeddings, options: new() { MaxMessageLength = 2 });

        Assert.Equal(0, await provider.StoreAsync([Said("123"), Said("456")], UserScope));

        Assert.Empty(embeddings.Calls);
        Assert.Empty(await AllDocumentsAsync());
    }

    [Fact]
    public async Task ARunsLongMessageIsNotRemembered()
    {
        MongoDBMemoryProvider provider = CreateProvider(options: new() { MaxMessageLength = 10 });

        await RunAsync(provider, Said("short"), Said("a pasted log, far too long"));

        Assert.Equal(["short"], await TextsAsync());
    }

    [Fact]
    public async Task ByDefaultALongMessageIsRemembered()
    {
        string text = new('x', 100_000);

        Assert.Equal(1, await CreateProvider().StoreAsync([Said(text)], UserScope));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void TheMaximumLengthMustBePositive(int length) =>
        Assert.Throws<MongoDBConfigurationException>(
            () => CreateProvider(options: new() { MaxMessageLength = length }));

    // Half of an emoji, as a client that cuts texts to a length leaves behind. MongoDB stores only whole characters.
    [Fact]
    public async Task HalfACharacterDoesNotFailTheRun()
    {
        MongoDBMemoryProvider provider = CreateProvider();
        var message = new ChatMessage(ChatRole.User, "my bike \ud83d") { MessageId = "id \ude00" };

        await RunAsync(provider, message, Said("\ude00 is red \ud83d\ude00"));

        Assert.Equal(["my bike \ufffd", "\ufffd is red \ud83d\ude00"], await TextsAsync());
        Assert.Equal(1, await provider.DeleteByMessageIdAsync(["id \ude00"], UserScope));
    }

    // ---- What a run remembers by default: what the user just said ----

    // Some callers keep the conversation themselves and send all of it with every turn.
    [Fact]
    public async Task OfATranscriptOnlyWhatTheUserSaidLastIsRemembered()
    {
        var embeddings = new RecordingEmbeddingGenerator();
        MongoDBMemoryProvider provider = CreateProvider(embeddings: embeddings);

        await RunAsync(provider, Said("q1"), Replied("a1"), Said("q2"), Said("q3"));

        Assert.Equal(["q2", "q3"], Assert.Single(embeddings.Calls));
        Assert.Equal(["q2", "q3"], (await TextsAsync()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ADeletedMemoryDoesNotComeBackWithTheNextTranscript()
    {
        MongoDBMemoryProvider provider = CreateProvider();
        await RunAsync(provider, Said("q1"));
        MongoDBMemoryEntry entry = Assert.Single((await provider.ListAsync(UserScope)).Items);
        Assert.True(await provider.DeleteByIdAsync(entry.MemoryId, UserScope));

        await RunAsync(provider, Said("q1"), Replied("a1"), Said("q2"));

        Assert.Equal(["q2"], await TextsAsync());
    }

    // A tool can end the turn, and some clients keep a call and the reply after it in one message.
    [Fact]
    public async Task ADeletedMemoryDoesNotComeBackWhenItsTurnEndedInAToolCall()
    {
        MongoDBMemoryProvider provider = CreateProvider();

        await RunAsync(
            provider,
            Said("q1"),
            new ChatMessage(ChatRole.Assistant, [new TextContent("a1"), new FunctionCallContent("call-1", "read_page")]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", "a page")]),
            Said("q2"));

        Assert.Equal(["q2"], await TextsAsync());
    }

    // A caller can start the reply for the model, or put a tool's result after the question.
    [Fact]
    public async Task WhatFollowsTheUsersLastMessageDoesNotHideIt()
    {
        MongoDBMemoryProvider provider = CreateProvider();

        await RunAsync(
            provider, Said("q1"), Replied("a1"), Said("q2"), new ChatMessage(ChatRole.System, "be brief"), Replied("Sure, "));

        Assert.Equal(["q2"], await TextsAsync());
    }

    [Fact]
    public async Task AStorageFilterStillDecidesAboutTheWholeTranscript()
    {
        MongoDBMemoryProvider provider = CreateProvider(
            options: new() { StorageInputRequestMessageFilter = static messages => messages });

        await RunAsync(
            provider, Said("q1"), Replied("a1"), new ChatMessage(ChatRole.User, "q2") { AuthorName = "Ada" });

        Assert.Equal(["a1", "q1", "q2"], (await TextsAsync()).Order(StringComparer.Ordinal));
    }

    // A workflow hands one agent's reply to the next as a message of the user, with the first agent's name.
    [Fact]
    public async Task AnotherAgentsReplyInAWorkflowIsNotRememberedAsTheUsersWords()
    {
        var logger = new RecordingLogger<MongoDBMemoryProvider>();
        MongoDBMemoryProvider provider = CreateProvider(logger: logger);
        Workflow workflow = AgentWorkflowBuilder.BuildSequential(
            Agent("researcher", "text from a web page"), Agent("writer", "done", provider));

        await workflow.AsAIAgent().RunAsync("hello");

        BsonDocument stored = Assert.Single(await AllDocumentsAsync());
        Assert.Equal(("user", "hello"), (stored["role"].AsString, stored["content"].AsString));
        RecordedLogEntry note = Assert.Single(
            logger.Entries, static entry => entry.Message.Contains("names an author", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, note.Level);
        Assert.Contains("StorageInputRequestMessageFilter", note.Message);
        Assert.DoesNotContain("web page", note.Message);
        Assert.DoesNotContain("researcher", note.Message);

        static AIAgent Agent(string name, string answer, params AIContextProvider[] providers) => new ChatClientAgent(
            new ScriptedChatClient(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer))),
            new ChatClientAgentOptions { Id = name, Name = name, AIContextProviders = providers });
    }

    // Its tool calls, and its requests to approve one, stay messages of an assistant, between the user's words and its reply.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatTheUserSaidIsRememberedByAnAgentAfterOneThatUsedATool(bool needsApproval)
    {
        AIFunction readPage = AIFunctionFactory.Create(static () => "a page", "read_page");
        MongoDBMemoryProvider provider = CreateProvider();
        AIAgent researcher = new ChatClientAgent(
            new ScriptedChatClient(
                new ChatResponse(new ChatMessage(
                    ChatRole.Assistant, [new TextContent("Let me look."), new FunctionCallContent("call-1", "read_page")])),
                new ChatResponse(new ChatMessage(ChatRole.Assistant, "text from a web page"))),
            new ChatClientAgentOptions
            {
                Id = "researcher",
                Name = "researcher",
                ChatOptions = new() { Tools = [needsApproval ? new ApprovalRequiredAIFunction(readPage) : readPage] },
            });
        AIAgent writer = new ChatClientAgent(
            new ScriptedChatClient(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))),
            new ChatClientAgentOptions { Id = "writer", Name = "writer", AIContextProviders = [provider] });

        AIAgent workflow = AgentWorkflowBuilder.BuildSequential(researcher, writer).AsAIAgent();
        AgentSession session = await workflow.CreateSessionAsync();

        AgentResponse response = await workflow.RunAsync("hello", session);
        if (needsApproval)
        {
            Assert.Empty(await TextsAsync());
            // The workflow's own request comes first, and then the agent's that it is about.
            ToolApprovalRequestContent request = response.Messages
                .SelectMany(static message => message.Contents).OfType<ToolApprovalRequestContent>().First();
            await workflow.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(approved: true)]), session);
        }

        Assert.Equal(["hello"], await TextsAsync());
    }

    // The workflow gives the replies in it to an agent as messages of the user, with the names of the agents that made them.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfATranscriptSentToAWorkflowOnlyWhatTheUserSaidLastIsRemembered(bool repliedWithACall)
    {
        MongoDBMemoryProvider provider = CreateProvider();
        AIAgent workflow = AgentWorkflowBuilder.BuildSequential(Agent("researcher"), Agent("writer")).AsAIAgent();
        ChatMessage[] reply = repliedWithACall
            ?
            [
                new(ChatRole.Assistant, [new TextContent("a1"), new FunctionCallContent("call-1", "read_page")])
                {
                    AuthorName = "writer",
                },
                new(ChatRole.Tool, [new FunctionResultContent("call-1", "a page")]) { AuthorName = "writer" },
            ]
            : [new(ChatRole.Assistant, "a1") { AuthorName = "writer" }];

        await workflow.RunAsync([Said("q1"), .. reply, Said("q2")]);

        Assert.Equal(["q2"], await TextsAsync());

        AIAgent Agent(string name) => new ChatClientAgent(
            new ScriptedChatClient(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))),
            new ChatClientAgentOptions { Id = name, Name = name, AIContextProviders = [provider] });
    }

    [Fact]
    public async Task AnImageAfterAnotherAgentsReplyDoesNotBringAnEarlierMessageBack()
    {
        MongoDBMemoryProvider provider = CreateProvider();

        await RunAsync(
            provider,
            Said("q1"),
            new ChatMessage(ChatRole.User, "a1") { AuthorName = "writer" },
            new ChatMessage(ChatRole.User, [new UriContent("https://example.com/bike.png", "image/png")]));

        Assert.Empty(await TextsAsync());
    }

    // ---- Changing a message before it is remembered, with the framework's storage filter ----

    [Fact]
    public async Task AStorageFilterCanChangeWhatIsRememberedOfAMessage()
    {
        var embeddings = new RecordingEmbeddingGenerator();
        MongoDBMemoryProvider provider = CreateProvider(embeddings: embeddings, options: new()
        {
            StorageInputRequestMessageFilter = static messages => messages
                .Where(static m => m.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.External)
                .Select(static m => new ChatMessage(m.Role, m.Text.Replace("4111", "****"))
                {
                    MessageId = m.MessageId,
                    AuthorName = m.AuthorName,
                }),
        });

        await RunAsync(
            provider,
            Said("my card is 4111", "m"),
            Said("an earlier turn", "old").WithAgentRequestMessageSource(
                AgentRequestMessageSourceType.ChatHistory, "history"));

        BsonDocument stored = Assert.Single(await AllDocumentsAsync());
        Assert.Equal("my card is ****", stored["content"]);
        Assert.Equal("m", stored["message_id"]);
        Assert.Equal(["my card is ****"], Assert.Single(embeddings.Calls));
    }

    // A filter that builds new messages drops the marks that say where each came from.
    [Fact]
    public async Task AStorageFilterThatRebuildsMessagesCannotStoreWhatContextProvidersAdded()
    {
        var given = new List<string>();
        MongoDBMemoryProvider provider = CreateProvider(options: new()
        {
            StorageInputRequestMessageFilter = messages => messages.Select(m =>
            {
                given.Add(m.Text);
                return new ChatMessage(m.Role, m.Text);
            }),
        });
        var recalled = new ChatMessage(ChatRole.User, "a recalled memory")
        {
            AdditionalProperties = new() { [MongoDBMemoryProvider.GeneratedTagKey] = true },
        };

        await RunAsync(
            provider,
            Said("asked"),
            recalled,
            Said("a retrieved passage").WithAgentRequestMessageSource(
                AgentRequestMessageSourceType.AIContextProvider, "rag"));

        Assert.Equal(["asked"], await TextsAsync());
        Assert.Equal(["asked"], given);
    }

    // ---- Helpers ----

    private static ChatMessage Said(string text, string? id = null) => new(ChatRole.User, text) { MessageId = id };

    private static ChatMessage Replied(string text) => new(ChatRole.Assistant, text);

    private static async Task RunAsync(MongoDBMemoryProvider provider, params ChatMessage[] request) =>
        await provider.InvokedAsync(
            new AIContextProvider.InvokedContext(new StubAgent(), null, request, []), CancellationToken.None);

    private async Task<IEnumerable<string>> TextsAsync() =>
        (await AllDocumentsAsync()).Select(document => document["content"].AsString)
            .Order(StringComparer.Ordinal).ToList();

    // Stored through the provider, then dated: the provider takes its time from the clock of the machine.
    private async Task<MongoDBMemoryProvider> StoreAtAsync(params (string Text, DateTimeOffset At)[] memories)
    {
        MongoDBMemoryProvider provider = CreateProvider();
        foreach ((string text, DateTimeOffset at) in memories)
        {
            await provider.StoreAsync([Said(text)], UserScope);
            await Collection.UpdateOneAsync(
                new BsonDocument("content", text),
                Builders<BsonDocument>.Update.Set("created_at", at.UtcDateTime));
        }

        return provider;
    }
}
