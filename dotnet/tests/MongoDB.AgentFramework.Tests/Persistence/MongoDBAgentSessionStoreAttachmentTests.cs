using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.AgentFramework.Tests.Observability;
using MongoDB.Bson;
using MongoDB.Driver;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>Large files in a session are kept outside its document.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
[FreshDatabase("The tests create GridFS collections and indexes.")]
public sealed class MongoDBAgentSessionStoreAttachmentTests : AttachmentTestBase
{
    private const int MiB = 1024 * 1024;

    private static readonly MongoDBSessionIdentity Identity = new("session", "u");
    private static readonly FakeSessionAgent Agent = new();

    // The framework keeps the conversation in the session unless a history provider is set.
    [Fact]
    public async Task AnAgentsSessionWithLargePhotosIsStoredAndCarriesOn()
    {
        var model = new RecordingChatClient("one", "two");
        AIAgent agent = new ChatClientAgent(model);
        MongoDBAgentSessionStore store = Create(inline: MiB);
        AgentSession session = await agent.CreateSessionAsync();
        session.SetMongoDBIdentity(Identity);   // as a loaded session has it
        var photo = new DataContent(DataUri(9 * MiB, seed: 1)) { Name = "wheel.png" };
        var other = new DataContent(DataUri(9 * MiB, seed: 2));
        await agent.RunAsync(new ChatMessage(ChatRole.User, [new TextContent("look"), photo, other]), session);

        // Without attachments it is over the limit, and the error says what to set.
        MongoDBPersistenceException refused = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => Create(store: null).SetAsync(Identity, session, agent));
        Assert.Contains("MongoDBAgentSessionStoreOptions.Attachments", refused.Message, StringComparison.Ordinal);

        MongoDBAgentSessionRecord saved = await store.SetAsync(Identity, session, agent);
        BsonDocument stored = await StoredAsync();
        Assert.InRange(stored.ToBson().Length, 1, 8192);
        Assert.Equal(3, stored["schema_version"].AsInt32);
        Assert.Equal((await FileKeysAsync()).Order(), KeysOf(stored).Order());

