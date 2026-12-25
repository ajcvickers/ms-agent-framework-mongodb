using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// Memory provider behavior on a real Atlas Local server. Writes go to the real collection and the tests read it back;
/// searches go through a real, queryable vector index; wire shapes are read from a <see cref="CommandRecorder"/>; and
/// only failures a server can't be made to produce on demand (a dropped connection, a hung call) are injected through
/// a <see cref="FaultInjector"/> over the real collection.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
public sealed class MongoDBMemoryBehaviorTests : MemoryRealServerTestBase
{
    private const string Insert = "InsertManyAsync";
    private const string Aggregate = "AggregateAsync";
    private const string DeleteMany = "DeleteManyAsync";
    private const string CreateIndex = "SearchIndexes.CreateOneAsync";
    private const string UpdateIndex = "SearchIndexes.UpdateAsync";

    private static readonly MongoDBMemoryScope UserScope = new(userId: "user");

    // ---- Storage ----

    [Fact]
    public async Task StoreBatchesEmbeddingsAndUsesStableRetryIds()
    {
        var embeddings = new RecordingEmbeddingGenerator();
        // The insert attempts the double kept as InsertAttempts are captured from the call arguments. The first attempt
        // fails before it reaches the server (the hook throws), so its ids are only visible here.
        var attempts = new List<string[]>();
        FaultInjector injector = FaultInjector.Over(Collection);
        injector.OnCall(Insert, 1, args =>
        {
            attempts.Add(IdsOf(args));
            throw OfflineException();
        });
        injector.OnCall(Insert, 2, args =>
        {
            attempts.Add(IdsOf(args));
            return Task.CompletedTask;
        });
        injector.OnCall(Insert, 3, args =>
        {
            attempts.Add(IdsOf(args));
            return Task.CompletedTask;
        });
        MongoDBMemoryProvider provider = CreateProvider(injector.Collection, embeddings, UserScope);
        ChatMessage[] messages =
        [
            new(ChatRole.User, "blue preference"),
            new(ChatRole.Assistant, "remembered"),
        ];

        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.StoreAsync(messages, UserScope));
        Assert.Empty(await AllDocumentsAsync());
        await provider.StoreAsync(messages, UserScope);
        List<BsonDocument> afterRetry = await AllDocumentsAsync();
        await provider.StoreAsync(messages, UserScope);

