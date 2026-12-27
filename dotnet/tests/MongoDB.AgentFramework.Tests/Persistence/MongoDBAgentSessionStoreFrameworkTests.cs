using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>
/// The store through Agent Framework's <see cref="AgentSessionStore"/>, with the keys and the order of calls that the
/// framework's hosts use.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
public sealed class MongoDBAgentSessionStoreFrameworkTests : IAsyncLifetime
{
    private const string CollectionName = "sessions";

    private readonly FakeSessionAgent _agent = new();

    private RealDatabase _db = null!;

    public async ValueTask InitializeAsync() =>
        _db = await RealDatabase.ForSharedTestAsync(GetType(), CollectionName, "history");

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    public async Task ASessionIsSavedLoadedAndDeleted()
    {
        AgentSessionStore store = CreateStore();
        AgentSessionStoreKey key = Key("thread-1");

        Assert.Null(await store.GetSessionAsync(_agent, key));
        await store.SaveSessionAsync(_agent, key, SessionWith("hello"));
        AgentSession? first = await store.GetSessionAsync(_agent, key);
        AgentSession? second = await store.GetSessionAsync(_agent, key);
        await store.DeleteSessionAsync(_agent, key);
        await store.DeleteSessionAsync(_agent, key);

        Assert.Equal("hello", ValueOf(first));
        Assert.NotSame(first, second);
        Assert.Null(await store.GetSessionAsync(_agent, key));
    }

    [Fact]
    public async Task TheIsolationKeyIsTheUser()
    {
        MongoDBAgentSessionStore store = CreateStore(allowSessionsWithoutUser: true);

        await store.SaveSessionAsync(_agent, Key("thread-1", "user-a"), SessionWith("a"));
        await store.SaveSessionAsync(_agent, Key("thread-1", "user-b"), SessionWith("b"));
        await store.SaveSessionAsync(_agent, Key("thread-1", isolation: null), SessionWith("nobody"));

        AgentSession? loaded = await store.GetSessionAsync(_agent, Key("thread-1", "user-a"));
        Assert.Equal("a", ValueOf(loaded));
        Assert.Equal(new MongoDBSessionIdentity("thread-1", "user-a"), loaded!.GetMongoDBIdentity());
        Assert.Equal("nobody", ValueOf(await store.GetSessionAsync(_agent, Key("thread-1", isolation: null))));
        Assert.Equal("b", ValueOf((await store.GetAsync(new("thread-1", "user-b"), _agent))!.Session));
        Assert.Equal("thread-1", Assert.Single((await store.ListAsync("user-b")).Items).SessionId);
        Assert.Null(await store.GetSessionAsync(_agent, Key("thread-1", "user-c")));
    }

    [Fact]
    public async Task AKeyWithoutAnAgentIsForTheStoresAgent()
    {
        // The framework's hosts name the agent; code that makes its own key may leave it out.
        AgentSessionStore store = CreateStore(allowSessionsWithoutUser: true);

        await store.SaveSessionAsync(_agent, new AgentSessionStoreKey("thread-1"), SessionWith("hello"));

        Assert.Equal("hello", ValueOf(await store.GetSessionAsync(_agent, Key("thread-1", isolation: null))));
    }