        MongoDBAgentSessionRecord loaded = (await store.GetAsync(Identity, agent))!;
        Assert.Equal(saved.Version, loaded.Version);
        Assert.Equal(
            (await agent.SerializeSessionAsync(session)).GetRawText(),
            (await agent.SerializeSessionAsync(loaded.Session)).GetRawText());
        await agent.RunAsync("and now?", loaded.Session);
        DataContent sent = model.Requests[1][0].Contents.OfType<DataContent>().First();
        Assert.Equal(photo.Uri, sent.Uri);
        Assert.Equal("wheel.png", sent.Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASaveReturnsTheSessionWithItsFilesAndReadsNoneBack(bool set)
    {
        AttachmentFaultInjector files = Store();
        MongoDBAgentSessionStore store = Create(files);

        MongoDBAgentSessionRecord record = await (set
            ? store.SetAsync(Identity, Photo(1), Agent)
            : store.CreateAsync(Identity, Photo(1), Agent));

        Assert.Equal(DataUri(100, 1), record.Session.StateBag.GetValue<string>("photo"));
        Assert.StartsWith("1.", record.Version, StringComparison.Ordinal);
        Assert.Empty(files.KeysOf("OpenReadAsync"));
    }

    [Fact]
    public async Task ASessionWithoutLargeFilesIsStoredAsBefore()
    {
        MongoDBAgentSessionStore store = Create(inline: 100);

        await store.CreateAsync(Identity, Photo(1), Agent);

        BsonDocument stored = await StoredAsync();
        Assert.Equal(2, stored["schema_version"].AsInt32);
        Assert.False(stored.Contains("attachments"));
        Assert.False(stored.Contains("content_sha256"));
        Assert.False(await Db.Database.ListCollectionNames().ToListAsync()
            .ContinueWith(static names => names.Result.Contains("agent_attachments.files")));
    }

    // Everything a save returns is what a load gives, whichever branch stored it.
    [Theory]
    [InlineData("version")]
    [InlineData("whatever is stored")]
    [InlineData("framework")]
    public async Task ReplacingASessionDeletesTheFilesOfTheOneItReplaced(string by)
    {
        MongoDBAgentSessionStore store = Create();
        MongoDBAgentSessionRecord first = await store.CreateAsync(Identity, Photo(1), Agent);
        string old = Assert.Single(await FileKeysAsync());

        MongoDBAgentSessionRecord second;
        if (by == "framework")
        {
            AgentSessionStoreKey key = Key();
            AgentSession session = (await store.GetSessionAsync(Agent, key))!;
            session.StateBag.SetValue("photo", DataUri(100, 2));
            await store.SaveSessionAsync(Agent, key, session);
            // A second save of the same session object knows the first as its own.
            await store.SaveSessionAsync(Agent, key, session);
            second = (await store.GetAsync(Identity, Agent))!;
        }
        else
        {
            second = await store.SetAsync(Identity, Photo(2), Agent, by == "version" ? first.Version : null);
        }

        string kept = Assert.Single(await FileKeysAsync());
        Assert.NotEqual(old, kept);
        Assert.Equal([kept], KeysOf(await StoredAsync()).AsEnumerable());
        MongoDBAgentSessionRecord loaded = (await store.GetAsync(Identity, Agent))!;
        Assert.Equal(DataUri(100, 2), loaded.Session.StateBag.GetValue<string>("photo"));
        Assert.Equal((loaded.Version, loaded.CreatedAt, loaded.UpdatedAt), (second.Version, second.CreatedAt, second.UpdatedAt));
        Assert.Equal(first.CreatedAt, second.CreatedAt);
    }

    [Fact]
    public async Task ReplacingAnExpiredSessionDeletesItsFiles()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        MongoDBAgentSessionStore store = Create(clock: () => now);
        await store.CreateAsync(Identity, Photo(1), Agent, expiresAt: now.AddMinutes(1));
        now = now.AddHours(1);

        MongoDBAgentSessionRecord replaced = await store.CreateAsync(Identity, Photo(2), Agent);

        Assert.StartsWith("2.", replaced.Version, StringComparison.Ordinal);
        Assert.Equal(await FileKeysAsync(), KeysOf(await StoredAsync()));
        Assert.Equal(DataUri(100, 2), (await LoadPhotoAsync(store)));
    }

    [Fact]
    public async Task ASessionThatNoLongerHasFilesLosesTheFieldsAndTheFiles()
    {
        MongoDBAgentSessionStore store = Create();
        await store.CreateAsync(Identity, Photo(1), Agent);

        await store.SetAsync(Identity, new TestSession(), Agent);

        BsonDocument stored = await StoredAsync();
        Assert.Equal(2, stored["schema_version"].AsInt32);
        Assert.False(stored.Contains("attachments"));
        Assert.False(stored.Contains("content_sha256"));
        Assert.Empty(await FileKeysAsync());
    }

    // The retry of a save whose reply was lost, and two hosts that store the same.
    [Theory]
    [InlineData("create", true)]
    [InlineData("create", false)]
    [InlineData("set", true)]
    [InlineData("set", false)]
    public async Task ASaveThatFindsItsContentStoredKeepsThoseFilesAndDeletesItsOwn(string by, bool sameSettings)
    {
        MongoDBAgentSessionStore store = Create();
        MongoDBAgentSessionRecord first = await store.CreateAsync(Identity, Photo(1), Agent);
        if (by == "set")
        {
            await store.SetAsync(Identity, Photo(2), Agent, first.Version);
        }

        string stored = Assert.Single(await FileKeysAsync());
        // The hash says it is the same whichever files each of them takes out.
        MongoDBAgentSessionStore again = sameSettings ? store : Create(store: null);

        MongoDBAgentSessionRecord record = by == "set"
            ? await again.SetAsync(Identity, Photo(2), Agent, first.Version)
            : await again.CreateAsync(Identity, Photo(1), Agent);

        Assert.Equal(DataUri(100, by == "set" ? 2 : 1), record.Session.StateBag.GetValue<string>("photo"));
        Assert.Equal([stored], (await FileKeysAsync()).AsEnumerable());
        Assert.Equal([stored], KeysOf(await StoredAsync()).AsEnumerable());
    }

