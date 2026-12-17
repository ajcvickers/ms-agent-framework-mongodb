using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using static MongoDB.AgentFramework.Tests.RAG.RAGChunkDocuments;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// <see cref="MongoDBRAGContextProvider"/> over a <see cref="MongoDBRAGProvider"/> on a real Atlas Local collection
/// with a real vector index. Query-construction tests assert the text that reached the embedding generator; the
/// failure tests hold or fail the real <c>aggregate</c> call through a <see cref="FaultInjector"/>.
/// </summary>
/// <remarks>
/// Differences from the hand-written double: scores are real cosine scores (asserted positive, not a canned 0.9);
/// a search on a missing index returns nothing (the query-construction tests need no index); the first searches
/// after an index is queryable can be empty, so tests that need results first poll a separate control provider (its
/// own embedding stand-in, so the asserted <c>Calls</c> stay exact) to the settled answer. Everything is seeded before
/// the index is created.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag")]
public sealed class MongoDBRAGContextProviderTests : RAGRealServerTestBase
{
    private const string Aggregate = "AggregateAsync";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static MongoDBRAGProviderOptions Options(
        MongoDBSearchMode mode = MongoDBSearchMode.VectorAnn,
        string tenant = "tenant-a") =>
        new()
        {
            SearchMode = mode,
            MandatoryFilter = MongoDBRAGFilter.Equal("tenant_id", tenant),
        };

    private static BsonDocument SourcedChunk(string id, string text, string? name, string? url)
    {
        BsonDocument chunk = Chunk(id, text, QueryEmbedding, "tenant-a");
        if (name is not null || url is not null)
        {
            var source = new BsonDocument();
            if (name is not null)
            {
                source["name"] = name;
            }

            if (url is not null)
            {
                source["url"] = url;
            }

            chunk["source"] = source;
        }

        return chunk;
    }

    /// <summary>
    /// Seeds <paramref name="chunks"/>, provisions the vector index and waits (control provider, own embedding stand-in)
    /// until a search settles on one result per chunk.
    /// </summary>
    private async Task SeedAndSettleAsync(MongoDBRAGProviderOptions options, params BsonDocument[] chunks)
    {
        await SeedAsync(chunks);
        await ProvisionAsync(vector: true, search: false);
        await using MongoDBRAGProvider control = CreateProvider(options);
        await RAGSearchHelpers.SearchUntilCountAsync(control, "blue widgets", chunks.Length, Deadline);
    }

    private static MongoDBRAGContextProvider Adapter(
        MongoDBRAGProvider provider,
        MongoDBRAGContextProviderOptions? options = null) =>
        new(provider, options);

