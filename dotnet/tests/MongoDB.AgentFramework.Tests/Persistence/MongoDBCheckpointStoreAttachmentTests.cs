using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>Large files in a workflow's checkpoint are kept outside its document.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
[FreshDatabase("The tests create GridFS collections and indexes.")]
public sealed class MongoDBCheckpointStoreAttachmentTests : AttachmentTestBase
{
    private const int MiB = 1024 * 1024;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The whole way: a hosted workflow is given photos that no single document holds, and another process carries on.
    [Fact]
    public async Task AHostedWorkflowWithLargePhotosIsCheckpointedAndResumed()
    {
        var model = new RecordingChatClient("one", "two");
        MongoDBCheckpointStore store = Create(inline: MiB);
        AIAgent agent = Host(model, store);
        AgentSession session = await agent.CreateSessionAsync(Token);
        var photo = new DataContent(DataUri(9 * MiB, seed: 1));
        var other = new DataContent(DataUri(9 * MiB, seed: 2));
        AssertRan(await agent.RunAsync(
            new ChatMessage(ChatRole.User, [new TextContent("look"), photo, other]), session, cancellationToken: Token));
        JsonElement saved = await agent.SerializeSessionAsync(session, cancellationToken: Token);

        List<BsonDocument> checkpoints = await CheckpointsAsync();
        Assert.Contains(checkpoints, static checkpoint => checkpoint["schema_version"] == 4);
        Assert.All(checkpoints, static checkpoint => Assert.InRange(checkpoint.ToBson().Length, 1, MiB));

        AIAgent again = Host(model, Create(inline: MiB));
        AssertRan(await again.RunAsync(
            "and now?", await again.DeserializeSessionAsync(saved, cancellationToken: Token), cancellationToken: Token));

        Assert.Contains(photo.Uri, model.Requests[1].SelectMany(static message => message.Contents)
            .OfType<DataContent>().Select(static content => content.Uri));
    }

    [Fact]
    public async Task ACheckpointIsReadBackAsItWas()
    {
        AttachmentFaultInjector files = Store();
        MongoDBCheckpointStore store = Create(files);
        JsonElement payload = Element(
            $$"""{"step":3,"ratio":1.50,"a":["{{DataUri(100, 1)}}",{"b/c":"{{DataUri(200, 2)}}"}],"none":null}""");

        CheckpointInfo saved = await store.CreateCheckpointAsync("run", payload);

        BsonDocument stored = Assert.Single(await CheckpointsAsync());
        Assert.Equal(4, stored["schema_version"].AsInt32);
        Assert.Equal((await FileKeysAsync()).Order(), KeysOf(stored).Order());
        Assert.Equal(payload.GetRawText(), (await store.RetrieveCheckpointAsync("run", saved)).GetRawText());
        Assert.Equal([saved], await store.RetrieveIndexAsync("run"));
        // The list of checkpoints read no file.
        Assert.Equal(2, files.KeysOf("OpenReadAsync").Count);
    }

    [Fact]
    public async Task ACheckpointWithoutLargeFilesIsStoredAsBefore()
    {
        await Create(inline: 100).CreateCheckpointAsync("run", Photo(1));

        BsonDocument stored = Assert.Single(await CheckpointsAsync());
        Assert.Equal(3, stored["schema_version"].AsInt32);
        Assert.False(stored.Contains("attachments"));
    }

    [Fact]
    public async Task ACheckpointOverTheLimitSaysWhatToSet()
    {
        MongoDBPersistenceException refused = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            async () => await Create(store: null).CreateCheckpointAsync(
                "run", JsonSerializer.SerializeToElement(new { photo = DataUri(13 * MiB, seed: 1) })));

        Assert.Contains("MongoDBCheckpointStoreOptions.Attachments", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("InsertOneAsync")]
    [InlineData("SaveAsync")]
    public async Task ASaveThatFailsLeavesNeitherCheckpointNorFiles(string failing)
    {
        FaultInjector collection = FaultInjector.Over(Collection);
        AttachmentFaultInjector files = Store();
        _ = failing == "SaveAsync"
            ? (object)files.FailAfter("SaveAsync", 2, new IOException("the blob service"))
            : collection.FailBefore("InsertOneAsync", 1, new TimeoutException("the insert"));
        JsonElement payload = Element($$"""{"a":"{{DataUri(100, 1)}}","b":"{{DataUri(100, 2)}}"}""");

        await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(
            async () => await Create(files, collection: collection.Collection).CreateCheckpointAsync("run", payload));

        Assert.Empty(await CheckpointsAsync());
        Assert.Empty(await FileKeysAsync());
    }

