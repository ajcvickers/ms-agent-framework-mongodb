using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// Memory provider behavior only a real Atlas Local server shows: what a stored document holds, how a repeated write
/// answers, what a vector search scores and returns, and how a stored document the provider cannot read is reported.
/// Added by the coverage pass; the rest of the provider is in <see cref="MongoDBMemoryBehaviorTests"/>.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
public sealed class MongoDBMemoryProviderRealServerTests : MemoryRealServerTestBase
{
    private static readonly MongoDBMemoryScope UserScope = new(userId: "user");

    // ---- What a stored document holds ----

    [Fact]
    public async Task StoreRecordsTheMessageIdAndAuthorNameWhenTheMessageHasThem()
    {
        MongoDBMemoryProvider provider = CreateProvider(scope: UserScope);

        await provider.StoreAsync(
            [new ChatMessage(ChatRole.Assistant, "blue") { MessageId = "msg-1", AuthorName = "alice" }],
            UserScope);

        BsonDocument document = Assert.Single(await AllDocumentsAsync());
        Assert.Equal("msg-1", document["message_id"].AsString);
        Assert.Equal("alice", document["author_name"].AsString);
        Assert.Equal("assistant", document["role"].AsString);
        Assert.Equal("blue", document["content"].AsString);
    }

    [Fact]
    public async Task StoreLeavesOutMessageIdAuthorNameAndExpiryWhenThereAreNone()
    {
        MongoDBMemoryProvider provider = CreateProvider(scope: UserScope);

        await provider.StoreAsync([new ChatMessage(ChatRole.User, "blue")], UserScope);

        BsonDocument document = Assert.Single(await AllDocumentsAsync());
        Assert.False(document.Contains("message_id"));
        Assert.False(document.Contains("author_name"));
        Assert.False(document.Contains("expires_at"));
    }

    [Fact]
    public async Task StoreSetsTheExpiryTheConfiguredRetentionAfterCreation()
    {
        MongoDBMemoryProvider provider = CreateProvider(
            scope: UserScope,
            options: new MongoDBMemoryProviderOptions { Retention = TimeSpan.FromHours(2) });

        await provider.StoreAsync([new ChatMessage(ChatRole.User, "blue")], UserScope);

        BsonDocument document = Assert.Single(await AllDocumentsAsync());
        Assert.Equal(
            TimeSpan.FromHours(2),
            document["expires_at"].ToUniversalTime() - document["created_at"].ToUniversalTime());
    }

    // ---- Repeated writes ----

    [Fact]
    public async Task StoringTheSameMessageIdAgainStoresNothingAndReportsZero()
    {
        MongoDBMemoryProvider provider = CreateProvider(scope: UserScope);
        ChatMessage[] messages = [new(ChatRole.User, "blue") { MessageId = "msg-1" }];

        int first = await provider.StoreAsync(messages, UserScope);
        int second = await provider.StoreAsync(messages, UserScope);

        Assert.Equal(1, first);
        Assert.Equal(0, second);
        Assert.Single(await AllDocumentsAsync());
    }

