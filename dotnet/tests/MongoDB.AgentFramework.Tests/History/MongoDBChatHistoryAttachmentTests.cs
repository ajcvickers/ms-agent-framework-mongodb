using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.GridFS;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>Large files of a message are kept outside its document, in an attachment store.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
[FreshDatabase("The tests create GridFS collections and indexes.")]
public sealed class MongoDBChatHistoryAttachmentTests : HistoryRealServerTestBase
{
    private const string Bucket = "agent_attachments";
    private const int MiB = 1024 * 1024;

    private static readonly MongoDBSessionIdentity Session = new("session", "u");

    [Fact]
    public async Task ALargeFileIsKeptInGridFSAndReadBackAsItWas()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = Provider();
        byte[] photo = Bytes(2 * MiB, seed: 1);
        var message = new ChatMessage(ChatRole.User,
            [new TextContent("The wheel is bent."), new DataContent(photo, "image/png") { Name = "wheel.png" }])
        {
            MessageId = "with-photo",
        };

        await provider.SaveMessagesAsync(Session, [message]);

        BsonDocument stored = Assert.Single(await MessageDocumentsAsync());
        Assert.InRange(stored.ToBson().Length, 1, 4096);
        Assert.Equal(7, stored["schema_version"].AsInt32);
        BsonValue attachment = Assert.Single(stored["attachments"].AsBsonArray);
        Assert.Equal("image/png", attachment["media_type"].AsString);
        Assert.Equal(photo.Length, attachment["size"].ToInt64());
        GridFSFileInfo file = Assert.Single(await FilesAsync());
        Assert.Equal(attachment["key"].AsString, file.Filename);
        Assert.Equal(photo, await Files().DownloadAsBytesByNameAsync(file.Filename));