    [Fact]
    public async Task ASaveWhoseOutcomeIsNotKnownKeepsItsFiles()
    {
        await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(
            async () => await Create(collection: LostCommitReply.Wrap(Collection)).CreateCheckpointAsync("run", Photo(1)));

        MongoDBCheckpointStore store = Create();
        CheckpointInfo committed = Assert.Single(await store.RetrieveIndexAsync("run"));
        Assert.Equal(Photo(1).GetRawText(), (await store.RetrieveCheckpointAsync("run", committed)).GetRawText());
    }

    [Fact]
    public async Task ASaveThatRunsAgainAfterItCommittedKeepsItsFiles()
    {
        CheckpointInfo saved =
            await Create(collection: LostCommitReply.Wrap(Collection, runAgain: true)).CreateCheckpointAsync("run", Photo(1));

        MongoDBCheckpointStore store = Create();
        Assert.Equal(saved, Assert.Single(await store.RetrieveIndexAsync("run")));
        Assert.Equal(Photo(1).GetRawText(), (await store.RetrieveCheckpointAsync("run", saved)).GetRawText());
    }

    // A workflow that went on from a state it was never in could do anything.
    [Fact]
    public async Task ACheckpointThatLostAFileIsNotLoaded()
    {
        MongoDBCheckpointStore store = Create();
        CheckpointInfo saved = await store.CreateCheckpointAsync("run", Photo(1));
        await DeleteFilesAsync();

        MongoDBRetrievalException refused = await Assert.ThrowsAsync<MongoDBRetrievalException>(
            async () => await store.RetrieveCheckpointAsync("run", saved));

        Assert.Contains("another checkpoint", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACheckpointDeletedWhileItIsReadIsNotFound()
    {
        CheckpointInfo saved = await Create().CreateCheckpointAsync("run", Photo(1));
        AttachmentFaultInjector files = Store()
            .OnCall("OpenReadAsync", 1, () => Create().DeleteCheckpointsAsync("run"));

        await Assert.ThrowsAsync<KeyNotFoundException>(
            async () => await Create(files).RetrieveCheckpointAsync("run", saved));
    }

    [Fact]
    public async Task ACheckpointDeletedWhileAFileOfItIsReadIsNotFound()
    {
        CheckpointInfo saved = await Create().CreateCheckpointAsync("run", Photo(1));
        AttachmentFaultInjector files = Store()
            .FailWhileReading(1, new IOException("no more chunks"), () => Create().DeleteCheckpointsAsync("run"));

        await Assert.ThrowsAsync<KeyNotFoundException>(
            async () => await Create(files).RetrieveCheckpointAsync("run", saved));
    }

    [Fact]
    public async Task AFileThatCannotBeReadFailsTheLoad()
    {
        CheckpointInfo saved = await Create().CreateCheckpointAsync("run", Photo(1));
        AttachmentFaultInjector files = Store()
            .FailWhileReading(1, new IOException("the blob service"))
            .FailWhileReading(2, new IOException("the blob service"));

        MongoDBRetrievalException failed = await Assert.ThrowsAsync<MongoDBRetrievalException>(
            async () => await Create(files).RetrieveCheckpointAsync("run", saved));

        Assert.IsType<IOException>(failed.InnerException);
    }

    // A checkpoint holds a photo once for each agent that is to see it.
    [Fact]
    public async Task AFileThatIsInACheckpointSeveralTimesIsStoredAndReadOnce()
    {
        AttachmentFaultInjector files = Store();
        MongoDBCheckpointStore store = Create(files);
        string photo = DataUri(100, 1), sameBytes = photo.Replace("image/png", "image/webp");
        JsonElement payload = Element($$"""{"a":"{{photo}}","b":["{{photo}}",{"c":"{{photo}}"}],"d":"{{sameBytes}}"}""");

        CheckpointInfo saved = await store.CreateCheckpointAsync("run", payload);

        Assert.Equal(4, KeysOf(Assert.Single(await CheckpointsAsync())).Length);
        Assert.Equal(2, (await FileKeysAsync()).Length);
        Assert.Equal(payload.GetRawText(), (await store.RetrieveCheckpointAsync("run", saved)).GetRawText());
        Assert.Equal(2, files.KeysOf("OpenReadAsync").Count);
        Assert.Equal(1, await store.DeleteCheckpointsAsync("run"));
        Assert.Equal(2, files.KeysOf("DeleteAsync").Count);
        Assert.Empty(await FileKeysAsync());
    }

    // The driver runs the transaction again, and the files of the first attempt are those of the second.
    [Fact]
    public async Task ATransactionThatIsRunAgainKeepsItsFiles()
    {
        var transient = new MongoException("a transient error");
        transient.AddErrorLabel("TransientTransactionError");
        FaultInjector injector = FaultInjector.Over(Collection).FailAfter("InsertOneAsync", 1, transient);

        CheckpointInfo saved = await Create(collection: injector.Collection).CreateCheckpointAsync("run", Photo(1));

        Assert.Equal(2, injector.CallCount("InsertOneAsync"));
        Assert.Single(await FileKeysAsync());
        Assert.Equal(Photo(1).GetRawText(), (await Create().RetrieveCheckpointAsync("run", saved)).GetRawText());
    }

    [Fact]
    public async Task ReadingFilesNeedsAttachmentsToBeSet()
    {
        CheckpointInfo saved = await Create().CreateCheckpointAsync("run", Photo(1));
        MongoDBCheckpointStore without = Create(store: null);

        await Assert.ThrowsAsync<MongoDBConfigurationException>(
            async () => await without.RetrieveCheckpointAsync("run", saved));
        await Assert.ThrowsAsync<MongoDBConfigurationException>(() => without.DeleteUnreferencedAttachmentsAsync());
        Assert.Equal([saved], await without.RetrieveIndexAsync("run"));
        // Deleting leaves the files to the clean-up.
        Assert.Equal(1, await without.DeleteCheckpointsAsync("run"));
        Assert.Equal(1, await Create().DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero));
    }

    // More than one batch, and some without files.
    [Fact]
    public async Task DeletingASessionsCheckpointsDeletesTheirFilesAndNoOthers()
    {
        MongoDBCheckpointStore store = Create();
        // One at a time: they would all wait for the session's sequence counter.
        for (int i = 0; i < 103; i++)
        {
            await store.CreateCheckpointAsync("run", Photo(i));
        }

        await store.CreateCheckpointAsync("run", Element("""{"step":1}"""));
        CheckpointInfo kept = await store.CreateCheckpointAsync("other", Photo(1));

        Assert.Equal(104, await store.DeleteCheckpointsAsync("run"));

        Assert.Single(await FileKeysAsync());
        Assert.Equal([kept], await store.RetrieveIndexAsync("other"));
        Assert.Equal(Photo(1).GetRawText(), (await store.RetrieveCheckpointAsync("other", kept)).GetRawText());
    }

    [Fact]
    public async Task DeletingAUsersCheckpointsDeletesThatUsersFiles()
    {
        MongoDBCheckpointStore store = Create();
        await store.ForUser("alice").CreateCheckpointAsync("one", Photo(1));
        await store.ForUser("alice").CreateCheckpointAsync("two", Photo(2));
        CheckpointInfo bobs = await store.ForUser("bob").CreateCheckpointAsync("one", Photo(3));

        Assert.Equal(2, await store.ForUser("alice").DeleteAllCheckpointsAsync());

        Assert.Single(await FileKeysAsync());
        Assert.Equal(
            Photo(3).GetRawText(), (await store.ForUser("bob").RetrieveCheckpointAsync("one", bobs)).GetRawText());
    }

    [Fact]
    public async Task ADeleteThatCannotDeleteAFileKeepsTheCheckpointAndCanBeRunAgain()
    {
        await Create().CreateCheckpointAsync("run", Photo(1));
        MongoDBCheckpointStore store = Create(Store().FailBefore("DeleteAsync", 1, new IOException("the blob service")));

        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => store.DeleteCheckpointsAsync("run"));
        Assert.Single(await CheckpointsAsync());

        Assert.Equal(1, await store.DeleteCheckpointsAsync("run"));
        Assert.Empty(await FileKeysAsync());
    }

