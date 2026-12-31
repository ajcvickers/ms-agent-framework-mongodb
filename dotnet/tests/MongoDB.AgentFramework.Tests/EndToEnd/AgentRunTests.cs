#pragma warning disable MAAI001 // AIContextProvider is an evaluation-purposes-only API in this package version.

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.RAG;
using MongoDB.Bson;
using MongoDB.Driver;
using MemoryEmbeddings = MongoDB.AgentFramework.Tests.Memory.RecordingEmbeddingGenerator;

namespace MongoDB.AgentFramework.Tests.EndToEnd;

/// <summary>
/// End-to-end tests that drive the package the way a user does: a real <see cref="ChatClientAgent"/> over a
/// scripted <see cref="RecordingChatClient"/>, with the MongoDB providers wired through
/// <see cref="ChatClientAgentOptions.ChatHistoryProvider"/> and <see cref="ChatClientAgentOptions.AIContextProviders"/>.
/// These exercise the composition seams the unit tests cannot.
/// </summary>
[FreshDatabase("Its tests create a history index or a vector search index and wait for it.")]
public sealed class AgentRunTests : IAsyncLifetime
{
    // Memory needs a user, so every run has one.
    private static readonly MongoDBSessionIdentity Conversation = new("session-a", "user-a");

    private static readonly TimeSpan IndexReadyTimeout = TimeSpan.FromMinutes(2);

    private RealDatabase _db = null!;

    private MongoClient _client => _db.Client;

    private string _databaseName => _db.Name;

    public async ValueTask InitializeAsync() =>
        _db = await RealDatabase.ForSharedTestAsync(GetType());

    // The view's client is the database's own (the shared client when shared): the test never disposes it.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HistoryRoundTripsAcrossTwoRuns()
    {
        IMongoCollection<BsonDocument> collection =
            _client.GetDatabase(_databaseName).GetCollection<BsonDocument>("chat_history");

        var options = new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "end-to-end",
            AgentId = "history-agent",
        };
        var history = new MongoDBChatHistoryProvider(collection, options);
        await history.EnsureIndexesAsync();

        var chatClient = new RecordingChatClient("first-reply", "second-reply");
        var agent = new ChatClientAgent(
            chatClient,
            new ChatClientAgentOptions { ChatHistoryProvider = history });
        AgentSession session = await agent.CreateSessionAsync();
        session.SetMongoDBIdentity(Conversation);

        await agent.RunAsync("first question", session);
        await agent.RunAsync("second question", session);

        Assert.Equal(2, chatClient.Requests.Count);
        IReadOnlyList<ChatMessage> secondRequest = chatClient.Requests[1];
        int firstUser = IndexOf(secondRequest, ChatRole.User, "first question");
        int firstAssistant = IndexOf(secondRequest, ChatRole.Assistant, "first-reply");
        int secondUser = IndexOf(secondRequest, ChatRole.User, "second question");