        ChatMessage loaded = Assert.Single(await Provider().GetMessagesAsync(Session));
        Assert.Equal(Json(message), Json(loaded));
    }

    [Fact]
    public async Task ASmallFileStaysInItsMessage()
    {
        await PrepareAsync();
        var message = new ChatMessage(ChatRole.User, [new DataContent(Bytes(1000, seed: 1), "image/png")]);

        await Provider().SaveMessagesAsync(Session, [message]);

        BsonDocument stored = Assert.Single(await MessageDocumentsAsync());
        Assert.Equal(6, stored["schema_version"].AsInt32);
        Assert.False(stored.Contains("attachments"));
        Assert.Empty(await FilesAsync());
    }

    [Theory]
    [InlineData(100, 1)]
    [InlineData(101, 1)]
    [InlineData(102, 1)]
    [InlineData(99, 0)]
    public async Task OnlyAFileOverTheInlineSizeIsTakenOut(int size, int expected)
    {
        await PrepareAsync();
        MongoDBChatHistoryProviderOptions options = WithAttachments();
        options.MaxInlineAttachmentBytes = 99;

        await CreateProvider(options: options).SaveMessagesAsync(
            Session, [new ChatMessage(ChatRole.User, [new DataContent(Bytes(size, seed: 1), "image/png")])]);

        Assert.Equal(expected, (await FilesAsync()).Count);
    }

    [Fact]
    public async Task AFileInAToolResultIsTakenOutToo()
    {
        await PrepareAsync();
        var message = new ChatMessage(ChatRole.Tool,
            [new FunctionResultContent("call", new DataContent(Bytes(2 * MiB, seed: 2), "application/pdf"))]);

        await Provider().SaveMessagesAsync(Session, [message]);

        Assert.Single(await FilesAsync());
        Assert.InRange(Assert.Single(await MessageDocumentsAsync()).ToBson().Length, 1, 4096);
        Assert.Equal(Json(message), Json(Assert.Single(await Provider().GetMessagesAsync(Session))));
    }

    // The space is allowed in base64, and encoding the bytes again would not put it back.
    [Fact]
    public async Task ADataUriThatWouldNotBeWrittenTheSameWayStaysAsItIs()
    {
        await PrepareAsync();
        MongoDBChatHistoryProviderOptions options = WithAttachments();
        options.MaxInlineAttachmentBytes = 0;
        var message = new ChatMessage(ChatRole.User, "data:text/plain;base64,QUJD REVG");

        await CreateProvider(options: options).SaveMessagesAsync(Session, [message]);

        Assert.Empty(await FilesAsync());
        Assert.Equal(message.Text, Assert.Single(await Provider().GetMessagesAsync(Session)).Text);
    }

    [Fact]
    public async Task FilesUnderNamesThatLookLikePathsAreEachPutBack()
    {
        await PrepareAsync();
        string Uri(int seed) => "data:image/png;base64," + Convert.ToBase64String(Bytes(2 * MiB, seed));
        var message = new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("call", "send", new Dictionary<string, object?>
            {
                ["x/y"] = Uri(1),
                ["x"] = new Dictionary<string, object?> { ["y"] = Uri(2) },
                ["x~1y"] = Uri(3),
            }),
        ]);

        await Provider().SaveMessagesAsync(Session, [message]);

        Assert.Equal(3, (await FilesAsync()).Count);
        Assert.Equal(Json(message), Json(Assert.Single(await Provider().GetMessagesAsync(Session))));
    }

    // Another application's tool can write a "$type" that is not text.
    [Fact]
    public async Task AFileBesideADollarTypeThatIsNotTextIsPutBack()
    {
        await PrepareAsync();
        var message = new ChatMessage(ChatRole.Tool,
        [
            new FunctionResultContent("call", Element("""{"$type":1,"name":"x"}""")),
            new DataContent(Bytes(2 * MiB, seed: 1), "image/png"),
        ]);

        await Provider().SaveMessagesAsync(Session, [message]);

        Assert.Equal(Json(message), Json(Assert.Single(await Provider().GetMessagesAsync(Session))));
    }

    [Fact]
    public async Task AMessageWithARepeatedNameReadsBackAsItWas()
    {
        await PrepareAsync();
        string uri = "data:image/png;base64," + Convert.ToBase64String(Bytes(2 * MiB, seed: 1));
        var message = new ChatMessage(ChatRole.Tool,
            [new FunctionResultContent("call", Element($$"""{"a":"{{uri}}","a":"hello"}"""))]);

        await Provider().SaveMessagesAsync(Session, [message]);

        Assert.Equal(Json(message), Json(Assert.Single(await Provider().GetMessagesAsync(Session))));
    }

    [Fact]
    public async Task SmallFilesThatTogetherDoNotFitOneDocumentAreTakenOutUntilItDoes()
    {
        await PrepareAsync();
        // Each is under the inline size; together they are well over 16 MiB.
        var message = new ChatMessage(ChatRole.User, Enumerable.Range(0, 20)
            .Select(i => (AIContent)new DataContent(Bytes(MiB - 100 - i, seed: i), "image/png"))
            .ToList());

        await Provider().SaveMessagesAsync(Session, [message]);

        Assert.InRange((await FilesAsync()).Count, 1, 19);
        Assert.Equal(Json(message), Json(Assert.Single(await Provider().GetMessagesAsync(Session))));
    }

    [Fact]
    public async Task AFileOverTheDocumentLimitIsStoredAndReadBack()
    {
        await PrepareAsync();
        var message = new ChatMessage(ChatRole.User, [new DataContent(Bytes(20 * MiB, seed: 3), "video/mp4")]);

        await Provider().SaveMessagesAsync(Session, [message]);

        Assert.Equal(Json(message), Json(Assert.Single(await Provider().GetMessagesAsync(Session))));
    }

    [Fact]
    public async Task SavingAMessageAgainStoresNoSecondFile()
    {
        await PrepareAsync();
        ChatMessage message = Photo("once", seed: 1);

        await Provider().SaveMessagesAsync(Session, [message]);
        await Provider().SaveMessagesAsync(Session, [message]);

        Assert.Single(await MessageDocumentsAsync());
        Assert.Single(await FilesAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMessageSavedAgainAfterAttachmentsWereTurnedOnOrOffIsTheSameMessage(bool storeFirst)
    {
        await PrepareAsync();
        ChatMessage message = Photo("once", seed: 1);
        MongoDBChatHistoryProvider with = Provider(), without = CreateProvider();

        await (storeFirst ? with : without).SaveMessagesAsync(Session, [message]);
        await (storeFirst ? without : with).SaveMessagesAsync(Session, [message]);

        Assert.Single(await MessageDocumentsAsync());
        Assert.Equal(storeFirst ? 1 : 0, (await FilesAsync()).Count);
    }

    [Fact]
    public async Task ReadingAStoredFileNeedsAttachmentsToBeSet()
    {
        await PrepareAsync();
        await Provider().SaveMessagesAsync(Session, [Photo("once", seed: 1)]);

        MongoDBConfigurationException refused = await Assert.ThrowsAsync<MongoDBConfigurationException>(
            () => CreateProvider().GetMessagesAsync(Session));

        Assert.Contains("Attachments", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileThatIsGoneIsReplacedByANoteAndTheRestIsRead()
    {
        await PrepareAsync();
        await Provider().SaveMessagesAsync(Session,
        [
            new ChatMessage(ChatRole.User,
                [new TextContent("look"), new DataContent(Bytes(2 * MiB, seed: 1), "image/png")]),
            new ChatMessage(ChatRole.Assistant, "I see it."),
        ]);
        await Files().DeleteAsync(Assert.Single(await FilesAsync()).Id);

        IReadOnlyList<ChatMessage> loaded = await Provider().GetMessagesAsync(Session);

        Assert.Equal(["look", "[A file (image/png) that was attached here is no longer available.]"],
            loaded[0].Contents.Cast<TextContent>().Select(static text => text.Text));
        Assert.Equal("I see it.", loaded[1].Text);
    }

    // The note takes the place of the whole content, and so of any other file in it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGoneFileWithAnotherInTheSameContentIsReplacedByANote(bool bothGone)
    {
        await PrepareAsync();
        string preview = "data:image/png;base64," + Convert.ToBase64String(Bytes(2 * MiB, seed: 2));
        var photo = new DataContent(Bytes(2 * MiB, seed: 1), "image/png") { AdditionalProperties = new() { ["preview"] = preview } };
        await Provider().SaveMessagesAsync(Session, [new ChatMessage(ChatRole.User, [new TextContent("look"), photo])]);
        string gone = Assert.Single(await MessageDocumentsAsync())["attachments"].AsBsonArray
            .Single(static file => file["path"].AsString.EndsWith("/uri", StringComparison.Ordinal))["key"].AsString;
        foreach (GridFSFileInfo file in (await FilesAsync()).Where(file => bothGone || file.Filename == gone))
        {
            await Files().DeleteAsync(file.Id);
        }

        ChatMessage loaded = Assert.Single(await Provider().GetMessagesAsync(Session));

        Assert.Equal(["look", "[A file (image/png) that was attached here is no longer available.]"],
            loaded.Contents.Cast<TextContent>().Select(static text => text.Text));
    }

    // Only an object the framework wrote as data becomes a text; in any other the note takes the string's place.
    [Fact]
    public async Task AGoneFileInSomeOtherObjectIsReplacedWhereItWas()
    {
        await PrepareAsync();
        string uri = "data:image/png;base64," + Convert.ToBase64String(Bytes(2 * MiB, seed: 1));
        await Provider().SaveMessagesAsync(Session,
            [new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call", Element($$"""{"$type":1,"uri":"{{uri}}"}"""))])]);
        await Files().DeleteAsync(Assert.Single(await FilesAsync()).Id);

        ChatMessage loaded = Assert.Single(await Provider().GetMessagesAsync(Session));

        var result = Assert.IsType<JsonElement>(Assert.IsType<FunctionResultContent>(Assert.Single(loaded.Contents)).Result);
        Assert.Equal(1, result.GetProperty("$type").GetInt32());
        Assert.Equal(
            "[A file (image/png) that was attached here is no longer available.]", result.GetProperty("uri").GetString());
    }

    [Fact]
    public async Task ASaveThatWritesNothingLeavesNoFile()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection)
            .FailBefore("InsertManyAsync", 1, new TimeoutException("the insert"));

        await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(
            () => CreateProvider(injector.Collection, WithAttachments())
                .SaveMessagesAsync(Session, [Photo("lost", seed: 1)]));

        Assert.Empty(await MessageDocumentsAsync());
        Assert.Empty(await FilesAsync());
    }

    [Fact]
    public async Task ACancelledSaveLeavesNoFile()
    {
        await PrepareAsync();
        using var cancellation = new CancellationTokenSource();
        var injector = FaultInjector.Over(Collection)
            .OnCallCompleted("InsertManyAsync", 1, () =>
            {
                cancellation.Cancel();
                return Task.CompletedTask;
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateProvider(injector.Collection, WithAttachments())
                .SaveMessagesAsync(Session, [Photo("cancelled", seed: 1)], cancellation.Token));

        Assert.Empty(await MessageDocumentsAsync());
        Assert.Empty(await FilesAsync());
    }

    [Fact]
    public async Task ASaveWhoseOutcomeIsNotKnownKeepsItsFiles()
    {
        await PrepareAsync();

        await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(
            () => CreateProvider(LostCommitReply.Wrap(Collection), WithAttachments())
                .SaveMessagesAsync(Session, [Photo("committed", seed: 1)]));

        // It was committed, so its file must still be there.
        Assert.Single(await MessageDocumentsAsync());
        Assert.Equal(2 * MiB, Assert.IsType<DataContent>(
            Assert.Single(Assert.Single(await Provider().GetMessagesAsync(Session)).Contents)).Data.Length);
    }

    // Then it finds its own message stored, not another save's.
    [Fact]
    public async Task ASaveThatRunsAgainAfterItCommittedKeepsItsFiles()
    {
        await PrepareAsync();

        await CreateProvider(LostCommitReply.Wrap(Collection, runAgain: true), WithAttachments())
            .SaveMessagesAsync(Session, [Photo("committed", seed: 1)]);

        Assert.Single(await MessageDocumentsAsync());
        Assert.Equal(2 * MiB, Assert.IsType<DataContent>(
            Assert.Single(Assert.Single(await Provider().GetMessagesAsync(Session)).Contents)).Data.Length);
    }

    [Fact]
    public async Task ASaveThatFindsItsMessageStoredByAnotherRemovesItsOwnFile()
    {
        await PrepareAsync();
        ChatMessage message = Photo("twice", seed: 1);
        var injector = FaultInjector.Over(Collection)
            .OnCall("FindOneAndUpdateAsync", 2, () => Provider().SaveMessagesAsync(Session, [message]));

        await CreateProvider(injector.Collection, WithAttachments()).SaveMessagesAsync(Session, [message]);

        Assert.Single(await MessageDocumentsAsync());
        Assert.Single(await FilesAsync());
        Assert.Equal(Json(message), Json(Assert.Single(await Provider().GetMessagesAsync(Session))));
    }

    [Fact]
    public async Task ASaveThatFindsOneOfItsMessagesStoredByAnotherRemovesOnlyThatFile()
    {
        await PrepareAsync();
        ChatMessage both = Photo("both", seed: 1);
        var injector = FaultInjector.Over(Collection)
            .OnCall("FindOneAndUpdateAsync", 2, () => Provider().SaveMessagesAsync(Session, [both]));

        await CreateProvider(injector.Collection, WithAttachments()).SaveMessagesAsync(Session, [both, Photo("mine", seed: 2)]);

        string[] named = [.. (await MessageDocumentsAsync())
            .SelectMany(static message => message["attachments"].AsBsonArray).Select(static file => file["key"].AsString)];
        Assert.Equal(2, named.Length);
        Assert.Equal(named.Order(StringComparer.Ordinal), (await FilesAsync()).Select(static file => file.Filename).Order(StringComparer.Ordinal));
    }

    // MongoDB takes only whole characters, and the framework's own serializer replaces half of one in the message.
    [Fact]
    public async Task HalfACharacterInAMessageIdDoesNotFailTheSave()
    {
        await PrepareAsync();
        var message = new ChatMessage(ChatRole.User, "bike \ud83d") { MessageId = "id \ud83d" };

        await Provider().SaveMessagesAsync(Session, [message]);
        await Provider().SaveMessagesAsync(Session, [message]);

        Assert.Equal("bike \ufffd", Assert.Single(await Provider().GetMessagesAsync(Session)).Text);
    }

    [Fact]
    public async Task ClearingASessionDeletesItsFilesAndNoOthers()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = Provider();
        await provider.SaveMessagesAsync(Session, [Photo("a", seed: 1), Photo("b", seed: 2)]);
        await provider.SaveMessagesAsync(new("other", "u"), [Photo("c", seed: 3)]);

        Assert.Equal(2, await provider.ClearMessagesAsync(Session));

        Assert.Single(await FilesAsync());
        Assert.Single(await provider.GetMessagesAsync(new("other", "u")));
    }

    [Fact]
    public async Task ClearingAUserDeletesThatUsersFiles()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = Provider();
        await provider.SaveMessagesAsync(Session, [Photo("a", seed: 1)]);
        await provider.SaveMessagesAsync(new("other", "u"), [Photo("b", seed: 2)]);
        await provider.SaveMessagesAsync(new("session", "v"), [Photo("c", seed: 3)]);

        Assert.Equal(2, await provider.ClearUserMessagesAsync("u"));

        Assert.Single(await FilesAsync());
    }

    [Fact]
    public async Task AClearThatCannotDeleteTheFilesKeepsTheMessagesAndCanBeRunAgain()
    {
        await PrepareAsync();
        await Provider().SaveMessagesAsync(Session, [Photo("a", seed: 1)]);
        using var unreachable = new MongoClient(
            "mongodb://127.0.0.1:1/?directConnection=true&serverSelectionTimeoutMS=500");
        MongoDBChatHistoryProviderOptions cut = Options();
        cut.Attachments = new MongoDBGridFSAttachments(unreachable.GetDatabase(Db.Name));

        await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(
            () => CreateProvider(options: cut).ClearMessagesAsync(Session));
        Assert.Single(await MessageDocumentsAsync());

        await Provider().ClearMessagesAsync(Session);
        Assert.Equal("attachment_prefix", Assert.Single(await AllDocumentsAsync())["_kind"].AsString);
        Assert.Empty(await FilesAsync());
    }

    [Fact]
    public async Task AFileThatCannotBeStoredFailsTheSaveWithNothingWritten()
    {
        await PrepareAsync();
        using var unreachable = new MongoClient(
            "mongodb://127.0.0.1:1/?directConnection=true&serverSelectionTimeoutMS=500");
        MongoDBChatHistoryProviderOptions cut = Options();
        cut.Attachments = new MongoDBGridFSAttachments(unreachable.GetDatabase(Db.Name));

        await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(
            () => CreateProvider(options: cut).SaveMessagesAsync(Session, [Photo("a", seed: 1)]));

        // Neither a message nor a sequence number.
        Assert.Equal("attachment_prefix", Assert.Single(await AllDocumentsAsync())["_kind"].AsString);
    }

    [Fact]
    public async Task UnreferencedFilesAreDeletedOnceTheyAreOldEnough()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = Provider();
        await provider.SaveMessagesAsync(Session, [Photo("kept", seed: 1)]);
        await provider.SaveMessagesAsync(new("gone", "u"), [Photo("expired", seed: 2)]);
        // As the TTL index does it: the message goes, the file stays.
        await Collection.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("session_id", "gone"));

        Assert.Equal(0, await provider.DeleteUnreferencedAttachmentsAsync());
        Assert.Equal(2, (await FilesAsync()).Count);

        Assert.Equal(1, await provider.DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero));
        Assert.Single(await FilesAsync());
        Assert.Single(await provider.GetMessagesAsync(Session));
    }

    [Fact]
    public async Task LookingForReferencesAndForASessionsFilesUsesIndexes()
    {
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        MongoDBChatHistoryProvider provider = CreateProvider(RecordingCollection(recording), WithAttachments());
        await provider.EnsureIndexesAsync();
        await provider.SaveMessagesAsync(new("long", "u"), Enumerable.Range(0, 50)
            .Select(i => new ChatMessage(ChatRole.User, $"m{i}")).ToArray());
        await provider.SaveMessagesAsync(Session, [Photo("a", seed: 1)]);

        recorder.Clear();
        await provider.DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero);
        await provider.ClearMessagesAsync(Session);

        BsonDocument[] lookups = recorder.Documents.Where(static command =>
            command.GetElement(0) is { Name: "find" } &&
            command["filter"].ToJson().Contains("attachments.key", StringComparison.Ordinal)).ToArray();
        // The clean-up's, and the clear's before and inside its transaction.
        Assert.Equal(3, lookups.Length);
        // The session is gone by now: put its message back for the plans to be measured against.
        await provider.SaveMessagesAsync(Session, [Photo("a", seed: 1)]);
        foreach (BsonDocument lookup in lookups)
        {
            var find = new BsonDocument
            {
                { "find", lookup["find"] },
                { "filter", lookup["filter"] },
                { "projection", lookup["projection"] },
            };
            BsonDocument explain = await Db.Database.RunCommandAsync<BsonDocument>(
                new BsonDocument { { "explain", find }, { "verbosity", "executionStats" } });
            string plan = explain["queryPlanner"]["winningPlan"].ToJson();
            Assert.False(plan.Contains("COLLSCAN"), plan);
            Assert.InRange(explain["executionStats"]["totalDocsExamined"].ToInt64(), 0, 1);
        }
    }

    [Fact]
    public async Task TheFilesOfAnotherHistoryCollectionAreNotTouched()
    {
        await PrepareAsync();
        await Provider().SaveMessagesAsync(Session, [Photo("mine", seed: 1)]);
        MongoDBChatHistoryProvider other = CreateProvider(Db.Collection("other_history"), WithAttachments());
        await other.EnsureIndexesAsync();
        await other.SaveMessagesAsync(Session, [Photo("theirs", seed: 2)]);

        Assert.Equal(0, await Provider().DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero));

        Assert.Equal(2, (await FilesAsync()).Count);
    }

    [Fact]
    public async Task TheChunksOfAnUploadThatNeverFinishedAreRemoved()
    {
        await PrepareAsync();
        IMongoCollection<BsonDocument> chunks = Db.Database.GetCollection<BsonDocument>(Bucket + ".chunks");
        await Provider().SaveMessagesAsync(Session, [Photo("kept", seed: 1)]);
        long whole = await chunks.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty);
        await chunks.InsertOneAsync(new BsonDocument
        {
            { "files_id", ObjectId.GenerateNewId(DateTime.UtcNow.AddDays(-2)) },
            { "n", 0 },
            { "data", new BsonBinaryData(new byte[] { 1 }) },
        });

        await Provider().DeleteUnreferencedAttachmentsAsync();

        Assert.Equal(whole, await chunks.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
    }

    // It may be a save that is in progress, in this collection or in another that shares the store.
    [Fact]
    public async Task TheChunksOfARecentUploadAreKeptHoweverShortTheAge()
    {
        await PrepareAsync();
        IMongoCollection<BsonDocument> chunks = Db.Database.GetCollection<BsonDocument>(Bucket + ".chunks");
        await chunks.InsertOneAsync(new BsonDocument
        {
            { "files_id", ObjectId.GenerateNewId(DateTime.UtcNow.AddHours(-1)) },
            { "n", 0 },
            { "data", new BsonBinaryData(new byte[] { 1 }) },
        });

        await Provider().DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero);

        Assert.Equal(1, await chunks.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
    }

    // The files go with the collection that holds them, whatever it is called.
    [Fact]
    public async Task ARenamedCollectionKeepsItsFilesAndANewOneOfItsNameLeavesThemAlone()
    {
        await PrepareAsync();
        await Provider().SaveMessagesAsync(Session, [Photo("kept", seed: 1)]);
        await Db.Database.RenameCollectionAsync(CollectionName, "history_before");
        MongoDBChatHistoryProvider replacement = Provider();
        await replacement.EnsureIndexesAsync();
        await replacement.SaveMessagesAsync(Session, [Photo("new", seed: 2)]);

        Assert.Equal(0, await replacement.DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero));
        MongoDBChatHistoryProvider renamed = CreateProvider(Db.Collection("history_before"), WithAttachments());
        Assert.Equal(0, await renamed.DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero));

        Assert.Equal(2, (await FilesAsync()).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearingASessionDeletesTheFilesOfAMessageSavedMeanwhile(bool runsAgain)
    {
        await PrepareAsync();
        await Provider().SaveMessagesAsync(Session, [Photo("before", seed: 1)]);
        // The second find looks for batches to delete, after the files of the session were listed.
        var injector = FaultInjector.Over(Collection)
            .OnCall("FindAsync", 2, () => Provider().SaveMessagesAsync(Session, [Photo("meanwhile", seed: 2)]));

        // The driver can run the last part again after it was committed. Then it finds nothing, and so counts nothing.
        IMongoCollection<BsonDocument> collection =
            runsAgain ? LostCommitReply.Wrap(injector.Collection, runAgain: true) : injector.Collection;
        long deleted = await CreateProvider(collection, WithAttachments()).ClearMessagesAsync(Session);

        Assert.Equal(runsAgain ? 0 : 2, deleted);
        Assert.Empty(await MessageDocumentsAsync());
        Assert.Empty(await FilesAsync());
    }

    [Fact]
    public async Task UnreferencedFilesAreFoundHoweverManyThereAre()
    {
        await PrepareAsync();
        MongoDBChatHistoryProviderOptions options = WithAttachments();
        options.MaxInlineAttachmentBytes = 0;
        // Each save writes 1,001 files one by one, which can take longer than the default minute on a busy machine.
        options.PersistenceTimeout = TimeSpan.FromMinutes(5);
        MongoDBChatHistoryProvider provider = CreateProvider(options: options);
        ChatMessage Many(int count) => new(ChatRole.User, Enumerable.Range(0, count)
            .Select(i => (AIContent)new DataContent(BitConverter.GetBytes(i), "image/png"))
            .ToList());
        await provider.SaveMessagesAsync(Session, [Many(1001)]);
        await provider.SaveMessagesAsync(new("gone", "u"), [Many(1001)]);
        await Collection.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("session_id", "gone"));

        Assert.Equal(1001, await provider.DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero));
        Assert.Equal(1001, (await FilesAsync()).Count);
    }

    [Fact]
    public async Task DeletingUnreferencedFilesNeedsAttachmentsToBeSet()
    {
        await PrepareAsync();

        await Assert.ThrowsAsync<MongoDBConfigurationException>(
            () => CreateProvider().DeleteUnreferencedAttachmentsAsync());
    }

    [Fact]
    public async Task SetupAddsAnIndexForTheReferencesOnlyWithAttachments()
    {
        await PrepareAsync();
        Assert.DoesNotContain("history_attachment_key", await IndexNamesAsync());

        await Provider().EnsureIndexesAsync();

        Assert.Contains("history_attachment_key", await IndexNamesAsync());
        await Provider().ValidateIndexesAsync();
    }

    // So that an application whose identity may not create indexes can still store its first file.
    [Fact]
    public async Task SetupPreparesGridFSAndValidationChecksIt()
    {
        await PrepareAsync();
        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => Provider().ValidateIndexesAsync());

        await Provider().EnsureIndexesAsync();

        await Provider().ValidateIndexesAsync();
        Assert.Contains("filename_1_uploadDate_1", await IndexNamesAsync(Bucket + ".files"));
        Assert.Contains("files_id_1_n_1", await IndexNamesAsync(Bucket + ".chunks"));
        await Db.Database.GetCollection<BsonDocument>(Bucket + ".chunks").Indexes.DropOneAsync("files_id_1_n_1");
        await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => Provider().ValidateIndexesAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutAttachmentsARunWithAFileTooLargeToKeepFailsBeforeTheModelIsCalled(bool streaming)
    {
        await PrepareAsync();
        var model = new RecordingChatClient("ok");
        (AIAgent agent, AgentSession session) = await AgentAsync(model, CreateProvider());
        var message = new ChatMessage(ChatRole.User, [new DataContent(Bytes(13 * MiB, seed: 1), "image/png")]);

        MongoDBAgentFrameworkException refused = await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(
            () => RunAsync(agent, session, message, streaming));

        Assert.Contains("Attachments", refused.Message, StringComparison.Ordinal);
        Assert.Empty(model.Requests);
        Assert.Empty(await AllDocumentsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutAttachmentsAFileInAToolResultOfTheRequestCountsToo(bool list)
    {
        await PrepareAsync();
        var model = new RecordingChatClient("ok");
        (AIAgent agent, AgentSession session) = await AgentAsync(model, CreateProvider());
        var photo = new DataContent(Bytes(13 * MiB, seed: 1), "image/png");
        var message = new ChatMessage(ChatRole.Tool,
            [new FunctionResultContent("call", list ? new List<AIContent> { photo } : photo)]);

        await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(() => agent.RunAsync(message, session));

        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task WithAttachmentsThatRunIsStored()
    {
        await PrepareAsync();
        var model = new RecordingChatClient("ok");
        (AIAgent agent, AgentSession session) = await AgentAsync(model, Provider());
        var message = new ChatMessage(ChatRole.User, [new DataContent(Bytes(13 * MiB, seed: 1), "image/png")]);

        await agent.RunAsync(message, session);

        Assert.Single(model.Requests);
        Assert.Single(await FilesAsync());
    }

    // System.Text.Json writes no string of more than 166,666,666 characters, and the file is one of a third more than its bytes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunWithAFileTooLargeForJsonFailsBeforeTheModelIsCalledAlsoWithAttachments(bool inAToolResult)
    {
        await PrepareAsync();
        var model = new RecordingChatClient("ok");
        (AIAgent agent, AgentSession session) = await AgentAsync(model, Provider());
        var video = new DataContent(new byte[125_000_000], "video/mp4");
        ChatMessage message = inAToolResult
            ? new(ChatRole.Tool, [new FunctionResultContent("call", new List<AIContent> { video })])
            : new(ChatRole.User, [video]);

        MongoDBPersistenceException refused =
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => agent.RunAsync(message, session));

        Assert.Contains("The model was not called", refused.Message, StringComparison.Ordinal);
        Assert.Contains("video/mp4", refused.Message, StringComparison.Ordinal);
        Assert.Empty(model.Requests);
        Assert.Empty(await AllDocumentsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheStorageFilterRunsOnceForARunWithoutFiles(bool attachments)
    {
        await PrepareAsync();
        int calls = 0;
        MongoDBChatHistoryProviderOptions options = attachments ? WithAttachments() : Options();
        options.StorageInputRequestMessageFilter = messages =>
        {
            calls++;
            return messages;
        };
        (AIAgent agent, AgentSession session) = await AgentAsync(new RecordingChatClient("ok"), CreateProvider(options: options));

        await agent.RunAsync("hi", session);

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AFileThatTheStorageFilterLeavesOutIsNotRefused()
    {
        await PrepareAsync();
        var model = new RecordingChatClient("ok");
        MongoDBChatHistoryProviderOptions options = Options();
        options.StorageInputRequestMessageFilter = static messages => messages.Select(static message =>
            new ChatMessage(message.Role, message.Contents.Where(static content => content is not DataContent).ToList()));
        (AIAgent agent, AgentSession session) = await AgentAsync(model, CreateProvider(options: options));

        await agent.RunAsync(
            new ChatMessage(ChatRole.User,
                [new TextContent("hi"), new DataContent(Bytes(13 * MiB, seed: 1), "image/png")]),
            session);

        Assert.Single(model.Requests);
    }

    [Fact]
    public async Task ASaveOfAFileTooLargeToKeepSaysWhatToSet()
    {
        await PrepareAsync();

        MongoDBAgentFrameworkException refused = await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(
            () => CreateProvider().SaveMessagesAsync(
                Session, [new ChatMessage(ChatRole.User, [new DataContent(Bytes(13 * MiB, seed: 1), "image/png")])]));

        Assert.Contains("MongoDBChatHistoryProviderOptions.Attachments", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheInlineSizeCannotBeNegative()
    {
        MongoDBChatHistoryProviderOptions options = Options();
        options.MaxInlineAttachmentBytes = -1;

        Assert.Throws<MongoDBConfigurationException>(() => CreateProvider(options: options));
    }

    private static async Task<(AIAgent, AgentSession)> AgentAsync(IChatClient model, ChatHistoryProvider history)
    {
        AIAgent agent = new ChatClientAgent(model, new ChatClientAgentOptions { ChatHistoryProvider = history });
        AgentSession session = await agent.CreateSessionAsync();
        session.SetMongoDBIdentity(Session);
        return (agent, session);
    }

    private static async Task RunAsync(AIAgent agent, AgentSession session, ChatMessage message, bool streaming)
    {
        if (streaming)
        {
            await foreach (AgentResponseUpdate _ in agent.RunStreamingAsync(message, session))
            {
            }
        }
        else
        {
            await agent.RunAsync(message, session);
        }
    }

    private MongoDBChatHistoryProviderOptions WithAttachments()
    {
        MongoDBChatHistoryProviderOptions options = Options();
        options.Attachments = new MongoDBGridFSAttachments(Db.Database);
        return options;
    }

    private MongoDBChatHistoryProvider Provider() => CreateProvider(options: WithAttachments());

    private static ChatMessage Photo(string id, int seed) =>
        new(ChatRole.User, [new DataContent(Bytes(2 * MiB, seed), "image/png")]) { MessageId = id };

    private static JsonElement Element(string json)
    {
        using JsonDocument parsed = JsonDocument.Parse(json);
        return parsed.RootElement.Clone();
    }

    private static byte[] Bytes(int length, int seed)
    {
        byte[] bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static string Json(ChatMessage message) =>
        JsonSerializer.Serialize(message, AgentAbstractionsJsonUtilities.DefaultOptions);

    private GridFSBucket Files() => new(Db.Database, new GridFSBucketOptions { BucketName = Bucket });

    private async Task<List<GridFSFileInfo>> FilesAsync() =>
        await (await Files().FindAsync(Builders<GridFSFileInfo>.Filter.Empty)).ToListAsync();

    private async Task<List<string>> IndexNamesAsync(string collection = CollectionName) =>
        (await (await Db.Collection(collection).Indexes.ListAsync()).ToListAsync())
            .Select(static i => i["name"].AsString)
            .ToList();
}