    [Fact(Timeout = 90_000)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task SuppliesOneUserMessageWithOneContentPerChunk()
    {
        // Two chunks whose embeddings differ, so the real cosine order is known: chunk-1 equals the query vector.
        BsonDocument first = SourcedChunk("chunk-1", "Widgets ship in blue.", "Catalog", "https://example.test/c");
        BsonDocument second = SourcedChunk("chunk-2", "Gadgets ship in red.", "Manual", null);
        second["embedding"] = new BsonArray(new[] { 0.9, 0.1, 0.0 });
        await SeedAndSettleAsync(Options(), first, second);
        await using MongoDBRAGProvider provider = CreateProvider(Options());

        AIContext context = await InvokeAsync(Adapter(provider), "what color are widgets");

        ChatMessage message = RagMessage(context);
        Assert.Equal(ChatRole.User, message.Role);
        Assert.Equal(2, message.Contents.Count);
        TextContent firstContent = Assert.IsType<TextContent>(message.Contents[0]);
        TextContent secondContent = Assert.IsType<TextContent>(message.Contents[1]);
        Assert.Equal("Widgets ship in blue.", firstContent.Text);
        Assert.Equal("Gadgets ship in red.", secondContent.Text);
        Assert.Equal("chunk-1", firstContent.AdditionalProperties!["_rag_id"]);
        Assert.True((double)firstContent.AdditionalProperties["_rag_score"]! > 0);
        // The context's score is the very score of the result it was built from, not a transformed one.
        Assert.Equal(
            Assert.IsType<MongoDBRAGResult>(Assert.IsType<CitationAnnotation>(Assert.Single(firstContent.Annotations!)).RawRepresentation).Score,
            firstContent.AdditionalProperties["_rag_score"]);
        Assert.Equal("Catalog", firstContent.AdditionalProperties["_rag_source_name"]);
        Assert.Equal("https://example.test/c", firstContent.AdditionalProperties["_rag_source_url"]);
        Assert.Equal("chunk-2", secondContent.AdditionalProperties!["_rag_id"]);
        Assert.True((double)secondContent.AdditionalProperties["_rag_score"]! > 0);
        Assert.Equal(
            Assert.IsType<MongoDBRAGResult>(Assert.IsType<CitationAnnotation>(Assert.Single(secondContent.Annotations!)).RawRepresentation).Score,
            secondContent.AdditionalProperties["_rag_score"]);
        Assert.True(
            (double)firstContent.AdditionalProperties["_rag_score"]! > (double)secondContent.AdditionalProperties["_rag_score"]!);
        Assert.Equal("Manual", secondContent.AdditionalProperties["_rag_source_name"]);
        Assert.NotNull(context.Instructions);
        Assert.DoesNotContain("Widgets ship in blue.", context.Instructions);
    }

    [Fact(Timeout = 90_000)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task ContextMessageSerializesWithoutBsonPayload()
    {
        // R-047: a context message that reaches a serializing consumer (a chat history store, a session
        // serializer) must not carry a BsonDocument that System.Text.Json cannot write.
        BsonDocument chunk = SourcedChunk("chunk-1", "Widgets ship in blue.", "Catalog", "https://example.test/c");
        chunk["category"] = "docs";
        MongoDBRAGProviderOptions options = Options();
        options.MetadataFieldNames = ["category"];
        await SeedAndSettleAsync(options, chunk);
        await using MongoDBRAGProvider provider = CreateProvider(options);

        AIContext context = await InvokeAsync(Adapter(provider), "what color are widgets");

        ChatMessage message = RagMessage(context);
        string json = JsonSerializer.Serialize(message, AIJsonUtilities.DefaultOptions);
        Assert.Contains("Widgets ship in blue.", json);
        // The category metadata and raw document live on the result only; none of it may leak into the message JSON.
        Assert.DoesNotContain("docs", json);
        Assert.DoesNotContain("category", json);
        Assert.DoesNotContain(
            message.AdditionalProperties!.Values,
            value => value is MongoDBRAGResult or BsonValue or BsonDocument);
    }

    [Fact(Timeout = 90_000)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task ContextMessageIsTaggedAsGeneratedAndNotAsFrameworkExternalInput()
    {
        await SeedAndSettleAsync(Options(), SourcedChunk("chunk-1", "Widgets ship in blue.", null, null));
        await using MongoDBRAGProvider provider = CreateProvider(Options());

        AIContext context = await InvokeAsync(Adapter(provider), "what color are widgets");

        ChatMessage message = RagMessage(context);
        Assert.True((bool)message.AdditionalProperties![MongoDBRAGContextProvider.GeneratedTagKey]!);
        // The framework stamps provider output so stores can tell it from the caller's own messages.
        Assert.Equal(AgentRequestMessageSourceType.AIContextProvider, message.GetAgentRequestMessageSourceType());
    }

    [Fact(Timeout = 90_000)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task EmptyResultsProduceAnEmptyContextWithoutInstructions()
    {
        // The collection holds a chunk of tenant-a, proven searchable first; the adapter's provider is scoped to
        // tenant-b, so its empty answer is the filter's and not an index that is merely behind.
        await SeedAsync(Chunk("chunk-1"));
        await ProvisionAsync(vector: true, search: false);
        var injector = FaultInjector.Over(Collection);
        await using MongoDBRAGProvider scoped = CreateProvider(Options(tenant: "tenant-b"), collection: injector.Collection);
        await using MongoDBRAGProvider control = CreateProvider(Options());
        await RAGSearchHelpers.EmptyProofAsync(scoped, "query", "blue widgets", 1, Deadline, control);
        int aggregatesBefore = injector.CallCount(Aggregate);

        AIContext context = await InvokeAsync(Adapter(scoped), "query");

        Assert.Equal(aggregatesBefore + 1, injector.CallCount(Aggregate));
        AssertNoRagContext(context);
        Assert.Null(context.Instructions);
    }

    [Fact(Timeout = 60_000)]
    public async Task RetrievalFailuresFailOpenToAnEmptyContext()
    {
        // A connection failure can't be produced on demand against a live server, so the aggregate call fails.
        var failure = new MongoConnectionException(
            new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            "offline");
        var injector = FaultInjector.Over(Collection);
        injector.FailBefore(Aggregate, 1, failure);
        await using MongoDBRAGProvider provider = CreateProvider(Options(), collection: injector.Collection);

        AIContext context = await InvokeAsync(Adapter(provider), "query");

        AssertNoRagContext(context);
        Assert.Null(context.Instructions);
        Assert.Equal(1, injector.CallCount(Aggregate));
    }

    [Fact(Timeout = 60_000)]
    public async Task TimeoutFailuresFailOpenToAnEmptyContext()
    {
        var injector = FaultInjector.Over(Collection);
        injector.Hang(Aggregate, 1);
        var clock = new ObservedClock();
        var timeout = TimeSpan.FromSeconds(30);
        MongoDBRAGProviderOptions options = Options();
        options.RetrievalTimeout = timeout;
        await using MongoDBRAGProvider provider = CreateProvider(options, collection: injector.Collection, clock: clock);

        Task<AIContext> invoke = InvokeAsync(Adapter(provider), "query").AsTask();
        // The clock moves only once the search sits in the held aggregate call, with its deadline timer registered.
        await injector.WaitUntilReachedAsync(Aggregate, 1, invoke);
        Assert.Equal(1, clock.CountTimersDue(timeout));
        clock.Advance(timeout);

        AIContext context = await invoke;
        AssertNoRagContext(context);
        Assert.Equal(1, injector.CallCount(Aggregate));
    }

    [Fact(Timeout = 60_000)]
    public async Task CancellationPropagatesRatherThanFailingOpen()
    {
        var injector = FaultInjector.Over(Collection);
        injector.Hang(Aggregate, 1);
        await using MongoDBRAGProvider provider = CreateProvider(Options(), collection: injector.Collection);
        using var cancellation = new CancellationTokenSource();

        Task<AIContext> invoke = contextInvoke(Adapter(provider), cancellation.Token);
        await injector.WaitUntilReachedAsync(Aggregate, 1, invoke);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invoke);
        Assert.Equal(1, injector.CallCount(Aggregate));

        static Task<AIContext> contextInvoke(MongoDBRAGContextProvider adapter, CancellationToken token) =>
            adapter.InvokingAsync(
                new AIContextProvider.InvokingContext(
                    new StubAgent(),
                    null,
                    new AIContext { Messages = [new ChatMessage(ChatRole.User, "query")] }),
                token).AsTask();
    }

    [Fact(Timeout = 60_000)]
    public async Task RecentMessageWindowLimitsQueryConstruction()
    {
        var embeddings = new RecordingEmbeddingGenerator();
        var injector = FaultInjector.Over(Collection);
        await using MongoDBRAGProvider provider = CreateProvider(Options(), embeddings, injector.Collection);
        MongoDBRAGContextProvider contextProvider = Adapter(
            provider,
            new MongoDBRAGContextProviderOptions { MaxRecentMessages = 1 });

        await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext
                {
                    Messages =
                    [
                        new ChatMessage(ChatRole.User, "first"),
                        new ChatMessage(ChatRole.User, "second"),
                    ],
                }),
            default);

        Assert.Equal(["second"], Assert.Single(embeddings.Calls));
        Assert.Equal(1, injector.CallCount(Aggregate));
    }

    [Fact(Timeout = 60_000)]
    public async Task QuerySelectionOnlyIncludesNonEmptyUserAndAssistantMessages()
    {
        var embeddings = new RecordingEmbeddingGenerator();
        var injector = FaultInjector.Over(Collection);
        await using MongoDBRAGProvider provider = CreateProvider(Options(), embeddings, injector.Collection);
        MongoDBRAGContextProvider contextProvider = Adapter(provider);

        await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext
                {
                    Messages =
                    [
                        new ChatMessage(ChatRole.System, "system prompt"),
                        new ChatMessage(ChatRole.User, "  "),
                        new ChatMessage(ChatRole.User, "what color are widgets"),
                        new ChatMessage(ChatRole.Tool, "unrelated tool output"),
                        new ChatMessage(ChatRole.Assistant, "widgets ship in blue"),
                    ],
                }),
            default);