    [Fact]
    public async Task AMixedBatchOfNewAndAlreadyStoredMessagesReportsOnlyTheNewOnes()
    {
        MongoDBMemoryProvider provider = CreateProvider(scope: UserScope);
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "blue") { MessageId = "msg-1" }], UserScope);

        int stored = await provider.StoreAsync(
            [
                new ChatMessage(ChatRole.User, "blue") { MessageId = "msg-1" },
                new ChatMessage(ChatRole.User, "green") { MessageId = "msg-2" },
            ],
            UserScope);

        Assert.Equal(1, stored);
        Assert.Equal(["blue", "green"], (await AllDocumentsAsync()).Select(d => d["content"].AsString).Order());
    }

    [Fact]
    public async Task TheSameMessageIdInTwoScopesIsTwoMemories()
    {
        MongoDBMemoryProvider provider = CreateProvider(scope: UserScope);
        ChatMessage[] messages = [new(ChatRole.User, "blue") { MessageId = "msg-1" }];

        int one = await provider.StoreAsync(messages, UserScope);
        int other = await provider.StoreAsync(messages, new MongoDBMemoryScope(userId: "someone-else"));

        Assert.Equal(1, one);
        Assert.Equal(1, other);
        Assert.Equal(2, (await AllDocumentsAsync()).Count);
    }

    [Fact]
    public async Task AnAttemptAnotherProviderTookOverAndFinishedLeavesNoRetryStateWhenItIsCancelledLater()
    {
        // Provider A is stuck in its insert; B takes over its attempt, reuses its ids and succeeds, which removes the
        // batch from the shared session state. When A is then cancelled it finds its batch gone and must leave the
        // state alone, not write a failed batch back for a write that B already made.
        var session = new TestSession();
        string[]? stuckIds = null;
        FaultInjector stuckInjector = FaultInjector.Over(Collection);
        stuckInjector.OnCall("InsertManyAsync", 1, async args =>
        {
            stuckIds = args.OfType<IEnumerable<BsonDocument>>().First().Select(d => d["_id"].AsString).ToArray();
            await Task.Delay(Timeout.Infinite, args.OfType<CancellationToken>().Last());
        });
        MongoDBMemoryProvider stuck = CreateProvider(stuckInjector.Collection, scope: UserScope);
        MongoDBMemoryProvider taker = CreateProvider(scope: UserScope);
        using var cancel = new CancellationTokenSource();
        AIContextProvider.InvokedContext Invoked() =>
            new(new StubAgent(), session, [new ChatMessage(ChatRole.User, "remember this")], []);

        try
        {
            Task stuckStore = stuck.InvokedAsync(Invoked(), cancel.Token).AsTask();
            await stuckInjector.WaitUntilReachedAsync("InsertManyAsync", 1, stuckStore);
            await taker.InvokedAsync(Invoked(), default);

            BsonDocument stored = Assert.Single(await AllDocumentsAsync());
            Assert.Equal(stuckIds!.Single(), stored["_id"].AsString);
            Assert.Equal(0, session.StateBag.Count);

            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stuckStore);

            Assert.Equal(0, session.StateBag.Count);
            Assert.Single(await AllDocumentsAsync());
        }
        finally
        {
            // Release the hook that waits on the token for ever, even when an assertion above failed.
            cancel.Cancel();
        }
    }

    // ---- Search results ----

    [FreshDatabase("It creates and waits for a vector search index.")]
    [Fact]
    public async Task SearchReturnsTheStoredMessageWithItsIdentityAndScope()
    {
        await PrepareAsync();
        MongoDBMemoryProvider provider = CreateProvider(scope: UserScope);
        await EnsureQueryableIndexAsync(provider);
        await provider.StoreAsync(
            [new ChatMessage(ChatRole.Assistant, "blue") { MessageId = "msg-1", AuthorName = "alice" }],
            UserScope);

        MongoDBMemorySearchResult result = Assert.Single(await SearchUntilAsync(provider, "blue", UserScope));

        string id = Assert.Single(await AllDocumentsAsync())["_id"].AsString;
        Assert.Equal(id, result.MemoryId);
        Assert.Equal(ChatRole.Assistant, result.Message.Role);
        Assert.Equal("blue", result.Message.Text);
        Assert.Equal("msg-1", result.Message.MessageId);
        Assert.Equal("alice", result.Message.AuthorName);
        Assert.Equal(id, result.Message.AdditionalProperties!["_memory_id"]);
    }

    [FreshDatabase("It creates and waits for a vector search index.")]
    [Fact]
    public async Task SearchScoresTheSameDirectionHighestAndAnOrthogonalOneInTheMiddle()
    {
        await PrepareAsync();
        MongoDBMemoryProvider provider = CreateProvider(scope: UserScope);
        await EnsureQueryableIndexAsync(provider);
        // "blue" embeds as (1,0,0), anything else as (0,1,0).
        await provider.StoreAsync(
            [new ChatMessage(ChatRole.User, "blue"), new ChatMessage(ChatRole.User, "green")],
            UserScope);

        IReadOnlyList<MongoDBMemorySearchResult> results =
            await SearchUntilAsync(provider, "blue", UserScope, expected: 2);

        Assert.Equal(["blue", "green"], results.Select(result => result.Message.Text));
        // Atlas scores cosine similarity as (1 + cos) / 2: identical is 1, orthogonal is 0.5.
        Assert.Equal(1.0, results[0].Score, 3);
        Assert.Equal(0.5, results[1].Score, 3);
    }

    [FreshDatabase("It creates and waits for a vector search index.")]
    [Fact]
    public async Task SearchReturnsNoMoreResultsThanTheLimit()
    {
        await PrepareAsync();
        MongoDBMemoryProvider provider = CreateProvider(scope: UserScope);
        await EnsureQueryableIndexAsync(provider);
        await provider.StoreAsync(
            [
                new ChatMessage(ChatRole.User, "blue one"),
                new ChatMessage(ChatRole.User, "blue two"),
                new ChatMessage(ChatRole.User, "blue three"),
            ],
            UserScope);
        // Wait until all three are searchable, then ask for fewer.
        await SearchUntilAsync(provider, "blue", UserScope, expected: 3);

        IReadOnlyList<MongoDBMemorySearchResult> results =
            await provider.SearchAsync("blue", UserScope, maxResults: 2, exact: true);

        Assert.Equal(2, results.Count);
    }

    [FreshDatabase("It creates and waits for a vector search index.")]
    [Fact]
    public async Task SearchReportsAStoredDocumentWithAnUnsupportedRoleAsAMappingError()
    {
        await PrepareAsync();
        MongoDBMemoryProvider provider = CreateProvider(scope: UserScope);
        await EnsureQueryableIndexAsync(provider);
        // A document some other writer put in the collection: in scope and with a vector, but a role Memory never stores.
        await Collection.InsertOneAsync(new BsonDocument
        {
            { "_id", "foreign" },
            { "role", "tool" },
            { "content", "a tool result" },
            { "created_at", DateTime.UtcNow },
            { "user_id", "user" },
            { "content_embedding", new BsonArray(new float[] { 1, 0, 0 }) },
        });

        // The index catches up asynchronously; until it has, the search returns nothing.
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            try
            {
                await provider.SearchAsync("blue", UserScope, maxResults: 5, exact: true);
            }
            catch (MongoDBMappingException exception)
            {
                Assert.Contains("supported role", exception.Message, StringComparison.Ordinal);
                return;
            }

            Assert.True(DateTime.UtcNow < deadline, "The foreign document was not found by the search within 30 s.");
            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    // ---- Listing ----

    [Fact]
    public async Task ListReportsTheExpiryOfRetainedMemoriesOnly()
    {
        MongoDBMemoryProvider retaining = CreateProvider(
            scope: UserScope,
            options: new MongoDBMemoryProviderOptions { Retention = TimeSpan.FromHours(1) });
        MongoDBMemoryProvider keeping = CreateProvider(scope: UserScope);
        await retaining.StoreAsync([new ChatMessage(ChatRole.User, "kept for an hour")], UserScope);
        await keeping.StoreAsync([new ChatMessage(ChatRole.User, "kept")], UserScope);
        Dictionary<string, string> contentById =
            (await AllDocumentsAsync()).ToDictionary(d => d["_id"].AsString, d => d["content"].AsString);

        MongoDBMemoryMetadataPage page = await keeping.ListAsync(UserScope);

        Assert.Equal(2, page.Items.Count);
        MongoDBMemoryMetadata retained = Assert.Single(page.Items, item => contentById[item.MemoryId] == "kept for an hour");
        MongoDBMemoryMetadata forever = Assert.Single(page.Items, item => contentById[item.MemoryId] == "kept");
        Assert.Equal(TimeSpan.FromHours(1), retained.ExpiresAt - retained.CreatedAt);
        Assert.Null(forever.ExpiresAt);
    }

    // ---- Index creation ----

    [FreshDatabase("It creates a vector search index and waits for it with the default deadline.")]
    [Fact]
    public async Task EnsureWithTheDefaultDeadlineAndPollIntervalWaitsUntilTheIndexIsQueryable()
    {
        await PrepareAsync();
        MongoDBMemoryProvider provider = CreateProvider(scope: UserScope);

        string name = await provider.EnsureVectorSearchIndexAsync(waitUntilReady: true);

        Assert.Equal(IndexName, name);
        BsonDocument index = Assert.Single(await ListRealIndexesAsync());
        Assert.True(index["queryable"].ToBoolean());
    }

    [Fact]
    public async Task EnsureMapsAnAuthorizationFailureOnCreateToAPrivilegeError()
    {
        await PrepareAsync();
        FaultInjector injector = FaultInjector.Over(Collection).FailBefore(
            "SearchIndexes.CreateOneAsync", 1, ServerErrors.CommandFailed(13, "Unauthorized", "not authorized on db"));
        MongoDBMemoryProvider provider = CreateProvider(injector.Collection, scope: UserScope);

        MongoDBIndexPrivilegeException exception =
            await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => provider.EnsureVectorSearchIndexAsync());

        Assert.Contains(IndexName, exception.Message, StringComparison.Ordinal);
        Assert.Empty(await ListRealIndexesAsync());
    }

    [Fact]
    public async Task EnsureMapsAnyOtherCreateFailureToAPersistenceError()
    {
        await PrepareAsync();
        MongoCommandException failure = ServerErrors.CommandFailed(999, "InternalError", "server exploded");
        FaultInjector injector = FaultInjector.Over(Collection).FailBefore("SearchIndexes.CreateOneAsync", 1, failure);
        MongoDBMemoryProvider provider = CreateProvider(injector.Collection, scope: UserScope);

        MongoDBPersistenceException exception =
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => provider.EnsureVectorSearchIndexAsync());

        Assert.Same(failure, exception.InnerException);
    }
}