    [Fact]
    public async Task ANewSessionKnowsWhoseItIs()
    {
        AgentSessionStore store = CreateStore();

        AgentSession created = await store.GetOrCreateSessionAsync(_agent, Key("thread-1", "user-a"));

        Assert.Equal(new MongoDBSessionIdentity("thread-1", "user-a"), created.GetMongoDBIdentity());
        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    [Theory]
    [InlineData("user-b", null)]
    [InlineData("user-a", "tenant-b")]
    [InlineData(null, null)]
    public async Task AStoredIdentityOfAnotherUserOrTenantIsReplaced(string? userId, string? tenantId)
    {
        AgentSessionStore store = CreateStore();
        TestSession session = SessionWith("hello");
        session.SetMongoDBIdentity(new("someone-elses-thread", userId, tenantId));
        await store.SaveSessionAsync(_agent, Key("thread-1", "user-a"), session);

        AgentSession? loaded = await store.GetSessionAsync(_agent, Key("thread-1", "user-a"));

        Assert.Equal(new MongoDBSessionIdentity("thread-1", "user-a"), loaded!.GetMongoDBIdentity());
    }

    [Fact]
    public async Task AStoredIdentityThatCannotBeReadIsReplaced()
    {
        AgentSessionStore store = CreateStore();
        TestSession session = SessionWith("hello");
        session.SetMongoDBIdentity(new("thread-1", "user-a"));
        await store.SaveSessionAsync(_agent, Key("thread-1", "user-a"), session);
        await _db.Collection(CollectionName).UpdateOneAsync(
            FilterDefinition<BsonDocument>.Empty,
            Builders<BsonDocument>.Update.Set("session.mongodb_session_identity", "not an identity"));

        AgentSession? loaded = await store.GetSessionAsync(_agent, Key("thread-1", "user-a"));

        Assert.Equal(new MongoDBSessionIdentity("thread-1", "user-a"), loaded!.GetMongoDBIdentity());
    }

    [Fact]
    public async Task ResponsesThatContinueEachOtherShareOneHistory()
    {
        // The OpenAI Responses host loads a session by the id of the previous response and saves it by the id of the
        // new one, so the id a session is stored by changes on every turn.
        AgentSessionStore store = CreateStore();
        var history = new MongoDBChatHistoryProvider(
            _db.Collection("history"),
            new MongoDBChatHistoryProviderOptions { ApplicationId = "app", AgentId = "agent" });
        var chatClient = new RecordingChatClient("reply 1", "reply 2", "reply 3");
        var agent = new ChatClientAgent(chatClient, new ChatClientAgentOptions { ChatHistoryProvider = history });

        await RespondAsync(loadBy: "response-1", saveBy: "response-1", "question 1");
        await RespondAsync(loadBy: "response-1", saveBy: "response-2", "question 2");
        await RespondAsync(loadBy: "response-2", saveBy: "response-3", "question 3");

        Assert.Equal(
            ["question 1", "reply 1", "question 2", "reply 2", "question 3"],
            chatClient.Requests[2].Select(message => message.Text));

        async Task RespondAsync(string loadBy, string saveBy, string question)
        {
            AgentSession session = await store.GetOrCreateSessionAsync(agent, Key(loadBy));
            await agent.RunAsync(question, session);
            await store.SaveSessionAsync(agent, Key(saveBy), session);
        }
    }

    [Fact]
    public async Task ASaveFailsWhenSomeoneElseSavedSinceTheLoad()
    {
        AgentSessionStore store = CreateStore();
        await store.SaveSessionAsync(_agent, Key("thread-1"), SessionWith("start"));
        AgentSession first = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));
        AgentSession second = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));
        SetValue(first, "first");
        SetValue(second, "second");

        await store.SaveSessionAsync(_agent, Key("thread-1"), first);
        await Assert.ThrowsAsync<MongoDBConcurrencyException>(
            async () => await store.SaveSessionAsync(_agent, Key("thread-1"), second));

        Assert.Equal("first", ValueOf(await store.GetSessionAsync(_agent, Key("thread-1"))));
    }

    [Fact]
    public async Task OnlyOneOfTwoNewSessionsWithTheSameIdIsSaved()
    {
        AgentSessionStore store = CreateStore();
        AgentSession first = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));
        AgentSession second = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));
        SetValue(first, "first");
        SetValue(second, "second");

        await store.SaveSessionAsync(_agent, Key("thread-1"), first);
        await Assert.ThrowsAsync<MongoDBConcurrencyException>(
            async () => await store.SaveSessionAsync(_agent, Key("thread-1"), second));

        Assert.Equal("first", ValueOf(await store.GetSessionAsync(_agent, Key("thread-1"))));
    }

    // Two turns can leave equal sessions behind: what was said is in the History. A save that would change nothing is not a
    // conflict.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ASaveThatChangesNothingSucceeds(bool stored, bool expiring)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentSessionStore store = CreateStore(
            clock: () => now, defaultExpiration: expiring ? TimeSpan.FromMinutes(30) : null);
        if (stored)
        {
            await store.SaveSessionAsync(_agent, Key("thread-1"), SessionWith("start"));
        }

        AgentSession first = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));
        AgentSession second = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));
        SetValue(first, "same");
        SetValue(second, "same");

        await store.SaveSessionAsync(_agent, Key("thread-1"), first);
        BsonDocument written = Assert.Single(await _db.DocumentsAsync(CollectionName));
        now += TimeSpan.FromMinutes(1);
        await store.SaveSessionAsync(_agent, Key("thread-1"), second);

        // Nothing was written, so neither the version nor the expiry moved.
        Assert.Equal(written, Assert.Single(await _db.DocumentsAsync(CollectionName)));

        // The second session goes on from what is stored.
        SetValue(second, "second, continued");
        await store.SaveSessionAsync(_agent, Key("thread-1"), second);
        Assert.Equal("second, continued", ValueOf(await store.GetSessionAsync(_agent, Key("thread-1"))));
        SetValue(first, "first, continued");
        await Assert.ThrowsAsync<MongoDBConcurrencyException>(
            async () => await store.SaveSessionAsync(_agent, Key("thread-1"), first));
    }

    [Fact]
    public async Task ASaveEqualToAnExpiredSessionIsNotTakenForStored()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentSessionStore store = CreateStore(clock: () => now, defaultExpiration: TimeSpan.FromMinutes(30));
        await store.SaveSessionAsync(_agent, Key("thread-1"), SessionWith("start"));
        AgentSession first = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));
        AgentSession second = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));
        SetValue(first, "same");
        SetValue(second, "same");
        await store.SaveSessionAsync(_agent, Key("thread-1"), first);

        now += TimeSpan.FromMinutes(31);
        await store.SaveSessionAsync(_agent, Key("thread-1"), second);

        // It expired, so it is stored again and lives another half hour.
        Assert.Equal("same", ValueOf(await store.GetSessionAsync(_agent, Key("thread-1"))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASessionCanBeSavedAgainAndAgain(bool stored)
    {
        AgentSessionStore store = CreateStore();
        if (stored)
        {
            await store.SaveSessionAsync(_agent, Key("thread-1"), SessionWith("start"));
        }

        AgentSession session = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));
        foreach (string value in new[] { "one", "two", "three" })
        {
            SetValue(session, value);
            await store.SaveSessionAsync(_agent, Key("thread-1"), session);
        }

        Assert.Equal("three", ValueOf(await store.GetSessionAsync(_agent, Key("thread-1"))));
    }

    [Fact]
    public async Task TheCheckIsForTheIdTheSessionWasLoadedBy()
    {
        // The OpenAI Responses host saves a conversation's session twice: by the new response's id, then by its own.
        AgentSessionStore store = CreateStore();
        await store.SaveSessionAsync(_agent, Key("conversation"), SessionWith("start"));
        AgentSession first = await store.GetOrCreateSessionAsync(_agent, Key("conversation"));
        AgentSession second = await store.GetOrCreateSessionAsync(_agent, Key("conversation"));
        SetValue(first, "first");
        SetValue(second, "second");

        await store.SaveSessionAsync(_agent, Key("response-1"), first);
        await store.SaveSessionAsync(_agent, Key("conversation"), first);
        await store.SaveSessionAsync(_agent, Key("response-2"), second);
        await Assert.ThrowsAsync<MongoDBConcurrencyException>(
            async () => await store.SaveSessionAsync(_agent, Key("conversation"), second));

        Assert.Equal("first", ValueOf(await store.GetSessionAsync(_agent, Key("conversation"))));
        Assert.Equal("second", ValueOf(await store.GetSessionAsync(_agent, Key("response-2"))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASaveDoesNotBringADeletedSessionBack(bool loaded)
    {
        AgentSessionStore store = CreateStore();
        AgentSession session = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));
        await store.SaveSessionAsync(_agent, Key("thread-1"), session);
        if (loaded)
        {
            session = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));
        }

        await store.DeleteSessionAsync(_agent, Key("thread-1"));

        await Assert.ThrowsAsync<MongoDBConcurrencyException>(
            async () => await store.SaveSessionAsync(_agent, Key("thread-1"), session));
        Assert.Empty(await _db.DocumentsAsync(CollectionName));
    }

    [Fact]
    public async Task ASaveDoesNotReplaceASessionThatWasDeletedAndStartedAgain()
    {
        // The new session's version is the old one's again, so a version alone cannot tell them apart.
        AgentSessionStore store = CreateStore();
        await store.SaveSessionAsync(_agent, Key("thread-1"), SessionWith("old"));
        AgentSession old = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));
        await store.DeleteSessionAsync(_agent, Key("thread-1"));
        await store.SaveSessionAsync(_agent, Key("thread-1"), SessionWith("new"));
        SetValue(old, "old, continued");

        await Assert.ThrowsAsync<MongoDBConcurrencyException>(
            async () => await store.SaveSessionAsync(_agent, Key("thread-1"), old));

        Assert.Equal("new", ValueOf(await store.GetSessionAsync(_agent, Key("thread-1"))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASaveSeesWhatTheStoresOwnMethodsSaved(bool create)
    {
        MongoDBAgentSessionStore store = CreateStore();
        if (!create)
        {
            await store.SaveSessionAsync(_agent, Key("thread-1"), SessionWith("start"));
        }

        AgentSession session = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));
        SetValue(session, "mine");
        await (create
            ? store.CreateAsync(new("thread-1", "user-a"), SessionWith("theirs"), _agent)
            : store.SetAsync(new("thread-1", "user-a"), SessionWith("theirs"), _agent));

        await Assert.ThrowsAsync<MongoDBConcurrencyException>(
            async () => await store.SaveSessionAsync(_agent, Key("thread-1"), session));

        Assert.Equal("theirs", ValueOf(await store.GetSessionAsync(_agent, Key("thread-1"))));
    }

    [Fact]
    public async Task ASessionThatExpiresDuringTheRunIsStillSaved()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentSessionStore store = CreateStore(clock: () => now, defaultExpiration: TimeSpan.FromMinutes(30));
        await store.SaveSessionAsync(_agent, Key("thread-1"), SessionWith("start"));
        AgentSession first = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));
        AgentSession second = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));
        SetValue(first, "first");
        SetValue(second, "second");

        now += TimeSpan.FromMinutes(31);
        await store.SaveSessionAsync(_agent, Key("thread-1"), first);
        await Assert.ThrowsAsync<MongoDBConcurrencyException>(
            async () => await store.SaveSessionAsync(_agent, Key("thread-1"), second));

        Assert.Equal("first", ValueOf(await store.GetSessionAsync(_agent, Key("thread-1"))));
    }

    [Theory]
    [InlineData(true, "FindOneAndUpdateAsync")]
    [InlineData(false, "InsertOneAsync")]
    public async Task ASessionWhoseSaveLostItsReplyCanStillBeSaved(bool stored, string write)
    {
        if (stored)
        {
            await CreateStore().SaveSessionAsync(_agent, Key("thread-1"), SessionWith("start"));
        }

        FaultInjector faults = FaultInjector.Over(_db.Collection(CollectionName))
            .FailAfter(write, 1, new MongoClientException("The reply was lost."));
        AgentSessionStore store = CreateStore(faults.Collection);
        AgentSession session = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));
        SetValue(session, "answered");

        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            async () => await store.SaveSessionAsync(_agent, Key("thread-1"), session));
        SetValue(session, "answered again");
        await store.SaveSessionAsync(_agent, Key("thread-1"), session);
        SetValue(session, "and again");
        await store.SaveSessionAsync(_agent, Key("thread-1"), session);

        Assert.Equal("and again", ValueOf(await store.GetSessionAsync(_agent, Key("thread-1"))));
    }

    [Theory]
    [InlineData(true, "FindOneAndUpdateAsync")]
    [InlineData(false, "InsertOneAsync")]
    public async Task ASessionWhoseSaveFailedCanStillBeSaved(bool stored, string write)
    {
        if (stored)
        {
            await CreateStore().SaveSessionAsync(_agent, Key("thread-1"), SessionWith("start"));
        }

        FaultInjector faults = FaultInjector.Over(_db.Collection(CollectionName))
            .FailBefore(write, 1, new MongoClientException("The request was lost."));
        AgentSessionStore store = CreateStore(faults.Collection);
        AgentSession session = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));

        await Assert.ThrowsAsync<MongoDBPersistenceException>(
            async () => await store.SaveSessionAsync(_agent, Key("thread-1"), session));
        SetValue(session, "answered");
        await store.SaveSessionAsync(_agent, Key("thread-1"), session);

        Assert.Equal("answered", ValueOf(await store.GetSessionAsync(_agent, Key("thread-1"))));
    }

    [Fact]
    public async Task ASessionThatExpiresDuringTheSaveIsStillSaved()
    {
        // Every look at the clock is a minute later, so the session is live at one step of the save and not at the next.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentSessionStore store = CreateStore(
            clock: () => now += TimeSpan.FromMinutes(1), defaultExpiration: TimeSpan.FromSeconds(150));
        await store.SaveSessionAsync(_agent, Key("thread-1"), SessionWith("start"));
        AgentSession session = await store.GetOrCreateSessionAsync(_agent, Key("thread-1"));
        SetValue(session, "answered");

        await store.SaveSessionAsync(_agent, Key("thread-1"), session);

        Assert.Equal("answered", ValueOf(await store.GetSessionAsync(_agent, Key("thread-1"))));
    }

    [Fact]
    public async Task AnApplicationCanReadItsOwnKeys()
    {
        MongoDBAgentSessionStore store = CreateStore(mapSessionKey: static key =>
        {
            string[] parts = key.Partitions!["isolation"].Split('/');
            return new MongoDBSessionIdentity(key.SessionId, userId: parts[1], tenantId: parts[0]);
        });

        AgentSession session = await store.GetOrCreateSessionAsync(_agent, Key("thread-1", "tenant/user"));
        SetValue(session, "hello");
        await store.SaveSessionAsync(_agent, Key("thread-1", "tenant/user"), session);

        MongoDBAgentSessionRecord? record = await store.GetAsync(new("thread-1", "user", "tenant"), _agent);
        Assert.Equal("hello", ValueOf(record!.Session));
        Assert.Equal(new MongoDBSessionIdentity("thread-1", "user", "tenant"), session.GetMongoDBIdentity());
    }

    private static AgentSessionStoreKey Key(string sessionId, string? isolation = "user-a")
    {
        AgentSessionStoreKey key = new AgentSessionStoreKey(sessionId).WithPartition("agentId", "agent");
        return isolation is null ? key : key.WithPartition("isolation", isolation);
    }

    private static TestSession SessionWith(string value)
    {
        var session = new TestSession();
        SetValue(session, value);
        return session;
    }

    private static void SetValue(AgentSession session, string value) => session.StateBag.SetValue("value", value);

    private static string? ValueOf(AgentSession? session) => session?.StateBag.GetValue<string>("value");

    private MongoDBAgentSessionStore CreateStore(
        IMongoCollection<BsonDocument>? collection = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? defaultExpiration = null,
        Func<AgentSessionStoreKey, MongoDBSessionIdentity>? mapSessionKey = null,
        bool allowSessionsWithoutUser = false) =>
        new(
            collection ?? _db.Collection(CollectionName),
            new MongoDBAgentSessionStoreOptions
            {
                ApplicationId = "app",
                AgentId = "agent",
                Retention = defaultExpiration,
                MapSessionKey = mapSessionKey,
                AllowSessionsWithoutUser = allowSessionsWithoutUser,
            },
            clock ?? (static () => DateTimeOffset.UtcNow));
}