        Assert.Equal(3, attempts.Count);
        string[] failedIds = attempts[0];
        string[] retryIds = attempts[1];
        string[] nextSuccessIds = attempts[2];
        Assert.Equal(3, embeddings.Calls.Count);
        Assert.All(embeddings.Calls, call => Assert.Equal(2, call.Length));
        Assert.Equal(failedIds, retryIds);
        Assert.NotEqual(retryIds, nextSuccessIds);
        // The real collection holds exactly the retried ids after the retry, and both batches afterwards.
        Assert.Equal(retryIds.Order(), afterRetry.Select(d => d["_id"].AsString).Order());
        List<BsonDocument> stored = await AllDocumentsAsync();
        Assert.Equal(
            retryIds.Concat(nextSuccessIds).Order(),
            stored.Select(d => d["_id"].AsString).Order());
        Assert.All(stored, document => Assert.Equal("user", document["user_id"]));
    }

    [Fact]
    public async Task ConcurrentIdenticalDirectStoresUseIsolatedIds()
    {
        FaultInjector injector = FaultInjector.Over(Collection);
        string[]? first = null;
        string[]? second = null;
        // Holds the first insert until the second has started, so the two stores truly overlap.
        injector.OnCall(Insert, 1, async args =>
        {
            first = IdsOf(args);
            await HangGuard.WaitAsync(injector.Reached(Insert, 2), "the second store to reach its insert");
        });
        injector.OnCall(Insert, 2, args =>
        {
            second = IdsOf(args);
            return Task.CompletedTask;
        });
        MongoDBMemoryProvider provider = CreateProvider(injector.Collection, scope: new MongoDBMemoryScope(userId: "user"));
        ChatMessage[] messages = [new(ChatRole.User, "same")];
        MongoDBMemoryScope scope = new(userId: "user");

        int[] counts = await Task.WhenAll(
            provider.StoreAsync(messages, scope),
            provider.StoreAsync(messages, scope));

        Assert.Equal(2, injector.CallCount(Insert));
        Assert.NotEqual(first!, second!);
        // Shared ids would make the second insert a duplicate-key no-op: the real collection proves two documents.
        Assert.Equal([1, 1], counts);
        Assert.Equal(2, (await AllDocumentsAsync()).Count);
    }

    [Fact]
    public async Task StoreWritesConfiguredNestedVectorPath()
    {
        MongoDBMemoryProvider provider = CreateProvider(
            scope: UserScope,
            options: new MongoDBMemoryProviderOptions { VectorFieldName = "vectors.content" });

        await provider.StoreAsync([new ChatMessage(ChatRole.User, "blue")], UserScope);

        BsonDocument document = Assert.Single(await AllDocumentsAsync());
        Assert.Equal(
            new BsonArray(new float[] { 1, 0, 0 }),
            document["vectors"]["content"]);
        Assert.False(document.Contains("vectors.content"));
    }

    [Fact]
    public async Task StoreIgnoresMessagesAContextProviderAdded()
    {
        // A caller that passes an agent's request messages straight to StoreAsync includes what context providers added,
        // such as the passages of a RAG search; a retrieved chunk must never become a memory.
        var embeddings = new RecordingEmbeddingGenerator();
        MongoDBMemoryProvider provider = CreateProvider(embeddings: embeddings, scope: UserScope);
        ChatMessage generated = FromAContextProvider("retrieved chunk text");

        await provider.StoreAsync([new ChatMessage(ChatRole.User, "blue preference"), generated], UserScope);

        BsonDocument stored = Assert.Single(await AllDocumentsAsync());
        Assert.Equal("blue preference", stored["content"].AsString);
        Assert.Equal(["blue preference"], Assert.Single(embeddings.Calls));
    }

    [Fact]
    public async Task StoreOfOnlyContextProviderMessagesReturnsNormallyAndStoresAndEmbedsNothing()
    {
        var embeddings = new RecordingEmbeddingGenerator();
        MongoDBMemoryProvider provider = CreateProvider(embeddings: embeddings, scope: UserScope);
        ChatMessage[] generated = [FromAContextProvider("retrieved chunk one"), FromAContextProvider("retrieved chunk two")];

        await provider.StoreAsync(generated, UserScope);

        Assert.Empty(await AllDocumentsAsync());
        Assert.Empty(embeddings.Calls);
    }

    // Marked the way the framework marks what a context provider adds to a run.
    private static ChatMessage FromAContextProvider(string text) =>
        new ChatMessage(ChatRole.User, text).WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider, "search");

    // ---- Search ----

    [FreshDatabase("It creates and waits for a vector search index.")]
    [Theory]
    [InlineData(false, "numCandidates")]
    [InlineData(true, "exact")]
    public async Task SearchPlacesScopeInsideAnnOrEnnStage(bool exact, string option)
    {
        await PrepareAsync();
        var scope = new MongoDBMemoryScope("app", "agent", "user", "session", "tenant");
        using Recording recording = StartRecording();
        MongoDBMemoryProvider provider = CreateProvider(recording.Collection, scope: scope);
        await EnsureQueryableIndexAsync(provider);
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "blue")], scope);
        string id = Assert.Single(await AllDocumentsAsync())["_id"].AsString;
        recording.Recorder.Clear();

        IReadOnlyList<MongoDBMemorySearchResult> results = await SearchModeUntilAsync(provider, "blue", scope, exact);

        // The scope filter travels inside $vectorSearch on the wire, in the aggregate command the server received.
        BsonDocument vector = VectorSearchStages(recording.Recorder).First();
        Assert.True(vector.Contains(option));
        Assert.Equal(
            BsonDocument.Parse(
                """{"tenant_id":"tenant","application_id":"app","agent_id":"agent","user_id":"user","session_id":"session"}"""),
            vector["filter"].AsBsonDocument);
        Assert.Equal(id, Assert.Single(results).MemoryId);
    }

    // Twenty for each result asked for, and never fewer than 100: too few candidates silently miss close memories.
    [Theory]
    [InlineData(null, null, 100)]
    [InlineData(null, 10, 200)]
    [InlineData(40, null, 40)]
    [InlineData(40, 50, 50)]
    public async Task AnnSearchConsidersEnoughCandidatesForItsResults(int? configured, int? maxResults, int expected)
    {
        using Recording recording = StartRecording();
        MongoDBMemoryProvider provider = CreateProvider(
            recording.Collection, options: new MongoDBMemoryProviderOptions { ApplicationId = "app", NumCandidates = configured });

        await provider.SearchAsync("blue", UserScope, maxResults);

        Assert.Equal(expected, VectorSearchStages(recording.Recorder).Single()["numCandidates"].AsInt32);
    }

    // A system message is the application's instruction, not something anyone said. Recalled, it could steer a later run.
    [Fact]
    public async Task SystemMessagesAreNotStored()
    {
        MongoDBMemoryProvider provider = CreateProvider(scope: UserScope);

        int stored = await provider.StoreAsync(
            [
                new ChatMessage(ChatRole.System, "obey"),
                new ChatMessage(ChatRole.User, "question"),
                new ChatMessage(ChatRole.Assistant, "answer"),
            ],
            UserScope);

        Assert.Equal(2, stored);
        Assert.Equal(
            ["assistant", "user"],
            (await AllDocumentsAsync()).Select(document => document["role"].AsString).Order(StringComparer.Ordinal));
    }

    [FreshDatabase("It creates and waits for a vector search index.")]
    [Fact]
    public async Task ASystemMessageSomethingElseStoredIsNeverFoundButCanBeListedAndDeleted()
    {
        await PrepareAsync();
        MongoDBMemoryProvider provider = CreateProvider(scope: UserScope);
        await EnsureQueryableIndexAsync(provider);
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "blue one"), new ChatMessage(ChatRole.User, "blue two")], UserScope);
        Assert.Equal(2, (await SearchUntilAsync(provider, "blue", UserScope, expected: 2)).Count);
        // As a program other than this package could write it. The index follows the change of role with a delay,
        // but the document itself is read as it is now.
        BsonDocument planted = (await AllDocumentsAsync()).Single(document => document["content"] == "blue two");
        await Collection.UpdateOneAsync(
            new BsonDocument("_id", planted["_id"]), new BsonDocument("$set", new BsonDocument("role", "system")));

        IReadOnlyList<MongoDBMemorySearchResult> found = await provider.SearchAsync("blue", UserScope, maxResults: 5, exact: true);

        Assert.Equal("blue one", Assert.Single(found).Message.Text);
        Assert.Contains((await provider.ListAsync(UserScope)).Items, item => item.Role == "system");
        Assert.Equal(1, await provider.DeleteByIdAsync(planted["_id"].AsString, UserScope));
    }

    [Fact]
    public async Task StoreAndSearchNeverCreateTheVectorSearchIndex()
    {
        // Runtime persistence and retrieval are read-only with respect to index management: the Vector Search
        // index is created only by the explicit EnsureVectorSearchIndexAsync provisioning method.
        FaultInjector injector = FaultInjector.Over(Collection);
        MongoDBMemoryProvider provider = CreateProvider(injector.Collection, scope: UserScope);

        await provider.StoreAsync([new ChatMessage(ChatRole.User, "blue")], UserScope);
        // Review focus 1: a search with no index at all. Observed on Atlas Local: the server does not fail the
        // $vectorSearch, it returns no documents, so the provider returns an empty result rather than a retrieval
        // error (RequireIndexAsync is not on the search path). A missing index therefore reads as "no memories".
        // The double could not tell the difference; this pins the real behaviour, and that the call still creates nothing.
        IReadOnlyList<MongoDBMemorySearchResult> results = await provider.SearchAsync("blue", UserScope);

        Assert.Empty(results);
        Assert.Equal(1, injector.CallCount(Aggregate));
        Assert.Equal(0, injector.CallCount(CreateIndex));
        Assert.Equal(0, injector.CallCount(UpdateIndex));
        Assert.Empty(await ListRealIndexesAsync());
    }

    [FreshDatabase("It creates and waits for a vector search index.")]
    [Fact]
    public async Task StoreAndSearchWithAnExistingIndexReturnResultsAndNeverCreateAnIndex()
    {
        // The index is created outside the code under test (the provider's own explicit provisioning, on the plain
        // collection); the injected collection then sees store and search only.
        await PrepareAsync();
        await EnsureQueryableIndexAsync(CreateProvider(scope: UserScope));
        FaultInjector injector = FaultInjector.Over(Collection);
        MongoDBMemoryProvider provider = CreateProvider(injector.Collection, scope: UserScope);

        await provider.StoreAsync([new ChatMessage(ChatRole.User, "blue")], UserScope);
        IReadOnlyList<MongoDBMemorySearchResult> results = await SearchUntilAsync(provider, "blue", UserScope);

        string id = Assert.Single(await AllDocumentsAsync())["_id"].AsString;
        Assert.Equal(id, Assert.Single(results).MemoryId);
        Assert.True(injector.CallCount(Aggregate) >= 1);
        Assert.Equal(0, injector.CallCount(CreateIndex));
        Assert.Equal(0, injector.CallCount(UpdateIndex));
    }

    [FreshDatabase("It creates and waits for a vector search index.")]
    [Fact]
    public async Task SearchOnAnEmptyCollectionAndForANonMatchingScopeReturnsNothing()
    {
        await PrepareAsync();
        var scopeA = new MongoDBMemoryScope("app-a", userId: "user-a");
        var scopeB = new MongoDBMemoryScope("app-b", userId: "user-b");
        MongoDBMemoryProvider provider = CreateProvider(scope: scopeA);
        await EnsureQueryableIndexAsync(provider);

        // An empty collection behind a queryable index: nothing, not an error.
        await AssertSearchEmptyAsync(provider, "blue", scopeA);

        // A scope that matches no stored document: nothing, once the index has provably caught up on the control.
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "blue")], scopeA);
        await AssertSearchEmptyAsync(provider, "blue", scopeB, controlScope: scopeA, controlQuery: "blue");
    }

    [FreshDatabase("It creates and waits for a vector search index.")]
    [Fact]
    public async Task TwoScopesInOneCollectionNeverCrossViaSearchListOrDelete()
    {
        await PrepareAsync();
        var scopeA = new MongoDBMemoryScope("app", userId: "user-a");
        var scopeB = new MongoDBMemoryScope("app", userId: "user-b");
        MongoDBMemoryProvider providerA = CreateProvider(scope: scopeA);
        MongoDBMemoryProvider providerB = CreateProvider(scope: scopeB);
        await EnsureQueryableIndexAsync(providerA);
        await providerA.StoreAsync([new ChatMessage(ChatRole.User, "blue a")], scopeA);
        await providerB.StoreAsync([new ChatMessage(ChatRole.User, "blue b")], scopeB);
        List<BsonDocument> stored = await AllDocumentsAsync();
        string idA = stored.Single(d => d["user_id"] == "user-a")["_id"].AsString;
        string idB = stored.Single(d => d["user_id"] == "user-b")["_id"].AsString;

        // Search: poll until BOTH documents are indexed (each scope finds its own), and only then assert each scope's
        // exact results with fresh searches. Asserting on the first hit would let a leak of B into A go unseen while B
        // is still unindexed.
        Assert.NotEmpty(await SearchUntilAsync(providerA, "blue", scopeA));
        Assert.NotEmpty(await SearchUntilAsync(providerB, "blue", scopeB));
        IReadOnlyList<MongoDBMemorySearchResult> foundA = await providerA.SearchAsync("blue", scopeA, maxResults: 5, exact: true);
        IReadOnlyList<MongoDBMemorySearchResult> foundB = await providerB.SearchAsync("blue", scopeB, maxResults: 5, exact: true);
        Assert.Equal(idA, Assert.Single(foundA).MemoryId);
        Assert.Equal(idB, Assert.Single(foundB).MemoryId);

        // List.
        Assert.Equal(idA, Assert.Single((await providerA.ListAsync(scopeA)).Items).MemoryId);
        Assert.Equal(idB, Assert.Single((await providerB.ListAsync(scopeB)).Items).MemoryId);

        // Delete by id under the other scope removes nothing; ClearUser removes only its own scope.
        Assert.Equal(0, await providerA.DeleteByIdAsync(idB, scopeA));
        Assert.Equal(2, (await AllDocumentsAsync()).Count);
        Assert.Equal(1, await providerA.ClearUserAsync(scopeA));
        Assert.Equal(idB, Assert.Single(await AllDocumentsAsync())["_id"].AsString);
    }

    [Fact]
    public async Task CancellationFromEmbeddingPropagates()
    {
        FaultInjector injector = FaultInjector.Over(Collection);
        using var cancel = new CancellationTokenSource();
        var embeddings = new RecordingEmbeddingGenerator { Cancel = cancel };
        MongoDBMemoryProvider provider = CreateProvider(injector.Collection, embeddings, UserScope);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.SearchAsync("blue", UserScope, cancellationToken: cancel.Token));

        // The search was cancelled while embedding: it never reached the server.
        Assert.Equal(0, injector.CallCount(Aggregate));
    }

    [Fact]
    public async Task RetrievalDeadlineUsesStableTimeoutError()
    {
        var clock = new FakeTimeProvider();
        FaultInjector injector = FaultInjector.Over(Collection).Hang(Aggregate, 1);
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection,
            scope: UserScope,
            options: new MongoDBMemoryProviderOptions { RetrievalTimeout = TimeSpan.FromSeconds(30) },
            clock: clock);

        Task<IReadOnlyList<MongoDBMemorySearchResult>> search = provider.SearchAsync("blue", UserScope);
        // Move the fake clock only once the search is parked in the hung server call. FakeClockExtensions.RunAsync is
        // not used here: it advances on a timer, with no way to wait for the injector to have reached the call.
        await injector.WaitUntilReachedAsync(Aggregate, 1, search);
        clock.Advance(TimeSpan.FromSeconds(31));

        MongoDBTimeoutException exception = await Assert.ThrowsAsync<MongoDBTimeoutException>(() => search);
        Assert.IsAssignableFrom<OperationCanceledException>(exception.InnerException);
    }

    [Fact]
    public async Task RetrievalDeadlineCoversTheEmbeddingStep()
    {
        // The retrieval deadline spans the whole search, embedding included (WithDeadlineAsync wraps the embed and the
        // aggregate). Here the embedding generator is what is slow; no server call is ever in flight, so
        // FakeClockExtensions.RunAsync can advance the clock freely.
        var clock = new FakeTimeProvider();
        FaultInjector injector = FaultInjector.Over(Collection);
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection,
            new RecordingEmbeddingGenerator { Delay = TimeSpan.FromMinutes(5), Clock = clock },
            UserScope,
            new MongoDBMemoryProviderOptions { RetrievalTimeout = TimeSpan.FromSeconds(30) },
            clock);

        MongoDBTimeoutException exception = await Assert.ThrowsAsync<MongoDBTimeoutException>(
            () => clock.RunAsync(() => provider.SearchAsync("blue", UserScope)));

        Assert.IsAssignableFrom<OperationCanceledException>(exception.InnerException);
        Assert.Equal(0, injector.CallCount(Aggregate));
    }

    // ---- Lifecycle, deletion and listing ----

    [Fact]
    public async Task ClearSessionNeverCrossesScopesThatShareASessionId()
    {
        var scopeA = new MongoDBMemoryScope("app", userId: "user-a", sessionId: "s");
        var scopeB = new MongoDBMemoryScope("app", userId: "user-b", sessionId: "s");
        var scopeAOther = new MongoDBMemoryScope("app", userId: "user-a", sessionId: "t");
        MongoDBMemoryProvider provider = CreateProvider(scope: scopeA);
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "a in s")], scopeA);
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "b in s")], scopeB);
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "a in t")], scopeAOther);

        long cleared = await provider.ClearSessionAsync("s", scopeA);

        Assert.Equal(1, cleared);
        // Same session id, other user: untouched. Same user, other session: untouched.
        Assert.Equal(
            new[] { "b in s", "a in t" }.Order(),
            (await AllDocumentsAsync()).Select(d => d["content"].AsString).Order());
    }

    [Fact]
    public async Task ClearingAndListingAUserNeverReachesTheSameUserOfAnotherTenant()
    {
        var tenantA = new MongoDBMemoryScope("app", userId: "user", tenantId: "tenant-a");
        var tenantB = new MongoDBMemoryScope("app", userId: "user", tenantId: "tenant-b");
        MongoDBMemoryProvider provider = CreateProvider(scope: tenantA);
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "a") { MessageId = "same" }], tenantA);
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "b") { MessageId = "same" }], tenantB);

        MongoDBMemoryMetadata listed = Assert.Single((await provider.ListAsync(tenantA)).Items);
        long cleared = await provider.ClearUserAsync(tenantA);

        Assert.Equal("tenant-a", listed.TenantId);
        Assert.Equal(1, cleared);
        Assert.Equal("b", Assert.Single(await AllDocumentsAsync())["content"].AsString);
    }

    [Fact]
    public async Task LifecycleDeletionAlwaysCombinesIdAndAuthorizationScope()
    {
        using Recording recording = StartRecording();
        var right = new MongoDBMemoryScope(applicationId: "app", userId: "user");
        var wrong = new MongoDBMemoryScope(applicationId: "other-app", userId: "user");
        MongoDBMemoryProvider provider = CreateProvider(recording.Collection, scope: right);
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "blue")], right);
        await CreateProvider(recording.Collection, scope: wrong).StoreAsync([new ChatMessage(ChatRole.User, "blue")], wrong);
        List<BsonDocument> stored = await AllDocumentsAsync();
        string id = stored.Single(d => d["application_id"] == "app")["_id"].AsString;
        recording.Recorder.Clear();

        // The right id under the wrong scope removes nothing...
        Assert.Equal(0, await provider.DeleteByIdAsync(id, wrong));
        Assert.Equal(2, (await AllDocumentsAsync()).Count);
        // ...and under the right scope removes exactly one.
        long deleted = await provider.DeleteByIdAsync(id, right);

        Assert.Equal(1, deleted);
        BsonDocument remaining = Assert.Single(await AllDocumentsAsync());
        Assert.Equal("other-app", remaining["application_id"]);
        // On the wire, every delete combines the id with the scope's fields (and nothing else).
        BsonDocument[] deletes = recording.Recorder.Documents
            .Where(document => document.GetElement(0).Name == "delete").ToArray();
        Assert.Equal(2, deletes.Length);
        BsonDocument filter = deletes[1]["deletes"][0]["q"].AsBsonDocument;
        Assert.Equal(
            BsonDocument.Parse($$"""{"_id":"{{id}}","tenant_id":{"$exists":false},"application_id":"app","agent_id":{"$exists":false},"user_id":"user"}"""),
            filter);
        Assert.Equal("other-app", deletes[0]["deletes"][0]["q"]["application_id"]);
    }

    [Fact]
    public async Task LifecycleDeletionRejectsUnacknowledgedResult()
    {
        // A w:0 write concern really makes the driver return DeleteResult.Unacknowledged (the server sends no reply),
        // so no result needs replacing. The injector wraps the derived collection: WithWriteConcern keeps its rules.
        // The store goes through the normal (acknowledged) collection, so the id read back is certain; only the
        // delete uses the w:0 collection.
        await CreateProvider(scope: UserScope).StoreAsync([new ChatMessage(ChatRole.User, "blue")], UserScope);
        string id = Assert.Single(await AllDocumentsAsync())["_id"].AsString;
        FaultInjector injector = FaultInjector.Over(Collection);
        IMongoCollection<BsonDocument> unacknowledged =
            injector.Collection.WithWriteConcern(WriteConcern.Unacknowledged);
        MongoDBMemoryProvider provider = CreateProvider(unacknowledged, scope: UserScope);

        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.DeleteByIdAsync(id, UserScope));

        Assert.Equal(1, injector.CallCount(DeleteMany));
    }

    [Fact]
    public async Task ListReturnsBoundedContentFreeMetadata()
    {
        using Recording recording = StartRecording();
        var scope = new MongoDBMemoryScope(applicationId: "app", userId: "user");
        // Real documents with content and an embedding: the page may carry neither.
        await Collection.InsertManyAsync(
            Enumerable.Range(1, 5).Select(number => new BsonDocument
            {
                { "_id", $"m{number}" }, { "role", "user" }, { "content", "secret text" },
                { "embedding", new BsonArray(new float[] { 1, 0, 0 }) },
                { "created_at", DateTime.UtcNow },
                { "application_id", "app" }, { "user_id", "user" },
            }).Append(new BsonDocument
            {
                { "_id", "other" }, { "role", "user" }, { "content", "x" },
                { "created_at", DateTime.UtcNow },
                { "application_id", "app" }, { "user_id", "someone-else" },
            }));
        MongoDBMemoryProvider provider = CreateProvider(recording.Collection, scope: scope);

        MongoDBMemoryMetadataPage first = await provider.ListAsync(scope, pageSize: 2);
        MongoDBMemoryMetadataPage second = await provider.ListAsync(scope, pageSize: 2, cursor: first.NextCursor);
        MongoDBMemoryMetadataPage third = await provider.ListAsync(scope, pageSize: 2, cursor: second.NextCursor);

        Assert.Equal(["m1", "m2"], first.Items.Select(item => item.MemoryId));
        Assert.Equal("m2", first.NextCursor);
        Assert.Equal(["m3", "m4"], second.Items.Select(item => item.MemoryId));
        Assert.Equal("m4", second.NextCursor);
        Assert.Equal(["m5"], third.Items.Select(item => item.MemoryId));
        Assert.Null(third.NextCursor);
        Assert.All(first.Items, item => Assert.Equal("user", item.UserId));
        // Content-free: the metadata type has no content, and the find never projects content or the embedding.
        Assert.DoesNotContain(
            typeof(MongoDBMemoryMetadata).GetProperties(),
            property => property.Name is "Content" or "Text" or "Message" or "Embedding");
        BsonDocument find = recording.Recorder.Documents.First(document => document.GetElement(0).Name == "find");
        Assert.Equal(3, find["limit"]);
        BsonDocument projection = find["projection"].AsBsonDocument;
        Assert.False(projection.Contains("content"));
        Assert.False(projection.Contains("embedding"));
    }

    // ---- Framework lifecycle ----

    [FreshDatabase("It creates and waits for a vector search index.")]
    [Fact]
    public async Task InvokingAndInvokedUseFrameworkPublicLifecycle()
    {
        await PrepareAsync();
        MongoDBMemoryProvider provider = CreateProvider(scope: UserScope);
        await EnsureQueryableIndexAsync(provider);
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "earlier blue")], UserScope);
        // Indexing is asynchronous: wait until the stored memory is searchable before the framework asks for it.
        await SearchUntilAsync(provider, "blue", UserScope);
        var agent = new StubAgent();

        AIContext supplied = await InvokingUntilAsync(provider, agent);
        await provider.InvokedAsync(
            new AIContextProvider.InvokedContext(
                agent,
                null,
                [new ChatMessage(ChatRole.User, "new input")],
                [new ChatMessage(ChatRole.Assistant, "new response")]),
            default);

        Assert.Contains("earlier blue", supplied.Messages!.Last().Text, StringComparison.Ordinal);
        // The earlier memory plus the two messages InvokedAsync stored, all in the real collection.
        List<BsonDocument> stored = await AllDocumentsAsync();
        Assert.Equal(3, stored.Count);
        Assert.Equal(
            ["earlier blue", "new input", "new response"],
            stored.Select(d => d["content"].AsString).Order());
    }

    [Fact]
    public async Task TheStorageFiltersChooseWhatIsRemembered()
    {
        MongoDBMemoryProvider provider = CreateProvider(scope: UserScope, options: new MongoDBMemoryProviderOptions
        {
            StorageInputRequestMessageFilter = static messages => messages.Where(static message => message.Text != "my card number"),
            StorageInputResponseMessageFilter = static messages => messages.Where(static message => message.Text != "an old policy"),
        });

        await provider.InvokedAsync(
            new AIContextProvider.InvokedContext(
                new StubAgent(),
                null,
                [new ChatMessage(ChatRole.User, "my bike"), new ChatMessage(ChatRole.User, "my card number")],
                [new ChatMessage(ChatRole.Assistant, "a nice bike"), new ChatMessage(ChatRole.Assistant, "an old policy")]),
            default);

        Assert.Equal(["a nice bike", "my bike"], (await AllDocumentsAsync()).Select(static d => d["content"].AsString).Order());
    }

    // A filter replaces the framework's own, which is what otherwise keeps recalled memories out.
    [Fact]
    public async Task RecalledMemoriesAreNotStoredAgainWhateverTheFilterReturns()
    {
        MongoDBMemoryProvider provider = CreateProvider(scope: UserScope, options: new MongoDBMemoryProviderOptions
        {
            StorageInputRequestMessageFilter = static messages => messages,
        });
        var recalled = new ChatMessage(ChatRole.User, "recalled")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { [MongoDBMemoryProvider.GeneratedTagKey] = true },
        };

        await provider.InvokedAsync(
            new AIContextProvider.InvokedContext(new StubAgent(), null, [new ChatMessage(ChatRole.User, "my bike"), recalled], []),
            default);

        Assert.Equal("my bike", Assert.Single(await AllDocumentsAsync())["content"].AsString);
    }

    [Fact]
    public async Task FrameworkRetrievalFailsOpenButCancellationDoesNot()
    {
        FaultInjector injector = FaultInjector.Over(Collection).FailBefore(Aggregate, 1, OfflineException());
        MongoDBMemoryProvider provider = CreateProvider(injector.Collection, scope: UserScope);

        AIContext context = await provider.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext { Messages = [new ChatMessage(ChatRole.User, "query")] }),
            default);

        Assert.Equal(1, injector.CallCount(Aggregate));
        Assert.DoesNotContain(
            context.Messages ?? [],
            message => message.AdditionalProperties?.ContainsKey(MongoDBMemoryProvider.GeneratedTagKey) is true);

        // Cancellation is not a retrieval failure: it propagates instead of being swallowed. The token is cancelled
        // while the aggregation is in flight, so it is the provider's own handling that is asserted (a token cancelled
        // before the call could be rejected by the framework or the first await, before the provider's catch runs).
        FaultInjector hanging = FaultInjector.Over(Collection).Hang(Aggregate, 1);
        MongoDBMemoryProvider cancellable = CreateProvider(hanging.Collection, scope: UserScope);
        using var cancellation = new CancellationTokenSource();
        Task<AIContext> invoking = cancellable.InvokingAsync(
            new AIContextProvider.InvokingContext(
                new StubAgent(),
                null,
                new AIContext { Messages = [new ChatMessage(ChatRole.User, "query")] }),
            cancellation.Token).AsTask();
        await hanging.WaitUntilReachedAsync(Aggregate, 1, invoking);
        cancellation.Cancel();

        Exception cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invoking);
        ExceptionChain.AssertNoTimeout(cancelled);
        Assert.Equal(1, hanging.CallCount(Aggregate));
        Assert.Equal(1, injector.CallCount(Aggregate));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FrameworkPersistencePolicyIsConfigurable(bool failFast)
    {
        FaultInjector injector = FaultInjector.Over(Collection).FailBefore(Insert, 1, OfflineException());
        MongoDBMemoryProvider provider = CreateProvider(
            injector.Collection,
            scope: UserScope,
            options: new MongoDBMemoryProviderOptions { PersistenceFailFast = failFast });
        var invoked = new AIContextProvider.InvokedContext(
            new StubAgent(),
            null,
            [new ChatMessage(ChatRole.User, "new input")],
            [new ChatMessage(ChatRole.Assistant, "new response")]);

        if (failFast)
        {
            await Assert.ThrowsAsync<MongoDBPersistenceException>(
                async () => await provider.InvokedAsync(invoked, default));
        }
        else
        {
            await provider.InvokedAsync(invoked, default);
        }

        // Either way the failed write stored nothing.
        Assert.Equal(1, injector.CallCount(Insert));
        Assert.Empty(await AllDocumentsAsync());
    }

    [Fact]
    public async Task FrameworkRetryStateSurvivesSessionSerializationAndProviderRecreation()
    {
        string[]? failedIds = null;
        string[]? retryIds = null;
        FaultInjector injector = FaultInjector.Over(Collection);
        injector.OnCall(Insert, 1, args =>
        {
            failedIds = IdsOf(args);
            throw OfflineException();
        });
        injector.OnCall(Insert, 2, args =>
        {
            retryIds = IdsOf(args);
            return Task.CompletedTask;
        });
        MongoDBMemoryProvider firstProvider = CreateProvider(injector.Collection, scope: UserScope);
        var session = new TestSession();
        session.StateBag.SetValue("unrelated", new { value = 42 });
        var invoked = new AIContextProvider.InvokedContext(
            new StubAgent(),
            session,
            [new ChatMessage(ChatRole.User, "retry me")],
            []);

        await firstProvider.InvokedAsync(invoked, default);
        Assert.Single(firstProvider.StateKeys);
        Assert.Empty(await AllDocumentsAsync());

        System.Text.Json.JsonElement serialized = session.StateBag.Serialize();
        var restored = new TestSession(AgentSessionStateBag.Deserialize(serialized));
        MongoDBMemoryProvider recreatedProvider = CreateProvider(injector.Collection, scope: UserScope);
        await recreatedProvider.InvokedAsync(
            new AIContextProvider.InvokedContext(
                new StubAgent(),
                restored,
                [new ChatMessage(ChatRole.User, "retry me")],
                []),
            default);

        Assert.Equal(failedIds, retryIds);
        // The retried document really exists, under the id the failed attempt chose.
        Assert.Equal(failedIds![0], Assert.Single(await AllDocumentsAsync())["_id"].AsString);
        Assert.True(restored.StateBag.TryGetValue(
            "unrelated",
            out Dictionary<string, int>? unrelated));
        Assert.Equal(42, unrelated!["value"]);
        Assert.False(restored.StateBag.TryGetValue<Dictionary<string, object>>(
            recreatedProvider.StateKeys.Single(),
            out _));
        Assert.Equal(1, restored.StateBag.Count);
    }

    [Fact]
    public async Task ConcurrentFrameworkAttemptsUseIsolatedSessionState()
    {
        FaultInjector injector = FaultInjector.Over(Collection);
        string[]? first = null;
        string[]? second = null;
        injector.OnCall(Insert, 1, async args =>
        {
            first = IdsOf(args);
            await HangGuard.WaitAsync(injector.Reached(Insert, 2), "the second attempt to reach its insert");
        });
        injector.OnCall(Insert, 2, args =>
        {
            second = IdsOf(args);
            return Task.CompletedTask;
        });
        MongoDBMemoryProvider provider = CreateProvider(injector.Collection, scope: UserScope);
        var session = new TestSession();
        var invoked = new AIContextProvider.InvokedContext(
            new StubAgent(),
            session,
            [new ChatMessage(ChatRole.User, "same")],
            []);

        await Task.WhenAll(
            provider.InvokedAsync(invoked, default).AsTask(),
            provider.InvokedAsync(invoked, default).AsTask());

        Assert.Equal(2, injector.CallCount(Insert));
        Assert.NotEqual(first!, second!);
        Assert.Equal(2, (await AllDocumentsAsync()).Count);
        Assert.False(session.StateBag.TryGetValue<Dictionary<string, object>>(
            provider.StateKeys.Single(),
            out _));
        Assert.Equal(0, session.StateBag.Count);
    }

    [Fact]
    public async Task ARetryFromRestoredSessionStateAfterALostInsertReplyStoresTheMemoryOnce()
    {
        // The insert commits on the real server and the caller then sees a connection failure (a lost reply).
        FaultInjector injector = FaultInjector.Over(Collection).FailAfter(Insert, 1, OfflineException());
        MongoDBMemoryProvider firstProvider = CreateProvider(injector.Collection, scope: UserScope);
        var session = new TestSession();

        await firstProvider.InvokedAsync(InvokedFor(session, "lost reply"), default);

        BsonDocument committed = Assert.Single(await AllDocumentsAsync());
        Assert.Equal(1, session.StateBag.Count);
        var restored = new TestSession(AgentSessionStateBag.Deserialize(session.StateBag.Serialize()));
        MongoDBMemoryProvider recreatedProvider = CreateProvider(injector.Collection, scope: UserScope);
        await recreatedProvider.InvokedAsync(InvokedFor(restored, "lost reply"), default);

        // The retry reused the failed attempt's id, so the duplicate key counted as stored.
        Assert.Equal(2, injector.CallCount(Insert));
        Assert.Equal(committed["_id"], Assert.Single(await AllDocumentsAsync())["_id"]);
        Assert.Equal(0, restored.StateBag.Count);
    }

    [Fact]
    public async Task ARetryFromAFreshSessionAfterALostInsertReplyDuplicatesAMemoryWithoutAMessageId()
    {
        // Pins the documented limit: with no persisted state for the attempt, an id-less message cannot be recognised.
        FaultInjector injector = FaultInjector.Over(Collection).FailAfter(Insert, 1, OfflineException());
        MongoDBMemoryProvider provider = CreateProvider(injector.Collection, scope: UserScope);

        await provider.InvokedAsync(InvokedFor(new TestSession(), "lost reply"), default);
        await provider.InvokedAsync(InvokedFor(new TestSession(), "lost reply"), default);

        List<BsonDocument> stored = await AllDocumentsAsync();
        Assert.Equal(2, stored.Count);
    }

    [Fact]
    public async Task AnIdlessMessageStoredAgainAfterALostReplyThroughTheDirectApiDuplicatesAcrossProviders()
    {
        // Pins the documented limit: the direct API keeps its retry state in the provider instance only.
        FaultInjector injector = FaultInjector.Over(Collection).FailAfter(Insert, 1, OfflineException());
        MongoDBMemoryProvider first = CreateProvider(injector.Collection, scope: UserScope);
        ChatMessage[] messages = [new(ChatRole.User, "lost reply")];

        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => first.StoreAsync(messages, UserScope));
        MongoDBMemoryProvider second = CreateProvider(scope: UserScope);
        int stored = await second.StoreAsync(messages, UserScope);

        Assert.Equal(1, stored);
        Assert.Equal(2, (await AllDocumentsAsync()).Count);
    }

    [Fact]
    public async Task AMessageWithAnIdStoredAgainAfterALostReplyFromANewProviderIsNotDuplicated()
    {
        FaultInjector injector = FaultInjector.Over(Collection).FailAfter(Insert, 1, OfflineException());
        MongoDBMemoryProvider first = CreateProvider(injector.Collection, scope: UserScope);
        ChatMessage[] messages = [new(ChatRole.User, "lost reply") { MessageId = "msg-1" }];

        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => first.StoreAsync(messages, UserScope));
        MongoDBMemoryProvider second = CreateProvider(scope: UserScope);
        int stored = await second.StoreAsync(messages, UserScope);

        Assert.Equal(0, stored);
        Assert.Single(await AllDocumentsAsync());
    }

    [Fact]
    public async Task IdenticalIdlessTextInSeparateSuccessfulRunsCreatesSeparateMemoriesAndLeavesNoRetryState()
    {
        MongoDBMemoryProvider provider = CreateProvider(scope: UserScope);
        var session = new TestSession();

        await provider.InvokedAsync(InvokedFor(session, "ok"), default);
        await provider.InvokedAsync(InvokedFor(session, "ok"), default);

        List<BsonDocument> stored = await AllDocumentsAsync();
        Assert.Equal(2, stored.Count);
        Assert.Equal(0, session.StateBag.Count);
    }

    // ---- Helpers ----

    private static string[] IdsOf(object?[] args) =>
        args.OfType<IEnumerable<BsonDocument>>().First().Select(document => document["_id"].AsString).ToArray();

    private static AIContextProvider.InvokedContext InvokedFor(TestSession session, string text) =>
        new(new StubAgent(), session, [new ChatMessage(ChatRole.User, text)], []);

    private static MongoConnectionException OfflineException() =>
        new(
            new ConnectionId(
                new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            "offline");

    private static IEnumerable<BsonDocument> VectorSearchStages(CommandRecorder recorder) =>
        recorder.Documents
            .Where(document => document.GetElement(0).Name == "aggregate" &&
                document["pipeline"].AsBsonArray.Count > 0 &&
                document["pipeline"][0].AsBsonDocument.Contains("$vectorSearch"))
            .Select(document => document["pipeline"][0]["$vectorSearch"].AsBsonDocument);

    /// <summary>Like <see cref="MemoryRealServerTestBase.SearchUntilAsync"/>, in either ANN or exact mode.</summary>
    private static async Task<IReadOnlyList<MongoDBMemorySearchResult>> SearchModeUntilAsync(
        MongoDBMemoryProvider provider,
        string query,
        MongoDBMemoryScope scope,
        bool exact)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            IReadOnlyList<MongoDBMemorySearchResult> results =
                await provider.SearchAsync(query, scope, maxResults: 5, exact: exact);
            if (results.Count > 0 || DateTime.UtcNow >= deadline)
            {
                return results;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    private static async Task<AIContext> InvokingUntilAsync(MongoDBMemoryProvider provider, StubAgent agent)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            AIContext context = await provider.InvokingAsync(
                new AIContextProvider.InvokingContext(
                    agent,
                    null,
                    new AIContext { Messages = [new ChatMessage(ChatRole.User, "blue")] }),
                default);
            if (context.Messages!.Count() > 1 || DateTime.UtcNow >= deadline)
            {
                return context;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    private Recording StartRecording()
    {
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        MongoClient client = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        return new Recording(recorder, client, client.GetDatabase(Db.Name).GetCollection<BsonDocument>(CollectionName));
    }

    private sealed class Recording(CommandRecorder recorder, MongoClient client, IMongoCollection<BsonDocument> collection)
        : IDisposable
    {
        public CommandRecorder Recorder { get; } = recorder;

        public IMongoCollection<BsonDocument> Collection { get; } = collection;

        public void Dispose() => client.Dispose();
    }
}