    // Its documentation says it can remain; then its file must remain too.
    [Fact]
    public async Task ACheckpointSavedDuringADeleteKeepsItsFileIfItRemains()
    {
        await Create().CreateCheckpointAsync("run", Photo(1));
        // Finds: the first batch, then the empty one. The second delete is that of the checkpoints without files.
        FaultInjector injector = FaultInjector.Over(Collection)
            .OnCall("DeleteManyAsync", 2, async () => await Create().CreateCheckpointAsync("run", Photo(2)));

        Assert.Equal(1, await Create(collection: injector.Collection).DeleteCheckpointsAsync("run"));

        MongoDBCheckpointStore store = Create();
        CheckpointInfo remaining = Assert.Single(await store.RetrieveIndexAsync("run"));
        Assert.Equal(Photo(2).GetRawText(), (await store.RetrieveCheckpointAsync("run", remaining)).GetRawText());
    }

    [Fact]
    public async Task ADeleteGetsToItsEndWithASlowStore()
    {
        var clock = new ObservedClock();
        AttachmentFaultInjector files = Store();
        for (int nth = 1; nth <= 3; nth++)
        {
            await Create().CreateCheckpointAsync("run", Photo(nth));
            files.OnCall("DeleteAsync", nth, () =>
            {
                clock.Advance(Deadline - TimeSpan.FromSeconds(1));
                return Task.CompletedTask;
            });
        }

        MongoDBCheckpointStore store = Create(files);
        store.TimeProvider = clock;

        Assert.Equal(3, await store.DeleteCheckpointsAsync("run"));
        Assert.Empty(await FileKeysAsync());
    }