        string query = Assert.Single(embeddings.Calls)[0];
        Assert.Contains("what color are widgets", query);
        Assert.Contains("widgets ship in blue", query);
        Assert.DoesNotContain("system prompt", query);
        Assert.DoesNotContain("unrelated tool output", query);
        Assert.Equal(1, injector.CallCount(Aggregate));
    }

    [Fact(Timeout = 60_000)]
    public async Task QuerySelectionExcludesProviderGeneratedRagContextPreventingSelfRetrieval()
    {
        var embeddings = new RecordingEmbeddingGenerator();
        var injector = FaultInjector.Over(Collection);
        await using MongoDBRAGProvider provider = CreateProvider(Options(), embeddings, injector.Collection);
        MongoDBRAGContextProvider contextProvider = Adapter(provider);
        var generatedMessage = new ChatMessage(ChatRole.Assistant, "Widgets ship in blue by default.")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [MongoDBRAGContextProvider.GeneratedTagKey] = true,
            },
        };

        await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext
                {
                    Messages =
                    [
                        new ChatMessage(ChatRole.User, "what color are widgets"),
                        generatedMessage,
                    ],
                }),
            default);

        // The generated message carries the deterministic tag even though its role is Assistant, so role
        // filtering alone would not have excluded it; only tag-based exclusion prevents this self-retrieval
        // feedback loop.
        string query = Assert.Single(embeddings.Calls)[0];
        Assert.Contains("what color are widgets", query);
        Assert.DoesNotContain("Widgets ship in blue by default.", query);
        Assert.Equal(1, injector.CallCount(Aggregate));
    }

    [Fact(Timeout = 60_000)]
    public async Task MaxRecentMessagesWindowAppliesAfterFilteringNotBeforeIt()
    {
        var embeddings = new RecordingEmbeddingGenerator();
        var injector = FaultInjector.Over(Collection);
        await using MongoDBRAGProvider provider = CreateProvider(Options(), embeddings, injector.Collection);
        MongoDBRAGContextProvider contextProvider = Adapter(
            provider,
            new MongoDBRAGContextProviderOptions { MaxRecentMessages = 1 });
        var generatedMessage = new ChatMessage(ChatRole.User, "stale generated context")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [MongoDBRAGContextProvider.GeneratedTagKey] = true,
            },
        };

        await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext
                {
                    Messages =
                    [
                        new ChatMessage(ChatRole.User, "first"),
                        new ChatMessage(ChatRole.Assistant, "second"),
                        generatedMessage,
                    ],
                }),
            default);

        // If MaxRecentMessages windowed the raw messages before role/tag filtering, the trailing generated User
        // message would be the only one kept by the window and then filtered away entirely, producing an empty
        // query and no embedding call at all. Filtering first proves "second" -- the most recent real
        // conversation message -- is what gets embedded.
        Assert.Equal(["second"], Assert.Single(embeddings.Calls));
        Assert.Equal(1, injector.CallCount(Aggregate));
    }

    [Fact(Timeout = 90_000)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task ContextMessagesKeepTheCompleteResultOnTheCitation()
    {
        BsonDocument chunk = SourcedChunk("chunk-1", "Widgets ship in blue.", "Catalog", "https://example.test/c");
        chunk["category"] = "docs";
        MongoDBRAGProviderOptions options = Options();
        options.MetadataFieldNames = ["category"];
        await SeedAndSettleAsync(options, chunk);
        await using MongoDBRAGProvider provider = CreateProvider(options);

        AIContext context = await InvokeAsync(Adapter(provider), "what color are widgets");

        TextContent content = Assert.IsType<TextContent>(Assert.Single(RagMessage(context).Contents));
        CitationAnnotation citation = Assert.IsType<CitationAnnotation>(Assert.Single(content.Annotations!));
        var result = Assert.IsType<MongoDBRAGResult>(citation.RawRepresentation);
        Assert.Equal("chunk-1", result.Id);
        Assert.True(result.Score > 0);
        Assert.Equal("docs", result.Metadata["category"].AsString);
        Assert.Equal("docs", result.RawDocument["category"].AsString);
    }

    [Fact(Timeout = 90_000)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task ContextMessagesCarryStandardCitationAnnotationsWithSourceNameAndUrl()
    {
        await SeedAndSettleAsync(
            Options(),
            SourcedChunk("chunk-1", "Widgets ship in blue.", "Catalog", "https://example.test/c"));
        await using MongoDBRAGProvider provider = CreateProvider(Options());

        AIContext context = await InvokeAsync(Adapter(provider), "what color are widgets");

        TextContent content = Assert.IsType<TextContent>(Assert.Single(RagMessage(context).Contents));
        CitationAnnotation citation = Assert.IsType<CitationAnnotation>(Assert.Single(content.Annotations!));
        // Source name/link must be visible to the model through the framework's standard citation annotation
        // shape, matching TextSearchProvider's citation semantics per rag.md 364-373.
        Assert.Equal("Catalog", citation.Title);
        Assert.Equal(new Uri("https://example.test/c"), citation.Url);
        // The complete MongoDBRAGResult (score, metadata, raw BSON) must still be reachable, not reduced to the
        // narrower citation shape, per rag.md 369-372.
        var raw = Assert.IsType<MongoDBRAGResult>(citation.RawRepresentation);
        Assert.Equal("chunk-1", raw.Id);
        Assert.True(raw.Score > 0);
    }

    [Fact(Timeout = 90_000)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task EachChunkContentCarriesItsOwnCitation()
    {
        BsonDocument first = SourcedChunk("chunk-1", "Widgets ship in blue.", "Catalog", "https://example.test/c");
        BsonDocument second = SourcedChunk("chunk-2", "Gadgets ship in red.", "Manual", "https://example.test/m");
        second["embedding"] = new BsonArray(new[] { 0.9, 0.1, 0.0 });
        await SeedAndSettleAsync(Options(), first, second);
        await using MongoDBRAGProvider provider = CreateProvider(Options());

        AIContext context = await InvokeAsync(Adapter(provider), "what color are widgets");

        ChatMessage message = RagMessage(context);
        CitationAnnotation[] citations = message.Contents
            .Cast<TextContent>()
            .Select(content => Assert.IsType<CitationAnnotation>(Assert.Single(content.Annotations!)))
            .ToArray();
        Assert.Equal(["Catalog", "Manual"], citations.Select(citation => citation.Title));
        Assert.Equal(
            [new Uri("https://example.test/c"), new Uri("https://example.test/m")],
            citations.Select(citation => citation.Url));
        Assert.Equal(
            ["chunk-1", "chunk-2"],
            citations.Select(citation => Assert.IsType<MongoDBRAGResult>(citation.RawRepresentation).Id));
    }

    [Fact(Timeout = 90_000)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task ChunkWithoutASourceHasNoCitationTitleOrUrlButKeepsItsText()
    {
        await SeedAndSettleAsync(Options(), SourcedChunk("chunk-1", "Widgets ship in blue.", null, null));
        await using MongoDBRAGProvider provider = CreateProvider(Options());

        AIContext context = await InvokeAsync(Adapter(provider), "what color are widgets");

        TextContent content = Assert.IsType<TextContent>(Assert.Single(RagMessage(context).Contents));
        Assert.Equal("Widgets ship in blue.", content.Text);
        CitationAnnotation citation = Assert.IsType<CitationAnnotation>(Assert.Single(content.Annotations!));
        Assert.Null(citation.Title);
        Assert.Null(citation.Url);
        Assert.Equal("chunk-1", content.AdditionalProperties!["_rag_id"]);
    }

    [Fact(Timeout = 90_000)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task ContextMessagesOmitCitationUrlWhenSourceUrlIsMissingOrInvalid()
    {
        // The stored source has a name and: no url; text that is not a url; a relative path (not an absolute url; a rooted "/docs/a" is deliberately not used because .NET on Unix parses it as an absolute file:// uri, which the provider then accepts). Each
        // result's SourceUrl carries what was stored, and none of them becomes a citation Url.
        await SeedAndSettleAsync(
            Options(),
            SourcedChunk("chunk-missing", "Widgets ship in blue.", "Catalog", null),
            SourcedChunk("chunk-text", "Widgets ship in blue.", "Catalog", "not a url"),
            SourcedChunk("chunk-relative", "Widgets ship in blue.", "Catalog", "docs/a"));
        await using MongoDBRAGProvider provider = CreateProvider(Options());

        AIContext context = await InvokeAsync(Adapter(provider), "what color are widgets");

        List<TextContent> contents = [.. RagMessage(context).Contents.Cast<TextContent>()];
        Assert.Equal(3, contents.Count);
        Assert.Equal(
            ["chunk-missing", "chunk-relative", "chunk-text"],
            contents.Select(content => (string)content.AdditionalProperties!["_rag_id"]!).Order());
        foreach (TextContent content in contents)
        {
            CitationAnnotation citation = Assert.IsType<CitationAnnotation>(Assert.Single(content.Annotations!));
            Assert.Equal("Catalog", citation.Title);
            Assert.Null(citation.Url);
        }

        // The stored text is still on the result; only the citation's Url is withheld.
        Assert.Contains(contents, content => (string?)content.AdditionalProperties!["_rag_source_url"] == "not a url");
        Assert.Contains(contents, content => (string?)content.AdditionalProperties!["_rag_source_url"] == "docs/a");
    }

    [Fact(Timeout = 90_000)]
    [Trait("Category", "integration-rag-hybrid")]
    [FreshDatabase("It creates and waits for vector and search indexes.")]
    public async Task HybridSearchWorksTransparentlyThroughTheContextAdapter()
    {
        await SeedAsync(SourcedChunk("chunk-1", "Widgets ship in blue.", "Catalog", "https://example.test/c"));
        await ProvisionAsync(vector: true, search: true);
        var recorder = new CommandRecorder();
        IMongoCollection<BsonDocument> recorded = await RecordedCollectionAsync(recorder);
        MongoDBRAGProviderOptions options = Options(MongoDBSearchMode.HybridRrf);
        await using MongoDBRAGProvider provider = CreateProvider(options, collection: recorded);
        await RAGSearchHelpers.SearchUntilCountAsync(provider, "widgets", 1, Deadline);

        AIContext context = await InvokeAsync(Adapter(provider), "widgets");

        TextContent content = Assert.IsType<TextContent>(Assert.Single(RagMessage(context).Contents));
        Assert.Equal("chunk-1", content.AdditionalProperties!["_rag_id"]);
        Assert.True((double)content.AdditionalProperties["_rag_score"]! > 0);
        Assert.Equal(
            Assert.IsType<MongoDBRAGResult>(Assert.IsType<CitationAnnotation>(Assert.Single(content.Annotations!)).RawRepresentation).Score,
            content.AdditionalProperties["_rag_score"]);
        BsonDocument rankFusionStage = RAGSearchHelpers.AggregateStages(recorder)[0]["$rankFusion"].AsBsonDocument;
        Assert.True(rankFusionStage.Contains("input"));
    }

    private static void AssertNoRagContext(AIContext context) =>
        Assert.DoesNotContain(
            context.Messages ?? [],
            message => message.AdditionalProperties?.ContainsKey(MongoDBRAGContextProvider.GeneratedTagKey) is true);

    private static ChatMessage RagMessage(AIContext context) =>
        Assert.Single(
            context.Messages!,
            candidate => candidate.AdditionalProperties?.ContainsKey(MongoDBRAGContextProvider.GeneratedTagKey) is true);

    internal static ValueTask<AIContext> InvokeAsync(MongoDBRAGContextProvider contextProvider, string userText) =>
        contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext { Messages = [new ChatMessage(ChatRole.User, userText)] }),
            default);

    internal sealed class StubAgent : AIAgent
    {
        protected override ValueTask<AgentSession> CreateSessionCoreAsync(
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
            AgentSession session,
            JsonSerializerOptions? jsonSerializerOptions,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
            JsonElement serializedSession,
            JsonSerializerOptions? jsonSerializerOptions,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session,
            AgentRunOptions? options,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session,
            AgentRunOptions? options,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}

/// <summary>
/// Context-provider behaviour that never reaches the collection, so it runs over <see cref="LazyCollection"/> (a real
/// collection with no server behind it) with a <see cref="FaultInjector"/> counting calls, and needs no Docker. A call
/// that did reach the server would fail after the server-selection timeout and show in the call count.
/// </summary>
public sealed class MongoDBRAGContextProviderOfflineTests
{
    private const string Aggregate = "AggregateAsync";

    [Fact]
    public async Task EmptyQueryShortCircuitsWithoutSearching()
    {
        var injector = FaultInjector.Over(LazyCollection.Create());
        var embeddings = new RecordingEmbeddingGenerator();
        await using var provider = new MongoDBRAGProvider(
            injector.Collection,
            embeddings,
            3,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn });
        var contextProvider = new MongoDBRAGContextProvider(provider);

        AIContext context = await contextProvider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new MongoDBRAGContextProviderTests.StubAgent(),
                null,
                new AIContext { Messages = [new ChatMessage(ChatRole.User, "   ")] }),
            default);

        Assert.DoesNotContain(
            context.Messages ?? [],
            message => message.AdditionalProperties?.ContainsKey(MongoDBRAGContextProvider.GeneratedTagKey) is true);
        Assert.Null(context.Instructions);
        Assert.Equal(0, injector.CallCount(Aggregate));
        Assert.Empty(injector.Calls);
        Assert.Empty(embeddings.Calls);
    }

    [Fact]
    public async Task EmbeddingFailuresFailOpenToAnEmptyContext()
    {
        var injector = FaultInjector.Over(LazyCollection.Create());
        var embeddings = new RecordingEmbeddingGenerator { FailWith = new InvalidOperationException("embedding service unavailable") };
        await using var provider = new MongoDBRAGProvider(
            injector.Collection,
            embeddings,
            3,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn });
        var contextProvider = new MongoDBRAGContextProvider(provider);

        AIContext context = await MongoDBRAGContextProviderTests.InvokeAsync(contextProvider, "query");

        Assert.DoesNotContain(
            context.Messages ?? [],
            message => message.AdditionalProperties?.ContainsKey(MongoDBRAGContextProvider.GeneratedTagKey) is true);
        Assert.Null(context.Instructions);
        // The failure came before the collection: no call at all reached it.
        Assert.Equal(0, injector.CallCount(Aggregate));
        Assert.Empty(injector.Calls);
    }

    private static (MongoDBRAGProvider Provider, FaultInjector Injector) CreateProvider(
        RecordingEmbeddingGenerator embeddings,
        TimeSpan? retrievalTimeout = null,
        TimeProvider? clock = null)
    {
        var injector = FaultInjector.Over(LazyCollection.Create());
        var provider = new MongoDBRAGProvider(
            injector.Collection,
            embeddings,
            3,
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn, RetrievalTimeout = retrievalTimeout });
        if (clock is not null)
        {
            provider.TimeProvider = clock;
        }

        return (provider, injector);
    }

    private static ValueTask<AIContext> Invoke(MongoDBRAGContextProvider adapter, string text, CancellationToken token) =>
        adapter.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new MongoDBRAGContextProviderTests.StubAgent(),
                null,
                new AIContext { Messages = [new ChatMessage(ChatRole.User, text)] }),
            token);

    [Fact(Timeout = 30_000)]
    public async Task AnEmbedderThatCancelsPropagatesRatherThanFailingOpen()
    {
        (MongoDBRAGProvider provider, FaultInjector injector) =
            CreateProvider(new RecordingEmbeddingGenerator { Cancel = true });
        await using MongoDBRAGProvider _ = provider;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Invoke(new MongoDBRAGContextProvider(provider), "query", default).AsTask());

        Assert.Empty(injector.Calls);
    }

    [Fact(Timeout = 30_000)]
    public async Task APreCancelledTokenPropagatesRatherThanFailingOpen()
    {
        (MongoDBRAGProvider provider, FaultInjector injector) =
            CreateProvider(new RecordingEmbeddingGenerator { Delay = TimeSpan.FromSeconds(5) });
        await using MongoDBRAGProvider _ = provider;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Invoke(new MongoDBRAGContextProvider(provider), "query", cancellation.Token).AsTask());

        Assert.Empty(injector.Calls);
    }

    [Fact(Timeout = 30_000)]
    public async Task TheRetrievalDeadlineElapsingDuringEmbeddingFailsOpenToAnEmptyContext()
    {
        // The embedder's delay and the 30 second deadline share one fake clock; no real server call is in flight (the
        // embedding phase precedes the collection), so the clock may advance.
        var clock = new ObservedClock();
        var embeddings = new RecordingEmbeddingGenerator { Delay = TimeSpan.FromMinutes(5), Clock = clock };
        var timeout = TimeSpan.FromSeconds(30);
        (MongoDBRAGProvider provider, FaultInjector injector) = CreateProvider(embeddings, timeout, clock);
        await using MongoDBRAGProvider _ = provider;

        Task<AIContext> invoke = Invoke(new MongoDBRAGContextProvider(provider), "query", default).AsTask();
        DateTime limit = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!clock.HasTimerDue(TimeSpan.FromMinutes(5)))
        {
            Assert.True(DateTime.UtcNow < limit, "The embedder did not start its delay within 10 s.");
            await Task.Delay(TimeSpan.FromMilliseconds(5));
        }

        clock.Advance(timeout + TimeSpan.FromSeconds(1));

        await HangGuard.WaitAsync(invoke, "the invocation", TimeSpan.FromSeconds(10));
        AIContext context = await invoke;
        Assert.DoesNotContain(
            context.Messages ?? [],
            message => message.AdditionalProperties?.ContainsKey(MongoDBRAGContextProvider.GeneratedTagKey) is true);
        Assert.Null(context.Instructions);
        Assert.Empty(injector.Calls);
    }
}