/// <summary>Keys the store refuses before its first server call, so these run without Docker.</summary>
public sealed class MongoDBAgentSessionStoreKeyTests
{
    private readonly FakeSessionAgent _agent = new();

    [Theory]
    [InlineData("agentId", "another-agent", "another-agent")] // Its sessions would not be listed with this agent's.
    [InlineData("userId", "secret-user", "userId")] // A partition nobody maps must not be ignored.
    [InlineData("isolation", " secret-user", "whitespace")] // Trimmed, it would be another caller's.
    [InlineData("isolation", "secret-user\t", "whitespace")]
    public async Task AKeyThatCouldMixSessionsUpIsRejected(string partition, string value, string expected)
    {
        AgentSessionStoreKey key = new AgentSessionStoreKey("thread-1").WithPartition(partition, value);

        foreach (MongoDBConfigurationException exception in await RejectionsAsync(CreateStore(), key))
        {
            Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
            Assert.Contains("MapSessionKey", exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("secret", exception.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AKeyWithoutAUserIsRejected()
    {
        AgentSessionStoreKey key = new AgentSessionStoreKey("thread-1").WithPartition("agentId", "agent");

        foreach (MongoDBConfigurationException exception in await RejectionsAsync(CreateStore(), key))
        {
            Assert.Contains("AllowSessionsWithoutUser", exception.Message, StringComparison.Ordinal);
            Assert.Contains("MapSessionKey", exception.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AMappingMustGiveAnIdentity()
    {
        foreach (MongoDBConfigurationException exception in
            await RejectionsAsync(CreateStore(static _ => null!), new AgentSessionStoreKey("thread-1")))
        {
            Assert.Contains("MapSessionKey", exception.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task MissingArgumentsAreRejected()
    {
        MongoDBAgentSessionStore store = CreateStore();
        var key = new AgentSessionStoreKey("thread-1");

        await Assert.ThrowsAsync<ArgumentNullException>("agent", async () => await store.GetSessionAsync(null!, key));
        await Assert.ThrowsAsync<ArgumentNullException>("agent", async () => await store.GetOrCreateSessionAsync(null!, key));
        await Assert.ThrowsAsync<ArgumentNullException>(
            "agent", async () => await store.SaveSessionAsync(null!, key, new TestSession()));
        await Assert.ThrowsAsync<ArgumentNullException>("agent", async () => await store.DeleteSessionAsync(null!, key));
        await Assert.ThrowsAsync<ArgumentNullException>("key", async () => await store.GetSessionAsync(_agent, null!));
        await Assert.ThrowsAsync<ArgumentNullException>("key", async () => await store.GetOrCreateSessionAsync(_agent, null!));
        await Assert.ThrowsAsync<ArgumentNullException>(
            "key", async () => await store.SaveSessionAsync(_agent, null!, new TestSession()));
        await Assert.ThrowsAsync<ArgumentNullException>("key", async () => await store.DeleteSessionAsync(_agent, null!));
        await Assert.ThrowsAsync<ArgumentNullException>(
            "session", async () => await store.SaveSessionAsync(_agent, key, null!));
    }

    private async Task<MongoDBConfigurationException[]> RejectionsAsync(
        MongoDBAgentSessionStore store, AgentSessionStoreKey key) =>
    [
        await Assert.ThrowsAsync<MongoDBConfigurationException>(async () => await store.GetSessionAsync(_agent, key)),
        await Assert.ThrowsAsync<MongoDBConfigurationException>(async () => await store.GetOrCreateSessionAsync(_agent, key)),
        await Assert.ThrowsAsync<MongoDBConfigurationException>(
            async () => await store.SaveSessionAsync(_agent, key, new TestSession())),
        await Assert.ThrowsAsync<MongoDBConfigurationException>(async () => await store.DeleteSessionAsync(_agent, key)),
    ];

    private static MongoDBAgentSessionStore CreateStore(
        Func<AgentSessionStoreKey, MongoDBSessionIdentity>? mapSessionKey = null) =>
        new(
            LazyCollection.Create(),
            new MongoDBAgentSessionStoreOptions
            {
                ApplicationId = "app",
                AgentId = "agent",
                MapSessionKey = mapSessionKey,
            });
}