    [Fact]
    public async Task ASaveWithFilesFindsTheSameContentStoredWithout()
    {
        MongoDBAgentSessionRecord first = await Create(store: null).CreateAsync(Identity, Photo(1), Agent);

        MongoDBAgentSessionRecord again = await Create().CreateAsync(Identity, Photo(1), Agent);

        Assert.Equal(first.Version, again.Version);
        Assert.Empty(await FileKeysAsync());
    }

    [Theory]
    [InlineData("create")]
    [InlineData("set")]
    public async Task ASaveThatLosesLeavesTheWinnersFilesAndNoneOfItsOwn(string by)
    {
        MongoDBAgentSessionStore store = Create();
        MongoDBAgentSessionRecord first = await store.CreateAsync(Identity, Photo(1), Agent);
        await store.SetAsync(Identity, Photo(2), Agent);
        string winner = Assert.Single(await FileKeysAsync());

        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() => by == "set"
            ? store.SetAsync(Identity, Photo(3), Agent, first.Version)
            : store.CreateAsync(Identity, Photo(3), Agent));

        Assert.Equal([winner], (await FileKeysAsync()).AsEnumerable());
        Assert.Equal(DataUri(100, 2), await LoadPhotoAsync(store));
    }

    [Theory]
    [InlineData("InsertOneAsync")]
    [InlineData("FindOneAndUpdateAsync")]
    public async Task ASaveWhoseReplyIsLostKeepsItsFiles(string write)
    {
        MongoDBAgentSessionStore store = Create();
        bool set = write == "FindOneAndUpdateAsync";
        // The first findAndModify of a save with files makes the prefix.
        FaultInjector injector = FaultInjector.Over(Collection)
            .FailAfter(write, set ? 2 : 1, new TimeoutException("the reply"));
        if (set)
        {
            await store.CreateAsync(Identity, Photo(1), Agent);
        }

        await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(() => set
            ? Create(collection: injector.Collection).SetAsync(Identity, Photo(2), Agent)
            : Create(collection: injector.Collection).CreateAsync(Identity, Photo(2), Agent));

        // It was stored, so it can be loaded; the clean-up takes what is left of the session it replaced.
        Assert.Equal(DataUri(100, 2), await LoadPhotoAsync(store));
        Assert.Equal(set ? 1 : 0, await store.DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero));
        Assert.Equal(DataUri(100, 2), await LoadPhotoAsync(store));
    }

    // The document is read, then a save replaces it and deletes the files that the reader is about to ask for.
    [Fact]
    public async Task ALoadThatIsOvertakenByASaveReturnsTheNewSessionAndNotANote()
    {
        await Create().CreateAsync(Identity, Photo(1), Agent);
        AttachmentFaultInjector files = Store()
            .OnCall("OpenReadAsync", 1, () => Create().SetAsync(Identity, Photo(2), Agent))
            .OnCall("OpenReadAsync", 2, () => Create().SetAsync(Identity, Photo(3), Agent));

        Assert.Equal(DataUri(100, 3), await LoadPhotoAsync(Create(files)));

        Assert.Equal(3, files.KeysOf("OpenReadAsync").Count);
    }

    // The file is there when it is opened and gone before it is read.
    [Fact]
    public async Task ALoadThatIsOvertakenWhileItReadsAFileReturnsTheNewSession()
    {
        await Create().CreateAsync(Identity, Photo(1), Agent);
        AttachmentFaultInjector files = Store()
            .FailWhileReading(1, new IOException("no more chunks"), () => Create().SetAsync(Identity, Photo(2), Agent));

        Assert.Equal(DataUri(100, 2), await LoadPhotoAsync(Create(files)));
    }

    [Fact]
    public async Task AFileThatCannotBeReadFailsTheLoadAndIsNotReplacedByANote()
    {
        await Create().CreateAsync(Identity, Photo(1), Agent);
        AttachmentFaultInjector files = Store()
            .FailWhileReading(1, new IOException("the blob service"))
            .FailWhileReading(2, new IOException("the blob service"));

        MongoDBRetrievalException failed =
            await Assert.ThrowsAsync<MongoDBRetrievalException>(() => Create(files).GetAsync(Identity, Agent));

        Assert.IsType<IOException>(failed.InnerException);
    }

    // Files are deleted for good, so what says that nothing refers to them must not be undone by a failover.
    [Fact]
    public async Task WritesThatDecideAboutFilesWaitForAMajorityWhateverTheDatabaseIsSetTo()
    {
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        IMongoCollection<BsonDocument> collection = recording.GetDatabase(Db.Name)
            .GetCollection<BsonDocument>(CollectionName).WithWriteConcern(WriteConcern.W1);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        MongoDBAgentSessionStore store = Create(clock: () => now, collection: collection);

        await store.CreateAsync(Identity, Photo(1), Agent, expiresAt: now.AddMinutes(1));
        now = now.AddHours(1);
        await store.CreateAsync(Identity, Photo(2), Agent);
        await store.SetAsync(Identity, Photo(3), Agent);
        await store.DeleteAsync(Identity);

        BsonDocument[] writes = [.. recorder.Documents.Where(static command =>
            command.GetElement(0) is { Name: "insert" or "update" or "findAndModify", Value: var name } && name == CollectionName)];
        Assert.True(writes.Length >= 5, $"Only {writes.Length} writes were sent.");
        Assert.All(writes, static write => Assert.Equal("majority", write["writeConcern"]["w"].ToString()));
    }

    // The TTL index removes the expired session between the read and the swap.
    [Fact]
    public async Task ACreateThatFindsTheExpiredSessionGoneKeepsItsFiles()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await Create(clock: () => now).CreateAsync(Identity, Photo(1), Agent, expiresAt: now.AddMinutes(1));
        now = now.AddHours(1);
        FaultInjector injector = FaultInjector.Over(Collection).OnCall("ReplaceOneAsync", 1, () =>
            Collection.DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("session_id", "session")));

        await Create(clock: () => now, collection: injector.Collection).CreateAsync(Identity, Photo(2), Agent);

        Assert.Equal(DataUri(100, 2), await LoadPhotoAsync(Create(clock: () => now)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASaveCancelledBeforeItsWriteLeavesNoFile(bool duringUpload)
    {
        using var cancellation = new CancellationTokenSource();
        AttachmentFaultInjector files = Store();
        FaultInjector injector = FaultInjector.Over(Collection);
        Task Cancel()
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        }

        _ = duringUpload ? (object)files.OnCall("SaveAsync", 1, Cancel) : injector.OnCall("FindOneAndUpdateAsync", 1, Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create(files, collection: injector.Collection)
            .SetAsync(Identity, Photo(1), Agent, cancellationToken: cancellation.Token));

        Assert.Empty(await FileKeysAsync());
    }

    [Fact]
    public async Task ALoadThatIsOvertakenByADeleteFindsNothing()
    {
        await Create().CreateAsync(Identity, Photo(1), Agent);
        AttachmentFaultInjector files = Store().OnCall("OpenReadAsync", 1, () => Create().DeleteAsync(Identity));

        Assert.Null(await Create(files).GetAsync(Identity, Agent));
    }

    [Fact]
    public async Task AFileThatIsReallyGoneIsReplacedByANote()
    {
        var logger = new RecordingLogger<MongoDBAgentSessionStore>();
        await Create().CreateAsync(Identity, Photo(1), Agent);
        await DeleteFilesAsync();

        Assert.Equal(
            "[A file (image/png) that was attached here is no longer available.]",
            await LoadPhotoAsync(Create(logger: logger)));

        Assert.Single(logger.Entries, static entry => entry.Message.Contains("put a note", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeletingASessionDeletesItsFilesAndNoOthers()
    {
        MongoDBAgentSessionStore store = Create();
        MongoDBAgentSessionRecord first = await store.CreateAsync(Identity, Photo(1), Agent);
        await store.CreateAsync(new("other", "u"), Photo(2), Agent);
        MongoDBAgentSessionRecord second = await store.SetAsync(Identity, Photo(3), Agent);

        // The session of another version keeps its files.
        await Assert.ThrowsAsync<MongoDBConcurrencyException>(() => store.DeleteAsync(Identity, first.Version));
        Assert.Equal(DataUri(100, 3), await LoadPhotoAsync(store));

        Assert.True(await store.DeleteAsync(Identity, second.Version));
        Assert.False(await store.DeleteAsync(Identity));
        Assert.Single(await FileKeysAsync());
        Assert.NotNull(await store.GetAsync(new("other", "u"), Agent));
    }

    [Fact]
    public async Task ADeleteThatCannotDeleteAFileSaysSoAndTheCleanUpFinishesIt()
    {
        await Create().CreateAsync(Identity, Photo(1), Agent);
        MongoDBAgentSessionStore store = Create(Store().FailBefore("DeleteAsync", 1, new IOException("the blob service")));

        MongoDBPersistenceException failed =
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => store.DeleteAsync(Identity));

        Assert.Contains("DeleteUnreferencedAttachmentsAsync", failed.Message, StringComparison.Ordinal);
        Assert.Null(await store.GetAsync(Identity, Agent));
        Assert.Equal(1, await store.DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero));
        Assert.Empty(await FileKeysAsync());
    }

    // The session is stored: that an old file could not be deleted is not the caller's failure.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASaveSucceedsWhenTheOldFilesCannotBeDeleted(bool stalls)
    {
        await Create().CreateAsync(Identity, Photo(1), Agent);
        AttachmentFaultInjector files = Store();
        _ = stalls ? files.Hang("DeleteAsync", 1) : files.FailBefore("DeleteAsync", 1, new IOException("the blob service"));
        var clock = new ObservedClock();
        MongoDBAgentSessionStore store = Create(files);
        store.TimeProvider = clock;

        Task<MongoDBAgentSessionRecord> save = store.SetAsync(Identity, Photo(2), Agent);
        if (stalls)
        {
            await files.WaitUntilReachedAsync("DeleteAsync", 1, save);
            // The save's own deadline must not turn a stored session into a failure either.
            clock.Advance(Deadline);
        }

        Assert.StartsWith("2.", (await save).Version, StringComparison.Ordinal);
        Assert.Equal(DataUri(100, 2), await LoadPhotoAsync(Create()));
    }

    [Fact]
    public async Task ASaveWhoseFileCannotBeStoredChangesNothing()
    {
        await Create().CreateAsync(Identity, Photo(1), Agent);
        MongoDBAgentSessionStore store = Create(Store().FailAfter("SaveAsync", 1, new IOException("the blob service")));

        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => store.SetAsync(Identity, Photo(2), Agent));

        Assert.Single(await FileKeysAsync());
        Assert.Equal(DataUri(100, 1), await LoadPhotoAsync(store));
    }

    [Fact]
    public async Task ReadingFilesNeedsAttachmentsToBeSet()
    {
        await Create().CreateAsync(Identity, Photo(1), Agent);
        MongoDBAgentSessionStore without = Create(store: null);

        MongoDBConfigurationException refused = await Assert.ThrowsAsync<MongoDBConfigurationException>(
            () => without.GetAsync(Identity, Agent));
        Assert.Contains("MongoDBAgentSessionStoreOptions.Attachments", refused.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => without.DeleteUnreferencedAttachmentsAsync());

        // It can still list, replace and delete, and leaves the files to the clean-up.
        Assert.Single((await without.ListAsync("u")).Items);
        MongoDBAgentSessionRecord replaced = await without.SetAsync(Identity, Photo(2), Agent);
        Assert.Equal(DataUri(100, 2), replaced.Session.StateBag.GetValue<string>("photo"));
        Assert.Equal(DataUri(100, 2), await LoadPhotoAsync(without));
        Assert.Equal(1, await Create().DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero));
    }

    // An older build that replaces a session sets its own version and leaves the fields it does not know.
    [Fact]
    public async Task ASessionThatAnOlderBuildReplacedIsReadAsThatBuildStoredIt()
    {
        MongoDBAgentSessionStore store = Create();
        await store.CreateAsync(Identity, Photo(1), Agent);
        await Collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Exists("version"),
            Builders<BsonDocument>.Update.Set("schema_version", 2).Set("session", new BsonDocument("photo", "theirs")));

        Assert.Equal("theirs", await LoadPhotoAsync(store));

        // The next save drops the fields and deletes the file.
        await store.SetAsync(Identity, new TestSession(), Agent);
        Assert.False((await StoredAsync()).Contains("attachments"));
        Assert.Empty(await FileKeysAsync());
    }

    [Fact]
    public async Task OnlyFilesThatNoSessionRefersToAreCleanedUp()
    {
        MongoDBAgentSessionStore store = Create();
        await store.CreateAsync(Identity, Photo(1), Agent);
        await store.CreateAsync(new("expired", "u"), Photo(2), Agent);
        // As the TTL index does it.
        await Collection.DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("session_id", "expired"));

        Assert.Equal(0, await store.DeleteUnreferencedAttachmentsAsync());
        Assert.Equal(1, await store.DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero));

        Assert.Equal(DataUri(100, 1), await LoadPhotoAsync(store));
    }

    [Fact]
    public async Task SetupCoversTheIndexOfReferencesAndTheStore()
    {
        await Create(store: null).EnsureIndexesAsync();
        MongoDBAgentSessionStore store = Create();
        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => store.ValidateIndexesAsync());

        await store.EnsureIndexesAsync();

        await store.ValidateIndexesAsync();
        await Db.Collection("agent_attachments.files").Indexes.DropOneAsync("filename_1_uploadDate_1");
        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => store.ValidateIndexesAsync());
    }

    [Fact]
    public async Task ListingDoesNotDownloadTheListOfFiles()
    {
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        MongoDBAgentSessionStore store = Create(
            collection: recording.GetDatabase(Db.Name).GetCollection<BsonDocument>(CollectionName));
        await store.CreateAsync(Identity, Photo(1), Agent);
        recorder.Clear();

        Assert.Equal("session", Assert.Single((await store.ListAsync("u")).Items).SessionId);

        BsonDocument find = Assert.Single(recorder.Documents, static command => command.GetElement(0).Name == "find");
        Assert.Equal(0, find["projection"]["attachments"].ToInt32());
    }

    [Fact]
    public void TheInlineSizeCannotBeNegative() =>
        Assert.Throws<MongoDBConfigurationException>(() => Create(inline: -1));

    private MongoDBAgentSessionStore Create(
        int inline = 0, Func<DateTimeOffset>? clock = null, IMongoCollection<BsonDocument>? collection = null,
        RecordingLogger<MongoDBAgentSessionStore>? logger = null) =>
        Create(Store(), inline, clock, collection, logger);

    private MongoDBAgentSessionStore Create(
        MongoDBAttachmentStore? store,
        int inline = 0,
        Func<DateTimeOffset>? clock = null,
        IMongoCollection<BsonDocument>? collection = null,
        RecordingLogger<MongoDBAgentSessionStore>? logger = null) =>
        new(
            collection ?? Collection,
            new MongoDBAgentSessionStoreOptions
            {
                ApplicationId = "app",
                AgentId = "agent",
                Attachments = store,
                MaxInlineAttachmentBytes = inline,
                PersistenceTimeout = Deadline,
            },
            clock,
            logger);

    private static AgentSessionStoreKey Key() =>
        new("session", new Dictionary<string, string> { ["isolation"] = "u" });

    private static TestSession Photo(int seed)
    {
        var session = new TestSession();
        session.StateBag.SetValue("photo", DataUri(100, seed));
        return session;
    }

    private static async Task<string?> LoadPhotoAsync(MongoDBAgentSessionStore store) =>
        (await store.GetAsync(Identity, Agent))!.Session.StateBag.GetValue<string>("photo");

    private async Task<BsonDocument> StoredAsync() =>
        await Collection.Find(Builders<BsonDocument>.Filter.Eq("session_id", "session")).SingleAsync();
}