        Assert.True(
            firstUser >= 0 && firstAssistant > firstUser && secondUser > firstAssistant,
            "The second request should replay the first turn's user and assistant messages, in order, before the " +
            "new user message. Actual request: " + Describe(secondRequest));
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "integration-history")]
    public async Task ToolCallAndResultReplayExactlyOnTheNextRun()
    {
        IMongoCollection<BsonDocument> collection =
            _client.GetDatabase(_databaseName).GetCollection<BsonDocument>("chat_history");
        var history = new MongoDBChatHistoryProvider(
            collection,
            new MongoDBChatHistoryProviderOptions
            {
                ApplicationId = "end-to-end",
                AgentId = "history-agent",
            });
        await history.EnsureIndexesAsync();

        // Numbers the old BsonDocument.Parse path changed or rejected, carried in a tool call and its result.
        var call = new FunctionCallContent(
            "call-1",
            "lookup",
            new Dictionary<string, object?> { ["id"] = 9007199254740993L, ["price"] = 1.50m, ["limit"] = ulong.MaxValue });
        var result = new FunctionResultContent(
            "call-1",
            new Dictionary<string, object?> { ["total"] = 12345678901234567890.123456789m, ["delta"] = -0.0 });
        var script = new ChatResponse(
        [
            new ChatMessage(ChatRole.Assistant, [call]),
            new ChatMessage(ChatRole.Tool, [result]),
            new ChatMessage(ChatRole.Assistant, "done"),
        ]);
        var chatClient = new ScriptedChatClient(script, new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        var agent = new ChatClientAgent(chatClient, new ChatClientAgentOptions { ChatHistoryProvider = history });
        AgentSession session = await agent.CreateSessionAsync();
        session.SetMongoDBIdentity(new("session-tools"));

        await agent.RunAsync("look it up", session);
        await agent.RunAsync("again", session);

        // Two requests, one per run, and the replayed content must be new instances read back from storage rather
        // than the scripted objects themselves (a function-invoking client could call the inner client twice in run 1).
        Assert.Equal(2, chatClient.Requests.Count);
        IReadOnlyList<ChatMessage> replayed = chatClient.Requests[1];
        FunctionCallContent replayedCall = Assert.IsType<FunctionCallContent>(
            Assert.Single(Assert.Single(replayed, m => m.Contents.OfType<FunctionCallContent>().Any()).Contents));
        FunctionResultContent replayedResult = Assert.IsType<FunctionResultContent>(
            Assert.Single(Assert.Single(replayed, m => m.Contents.OfType<FunctionResultContent>().Any()).Contents));
        Assert.NotSame(call, replayedCall);
        Assert.NotSame(result, replayedResult);
        Assert.Equal(call.CallId, replayedCall.CallId);
        Assert.Equal(result.CallId, replayedResult.CallId);
        Assert.Equal(Json(call), Json(replayedCall));
        Assert.Equal(Json(result), Json(replayedResult));
        Assert.True(
            IndexOfContent<FunctionCallContent>(replayed) < IndexOfContent<FunctionResultContent>(replayed),
            "The call must come before its result. Actual request: " + Describe(replayed));
    }

    private static string Json(AIContent content) =>
        System.Text.Json.JsonSerializer.Serialize(content, AgentAbstractionsJsonUtilities.DefaultOptions);

    private static int IndexOfContent<T>(IReadOnlyList<ChatMessage> messages)
        where T : AIContent
    {
        for (int i = 0; i < messages.Count; i++)
        {
            if (messages[i].Contents.OfType<T>().Any())
            {
                return i;
            }
        }

        return -1;
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RagContextReachesTheModelAsUserContent()
    {
        (MongoDBRetriever ragProvider, string retrievedText, _) =
            await SeedAndProvisionRagAsync();
        {
            TextSearchProvider ragContext = ragProvider.CreateTextSearchProvider();
            var chatClient = new RecordingChatClient("answer");
            var agent = new ChatClientAgent(
                chatClient,
                new ChatClientAgentOptions { AIContextProviders = [ragContext] });
            AgentSession session = await agent.CreateSessionAsync();

            await agent.RunAsync("blue widgets", session);

            IReadOnlyList<ChatMessage> request = Assert.Single(chatClient.Requests);
            ChatMessage context = Assert.Single(
                request,
                message => message.Text?.Contains(retrievedText, StringComparison.Ordinal) == true);
            Assert.Equal(ChatRole.User, context.Role);
            Assert.DoesNotContain(request, message => message.Role == ChatRole.Tool);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task HistoryAndRagWorkTogetherOnOneAgent(bool streaming)
    {
        // R-027 and R-047: with both providers on one agent the run must not fail, the retrieved chunk must be
        // injected on every turn, and it must never be stored in, replayed from, or embedded as part of a later
        // query.
        (MongoDBRetriever ragProvider, string retrievedText, RecordingEmbeddingGenerator embeddings) =
            await SeedAndProvisionRagAsync();
        {
            MongoDBChatHistoryProvider history = await CreateHistoryProviderAsync();
            var chatClient = new RecordingChatClient("first-reply", "second-reply");
            var agent = new ChatClientAgent(
                chatClient,
                new ChatClientAgentOptions
                {
                    ChatHistoryProvider = history,
                    AIContextProviders = [ragProvider.CreateTextSearchProvider()],
                });
            AgentSession session = await agent.CreateSessionAsync();
            session.SetMongoDBIdentity(Conversation);

            await RunAsync(agent, "blue widgets", session, streaming);
            await RunAsync(agent, "more blue widgets", session, streaming);

            AssertEachRequestCarries(chatClient, retrievedText);
            AssertSecondRequestReplaysTheFirstTurn(chatClient);
            await AssertOnlyTheConversationIsStoredAsync(history);

            // The query for the second turn is built from the conversation, never from the injected chunk.
            string[] queries = embeddings.Calls.SelectMany(call => call).ToArray();
            Assert.Contains(queries, query => query.Contains("more blue widgets", StringComparison.Ordinal));
            Assert.DoesNotContain(queries, query => query.Contains(retrievedText, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task HistoryKeepsMemoryAndRagContextOutOfTheTranscript(bool ragFirst)
    {
        // History, Memory and RAG on one agent, in either provider order: each turn injects the recalled memory
        // and the retrieved chunk once, and only the conversation itself is stored in history.
        (MongoDBRetriever ragProvider, string retrievedText, _) =
            await SeedAndProvisionRagAsync();
        {
            const string RememberedText = "Remember that the customer prefers blue.";
            var scope = new MongoDBMemoryScope { ApplicationId = "end-to-end", UserId = "user-a" };
            var memory = new MongoDBMemoryProvider(
                _client.GetDatabase(_databaseName).GetCollection<BsonDocument>("memories"),
                new MemoryEmbeddings(),
                new MongoDBMemoryProviderOptions { ApplicationId = "end-to-end", NumCandidates = 10 });
            await memory.StoreAsync([new ChatMessage(ChatRole.User, RememberedText)], scope);
            await memory.EnsureVectorSearchIndexAsync(waitUntilReady: true, timeout: IndexReadyTimeout);
            await PollUntilAsync(
                async () => (await memory.SearchAsync("blue", scope, maxResults: 5)).Count > 0,
                "the stored memory to become searchable");

            MongoDBChatHistoryProvider history = await CreateHistoryProviderAsync();
            TextSearchProvider rag = ragProvider.CreateTextSearchProvider();
            var chatClient = new RecordingChatClient("first-reply", "second-reply");
            var agent = new ChatClientAgent(
                chatClient,
                new ChatClientAgentOptions
                {
                    ChatHistoryProvider = history,
                    AIContextProviders = ragFirst ? [rag, memory] : [memory, rag],
                });
            AgentSession session = await agent.CreateSessionAsync();
            session.SetMongoDBIdentity(Conversation);

            await agent.RunAsync("blue widgets", session);
            await agent.RunAsync("more blue widgets", session);

            AssertEachRequestCarries(chatClient, retrievedText, RememberedText);
            await AssertOnlyTheConversationIsStoredAsync(history);

            // Memory stored only what the caller stored: the retrieved chunk never became a memory.
            List<BsonDocument> memories = await _client.GetDatabase(_databaseName)
                .GetCollection<BsonDocument>("memories").Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
            Assert.NotEmpty(memories);
            Assert.DoesNotContain(
                memories,
                memoryDocument => memoryDocument.ToJson().Contains(retrievedText, StringComparison.Ordinal));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HistoryDoesNotPersistRagContext()
    {
        IMongoCollection<BsonDocument> collection =
            _client.GetDatabase(_databaseName).GetCollection<BsonDocument>("chat_history");

        var options = new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "end-to-end",
            AgentId = "history-agent",
        };
        var history = new MongoDBChatHistoryProvider(collection, options);
        await history.EnsureIndexesAsync();

        // Any context provider's output is kept out of history, whatever its role. This one injects a Tool-role
        // message; HistoryAndRagWorkTogetherOnOneAgent covers the real RAG provider.
        const string RetrievedText = "Widgets ship in blue for tenant A.";
        var contextProvider = new FakeRagContextProvider(RetrievedText);
        var chatClient = new RecordingChatClient("first-reply", "second-reply");
        var agent = new ChatClientAgent(
            chatClient,
            new ChatClientAgentOptions
            {
                ChatHistoryProvider = history,
                AIContextProviders = [contextProvider],
            });
        AgentSession session = await agent.CreateSessionAsync();
        session.SetMongoDBIdentity(Conversation);

        await agent.RunAsync("blue widgets", session);
        await agent.RunAsync("more blue widgets", session);

        // Non-vacuity guard: the injected context must actually have reached the model, otherwise "no injected
        // context in history" would hold merely because nothing was injected at all.
        Assert.True(
            chatClient.Requests.SelectMany(request => request).Any(message =>
                message.Text?.Contains(RetrievedText, StringComparison.Ordinal) == true),
            "The context provider injected no context into any request.");

        IReadOnlyList<ChatMessage> stored = await history.GetMessagesAsync(Conversation);
        Assert.NotEmpty(stored);
        Assert.DoesNotContain(
            stored,
            message => message.Text?.Contains(RetrievedText, StringComparison.Ordinal) == true);
        Assert.All(stored, message => Assert.Contains(message.Role, new[] { ChatRole.User, ChatRole.Assistant }));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASessionLoadedFromTheStoreContinuesItsOwnConversation()
    {
        // The store gives the loaded session its caller's identity, so the run needs nothing else, and another user's
        // session with the same id reaches a different conversation.
        var store = new MongoDBAgentSessionStore(
            _client.GetDatabase(_databaseName).GetCollection<BsonDocument>("agent_sessions"),
            new MongoDBAgentSessionStoreOptions { ApplicationId = "end-to-end", AgentId = "history-agent" });
        MongoDBChatHistoryProvider history = await CreateHistoryProviderAsync();
        var chatClient = new RecordingChatClient("first-reply", "other-reply", "second-reply");
        var agent = new ChatClientAgent(chatClient, new ChatClientAgentOptions { ChatHistoryProvider = history });
        var user = new MongoDBSessionIdentity("shared-id", "user-a");
        var other = new MongoDBSessionIdentity("shared-id", "user-b");
        await store.CreateAsync(user, await agent.CreateSessionAsync(), agent);
        await store.CreateAsync(other, await agent.CreateSessionAsync(), agent);

        await agent.RunAsync("one", (await store.GetAsync(user, agent))!.Session);
        await agent.RunAsync("two", (await store.GetAsync(other, agent))!.Session);
        await agent.RunAsync("three", (await store.GetAsync(user, agent))!.Session);

        Assert.Equal(["two"], chatClient.Requests[1].Select(message => message.Text));
        Assert.Equal(["one", "first-reply", "three"], chatClient.Requests[2].Select(message => message.Text));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [Trait("Category", "Integration")]
    public async Task ALongConversationKeepsEachProvidersContentInItsPlace(bool useHistory, bool useMemory, bool useRag)
    {
        // ABX-113: twelve turns, some with a tool call, alternately streamed, the session saved and loaded between them.
        // Without the MongoDB History the agent keeps the transcript in the session, so it is checked there instead.
        const int Turns = 12;
        const string RememberedText = "Remember that the customer prefers blue.";
        const string ToolResult = "stock: 7 blue widgets";
        static bool CallsTool(int turn) => turn is 4 or 9;
        static string Question(int turn) => $"blue widgets, question {turn:00}";
        static string Reply(int turn) => $"reply {turn:00}";

        string? retrievedText = null;
        var contextProviders = new List<AIContextProvider>();
        MongoDBMemoryProvider? memory = null;
        if (useMemory)
        {
            var scope = new MongoDBMemoryScope { ApplicationId = "end-to-end", UserId = "user-a" };
            memory = new MongoDBMemoryProvider(
                _client.GetDatabase(_databaseName).GetCollection<BsonDocument>("memories"),
                new MemoryEmbeddings(),
                new MongoDBMemoryProviderOptions { ApplicationId = "end-to-end", NumCandidates = 10 });
            await memory.StoreAsync([new ChatMessage(ChatRole.User, RememberedText)], scope);
            await memory.EnsureVectorSearchIndexAsync(waitUntilReady: true, timeout: IndexReadyTimeout);
            await PollUntilAsync(
                async () => (await memory.SearchAsync("blue", scope, maxResults: 5)).Count > 0,
                "the stored memory to become searchable");
            contextProviders.Add(memory);
        }

        if (useRag)
        {
            (MongoDBRetriever retriever, retrievedText, _) = await SeedAndProvisionRagAsync();
            contextProviders.Add(retriever.CreateTextSearchProvider());
        }

        MongoDBChatHistoryProvider? history = useHistory ? await CreateHistoryProviderAsync() : null;

        var script = new List<ChatResponse>();
        for (int turn = 1; turn <= Turns; turn++)
        {
            if (CallsTool(turn))
            {
                script.Add(new ChatResponse(new ChatMessage(
                    ChatRole.Assistant, [new FunctionCallContent($"call-{turn}", "check_stock")])));
            }

            script.Add(new ChatResponse(new ChatMessage(ChatRole.Assistant, Reply(turn))));
        }

        var chatClient = new ScriptedChatClient([.. script]);
        var agent = new ChatClientAgent(
            chatClient,
            new ChatClientAgentOptions
            {
                // Without the MongoDB History, the framework's in-memory one needs the filter the README gives, or it
                // stores what the providers add.
                ChatHistoryProvider = (ChatHistoryProvider?)history ?? new InMemoryChatHistoryProvider(
                    new InMemoryChatHistoryProviderOptions
                    {
                        StorageInputRequestMessageFilter = static messages => messages.Where(
                            static message =>
                                message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.External),
                    }),
                AIContextProviders = contextProviders,
                ChatOptions = new ChatOptions
                {
                    Tools = [AIFunctionFactory.Create(() => ToolResult, "check_stock")],
                },
            });
        var store = new MongoDBAgentSessionStore(
            _client.GetDatabase(_databaseName).GetCollection<BsonDocument>("agent_sessions"),
            new MongoDBAgentSessionStoreOptions { ApplicationId = "end-to-end", AgentId = "history-agent" });
        await store.CreateAsync(Conversation, await agent.CreateSessionAsync(), agent);

        // What the conversation is, apart from anything a provider adds to a request.
        var transcript = new List<string>();
        for (int turn = 1; turn <= Turns; turn++)
        {
            MongoDBAgentSessionRecord record = (await store.GetAsync(Conversation, agent))!;
            int firstRequest = chatClient.Requests.Count;
            await RunAsync(agent, Question(turn), record.Session, streaming: turn % 2 == 0);
            await store.SetAsync(Conversation, record.Session, agent, record.Version);

            var before = new List<string>(transcript) { "user:" + Question(turn) };
            if (CallsTool(turn))
            {
                transcript.AddRange(["user:" + Question(turn), $"call:call-{turn}", $"result:call-{turn}"]);
            }
            else
            {
                transcript.Add("user:" + Question(turn));
            }

            transcript.Add("assistant:" + Reply(turn));

            Assert.Equal(firstRequest + (CallsTool(turn) ? 2 : 1), chatClient.Requests.Count);
            for (int request = firstRequest; request < chatClient.Requests.Count; request++)
            {
                IReadOnlyList<ChatMessage> sent = chatClient.Requests[request];
                List<ChatMessage> context = sent.Where(IsContext).ToList();
                Assert.Equal((useMemory ? 1 : 0) + (useRag ? 1 : 0), context.Count);
                Assert.All(context, message => Assert.Equal(ChatRole.User, message.Role));
                if (useMemory)
                {
                    Assert.Single(context, message => message.Text.Contains(RememberedText, StringComparison.Ordinal));
                }

                if (useRag)
                {
                    Assert.Single(context, message => message.Text.Contains(retrievedText!, StringComparison.Ordinal));
                }

                // The second request of a tool turn also carries the call and its result.
                IEnumerable<string> expected = request == firstRequest
                    ? before
                    : [.. before, $"call:call-{turn}", $"result:call-{turn}"];
                Assert.Equal(expected, sent.Where(message => !IsContext(message)).SelectMany(Lines));
            }
        }

        if (history is not null)
        {
            Assert.Equal(transcript, (await history.GetMessagesAsync(Conversation)).SelectMany(Lines));
        }

        if (memory is not null)
        {
            // By default only what the user said is remembered: every question once, and nothing else.
            List<BsonDocument> memories = await _client.GetDatabase(_databaseName)
                .GetCollection<BsonDocument>("memories").Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
            Assert.Equal(
                Enumerable.Range(1, Turns).Select(Question).Append(RememberedText).Order(StringComparer.Ordinal),
                memories.Select(document => document["content"].AsString).Order(StringComparer.Ordinal));
        }

        bool IsContext(ChatMessage message) =>
            message.Text.Contains(RememberedText, StringComparison.Ordinal) ||
            (retrievedText is not null && message.Text.Contains(retrievedText, StringComparison.Ordinal));

        static IEnumerable<string> Lines(ChatMessage message) => message.Contents.Select(content => content switch
        {
            FunctionCallContent call => "call:" + call.CallId,
            FunctionResultContent result => "result:" + result.CallId,
            _ => message.Role.Value + ":" + content,
        });
    }

    private async Task<MongoDBChatHistoryProvider> CreateHistoryProviderAsync()
    {
        IMongoCollection<BsonDocument> collection =
            _client.GetDatabase(_databaseName).GetCollection<BsonDocument>("chat_history");
        var history = new MongoDBChatHistoryProvider(collection, new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "end-to-end",
            AgentId = "history-agent",
        });
        await history.EnsureIndexesAsync();
        return history;
    }

    private static async Task RunAsync(ChatClientAgent agent, string text, AgentSession session, bool streaming)
    {
        if (!streaming)
        {
            await agent.RunAsync(text, session);
            return;
        }

        await foreach (AgentResponseUpdate _ in agent.RunStreamingAsync(text, session))
        {
        }
    }

    /// <summary>Each request must contain every text exactly once, so nothing is injected twice or replayed.</summary>
    private static void AssertEachRequestCarries(RecordingChatClient chatClient, params string[] contextTexts)
    {
        Assert.Equal(2, chatClient.Requests.Count);
        foreach (IReadOnlyList<ChatMessage> request in chatClient.Requests)
        {
            foreach (string text in contextTexts)
            {
                Assert.Single(request, message => message.Text?.Contains(text, StringComparison.Ordinal) == true);
            }

            Assert.DoesNotContain(request, message => message.Role == ChatRole.Tool);
        }
    }

    private static void AssertSecondRequestReplaysTheFirstTurn(RecordingChatClient chatClient)
    {
        IReadOnlyList<ChatMessage> secondRequest = chatClient.Requests[1];
        int firstUser = IndexOf(secondRequest, ChatRole.User, "blue widgets");
        int firstAssistant = IndexOf(secondRequest, ChatRole.Assistant, "first-reply");
        int secondUser = IndexOf(secondRequest, ChatRole.User, "more blue widgets");
        Assert.True(
            firstUser >= 0 && firstAssistant > firstUser && secondUser > firstAssistant,
            "The second request should replay the first turn in order before the new question. Actual request: " +
            Describe(secondRequest));
    }

    private static async Task AssertOnlyTheConversationIsStoredAsync(MongoDBChatHistoryProvider history)
    {
        IReadOnlyList<ChatMessage> stored = await history.GetMessagesAsync(Conversation);
        Assert.Equal(
            ["blue widgets", "first-reply", "more blue widgets", "second-reply"],
            stored.Select(message => message.Text));
    }

    private static int IndexOf(IReadOnlyList<ChatMessage> messages, ChatRole role, string text)
    {
        for (int index = 0; index < messages.Count; index++)
        {
            if (messages[index].Role == role && messages[index].Text == text)
            {
                return index;
            }
        }

        return -1;
    }

    private static string Describe(IReadOnlyList<ChatMessage> messages) =>
        "[" + string.Join("; ", messages.Select(message => $"{message.Role.Value}:{message.Text}")) + "]";

    /// <summary>
    /// Creates the test's collection, seeds one tenant-A chunk, provisions and waits for the vector
    /// index, and returns a provider already proven to retrieve that
    /// chunk. Atlas Search indexes newly written documents asynchronously, so the caller is handed a provider that
    /// is known to return the chunk before an agent run, keeping the run itself deterministic.
    /// </summary>
    private async Task<(MongoDBRetriever Provider, string RetrievedText, RecordingEmbeddingGenerator Embeddings)> SeedAndProvisionRagAsync()
    {
        const string RetrievedText = "Widgets ship in blue for tenant A.";
        const string VectorIndexName = "agent_framework_rag_vector";

        IMongoDatabase database = _client.GetDatabase(_databaseName);
        await database.CreateCollectionAsync("rag_chunks");
        IMongoCollection<BsonDocument> collection = database.GetCollection<BsonDocument>("rag_chunks");
        await collection.InsertOneAsync(
            new BsonDocument
            {
                { "_id", "chunk-1" },
                { "text", RetrievedText },
                { "embedding", new BsonArray([1.0, 0.0, 0.0]) },
                { "tenant_id", "tenant-a" },
            });

        var vectorDefinition = new MongoDBVectorSearchIndexDefinition(
            VectorIndexName,
            "embedding",
            vectorDimensions: 3,
            similarity: "cosine",
            filterFieldPaths: ["tenant_id"]);
        await RAGSearchHelpers.ProvisionAsync(collection, vectorDefinition, search: null, IndexReadyTimeout);

        var options = new MongoDBRetrieverOptions
        {
            SearchMode = MongoDBSearchMode.VectorAnn,
            VectorIndexName = VectorIndexName,
            MaxResults = 5,
            MandatoryFilter = MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
        };
        var embeddings = new RecordingEmbeddingGenerator();
        var provider = new MongoDBRetriever(collection, embeddings, options);
        await PollUntilSearchableAsync(provider, "blue widgets", "chunk-1");
        return (provider, RetrievedText, embeddings);
    }

    private static async Task PollUntilAsync(Func<Task<bool>> condition, string description)
    {
        using var cts = new CancellationTokenSource(IndexReadyTimeout);
        try
        {
            while (!await condition())
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cts.Token);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out waiting for {description}.");
        }
    }

    private static async Task PollUntilSearchableAsync(
        MongoDBRetriever provider,
        string query,
        string expectedId)
    {
        using var cts = new CancellationTokenSource(IndexReadyTimeout);
        try
        {
            while (true)
            {
                IReadOnlyList<MongoDBSearchResult> results = await provider.SearchAsync(query, cts.Token);
                if (results.Any(result => result.Id == expectedId))
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(1), cts.Token);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for '{expectedId}' to become searchable for query '{query}'.");
        }
    }

    /// <summary>
    /// Injects a single Tool-role context message, to show that history keeps out injected context of any role
    /// (see <see cref="HistoryDoesNotPersistRagContext"/>).
    /// </summary>
    private sealed class FakeRagContextProvider(string contextText) : AIContextProvider
    {
        public override IReadOnlyList<string> StateKeys => [];

        protected override ValueTask<AIContext> ProvideAIContextAsync(
            InvokingContext context,
            CancellationToken cancellationToken) =>
            new(new AIContext { Messages = [new ChatMessage(ChatRole.Tool, contextText)] });
    }
}