    [Fact]
    public async Task OnlyFilesThatNoCheckpointRefersToAreCleanedUp()
    {
        MongoDBCheckpointStore store = Create();
        CheckpointInfo kept = await store.CreateCheckpointAsync("kept", Photo(1));
        await store.CreateCheckpointAsync("expired", Photo(2));
        // As the TTL index does it.
        await Collection.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("session_id", "expired"));

        Assert.Equal(0, await store.DeleteUnreferencedAttachmentsAsync());
        Assert.Equal(1, await store.DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero));

        Assert.Equal(Photo(1).GetRawText(), (await store.RetrieveCheckpointAsync("kept", kept)).GetRawText());
    }

    // One bucket for everything, as the builder sets it up, and even one collection.
    [Fact]
    public async Task ComponentsThatShareAStoreLeaveEachOthersFilesAlone()
    {
        MongoDBCheckpointStore checkpoints = Create();
        CheckpointInfo saved = await checkpoints.CreateCheckpointAsync("run", Photo(1));
        var sessions = new MongoDBAgentSessionStore(Collection, new MongoDBAgentSessionStoreOptions
        {
            ApplicationId = "app", AgentId = "agent", Attachments = Store(), MaxInlineAttachmentBytes = 0,
        });
        var session = new TestSession();
        session.StateBag.SetValue("photo", DataUri(100, 2));
        await sessions.CreateAsync(new("s", "u"), session, new FakeSessionAgent());
        var history = new MongoDBChatHistoryProvider(Collection, new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = "app", AgentId = "agent", Attachments = Store(), MaxInlineAttachmentBytes = 0,
        });
        await history.SaveMessagesAsync(
            new("s", "u"), [new ChatMessage(ChatRole.User, [new DataContent(DataUri(100, 3))])], Token);

        Assert.Equal(0, await checkpoints.DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero));
        Assert.Equal(0, await sessions.DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero));
        Assert.Equal(0, await history.DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero));

        Assert.Equal(3, (await FileKeysAsync()).Length);
        Assert.Equal(Photo(1).GetRawText(), (await checkpoints.RetrieveCheckpointAsync("run", saved)).GetRawText());
    }

    [Fact]
    public async Task SetupCoversTheIndexOfReferencesAndTheStore()
    {
        await Create(store: null).EnsureIndexesAsync(cancellationToken: Token);
        MongoDBCheckpointStore store = Create();
        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => store.ValidateIndexesAsync(Token));

        await store.EnsureIndexesAsync(cancellationToken: Token);

        await store.ValidateIndexesAsync(Token);
        await Db.Collection("agent_attachments.chunks").Indexes.DropOneAsync("files_id_1_n_1", Token);
        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => store.ValidateIndexesAsync(Token));
    }

    [Fact]
    public void TheInlineSizeCannotBeNegative() =>
        Assert.Throws<MongoDBConfigurationException>(() => Create(inline: -1));

    private MongoDBCheckpointStore Create(int inline = 0, IMongoCollection<BsonDocument>? collection = null) =>
        Create(Store(), inline, collection);

    private MongoDBCheckpointStore Create(
        MongoDBAttachmentStore? store, int inline = 0, IMongoCollection<BsonDocument>? collection = null) =>
        new(
            collection ?? Collection,
            new MongoDBCheckpointStoreOptions
            {
                WorkflowId = "workflow",
                Attachments = store,
                MaxInlineAttachmentBytes = inline,
                PersistenceTimeout = Deadline,
            });

    private static AIAgent Host(IChatClient model, MongoDBCheckpointStore store) =>
        AgentWorkflowBuilder
            .BuildSequential(new ChatClientAgent(model, new ChatClientAgentOptions { Id = "helper", Name = "helper" }))
            .AsAIAgent(
                includeExceptionDetails: true,
                executionEnvironment: InProcessExecution.OffThread.WithCheckpointing(CheckpointManager.CreateJson(store)));

    // A hosted workflow reports a failure in the response; it does not throw.
    private static void AssertRan(AgentResponse response) =>
        Assert.Empty(response.Messages.SelectMany(static message => message.Contents).OfType<ErrorContent>()
            .Select(static error => error.Message));

    private static JsonElement Photo(int seed) => Element($$"""{"photo":"{{DataUri(100, seed)}}"}""");

    private static JsonElement Element(string json)
    {
        using JsonDocument parsed = JsonDocument.Parse(json);
        return parsed.RootElement.Clone();
    }

    private async Task<List<BsonDocument>> CheckpointsAsync() =>
        await Collection.Find(Builders<BsonDocument>.Filter.Eq("_kind", "checkpoint")).ToListAsync();
}
