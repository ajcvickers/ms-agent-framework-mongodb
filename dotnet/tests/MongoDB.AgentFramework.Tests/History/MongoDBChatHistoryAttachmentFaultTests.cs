using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.AgentFramework.Tests.Observability;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>An attachment store of the application's own that fails, stalls or stops half way.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
[FreshDatabase("The tests create GridFS collections and indexes.")]
public sealed class MongoDBChatHistoryAttachmentFaultTests : HistoryRealServerTestBase
{
    private static readonly MongoDBSessionIdentity Session = new("session", "u");

    // Not the default, to show that the option counts. Long, because only a fake clock should reach it: the first upload also
    // creates indexes, which took over 7 seconds on a busy machine.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(40);

    // The second file: the first is stored by then and has to go again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASaveOfWhichOneFileFailsLeavesNeitherMessagesNorFiles(bool afterStoring)
    {
        await PrepareAsync();
        AttachmentFaultInjector store = Store();
        var failure = new InvalidOperationException("the blob service");
        _ = afterStoring ? store.FailAfter("SaveAsync", 2, failure) : store.FailBefore("SaveAsync", 2, failure);

        MongoDBPersistenceException failed = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => Provider(store).SaveMessagesAsync(Session, [Photo("a"), Photo("b"), Photo("c")]));

        Assert.Same(failure, failed.InnerException);
        Assert.Equal(2, store.KeysOf("SaveAsync").Count);
        Assert.Empty(await MessageDocumentsAsync());
        Assert.Empty(await FilesAsync());
    }

    // As an HttpClient reports a timeout of its own: nobody cancelled the save.
    [Theory]
    [InlineData("SaveAsync")]
    [InlineData("OpenReadAsync")]
    [InlineData("DeleteAsync")]
    [InlineData("ListAsync")]
    public async Task AStoresOwnTimeoutIsAFailureAndNotACancellation(string method)
    {
        await PrepareAsync();
        if (method != "SaveAsync")
        {
            await Provider(Store()).SaveMessagesAsync(Session, [Photo("a")]);
        }

        AttachmentFaultInjector store = Store().FailBefore(method, 1, new TaskCanceledException("HTTP timeout"));
        MongoDBChatHistoryProvider provider = Provider(store);

        MongoDBAgentFrameworkException failed = await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(method switch
        {
            "SaveAsync" => () => provider.SaveMessagesAsync(Session, [Photo("a")]),
            "OpenReadAsync" => () => provider.GetMessagesAsync(Session),
            "DeleteAsync" => () => provider.ClearMessagesAsync(Session),
            _ => () => provider.DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero),
        });

        Assert.IsType<TaskCanceledException>(failed.InnerException);
    }

    [Fact]
    public async Task AFileThatBreaksOffWhileItIsReadFailsTheLoad()
    {
        await PrepareAsync();
        await Provider(Store()).SaveMessagesAsync(Session, [Photo("a")]);
        AttachmentFaultInjector store = Store().FailWhileReading(1, new IOException("the connection broke"));
        MongoDBChatHistoryProvider provider = Provider(store);

        MongoDBRetrievalException failed =
            await Assert.ThrowsAsync<MongoDBRetrievalException>(() => provider.GetMessagesAsync(Session));

        Assert.IsType<IOException>(failed.InnerException);
        Assert.Equal(1000, Assert.IsType<DataContent>(
            Assert.Single(Assert.Single(await provider.GetMessagesAsync(Session)).Contents)).Data.Length);
    }

    [Fact]
    public async Task ASaveIsNotHeldUpByAStoreThatNeverAnswers()
    {
        await PrepareAsync();
        AttachmentFaultInjector store = Store().Hang("SaveAsync", 1);
        var clock = new ObservedClock();
        MongoDBChatHistoryProvider provider = Provider(store, clock);

        Task<int> save = SaveAsync(provider, Photo("a"));
        await store.WaitUntilReachedAsync("SaveAsync", 1, save);
        clock.Advance(Deadline);

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => save);
        Assert.Empty(await MessageDocumentsAsync());
    }

    // The files of a failed save are deleted with a deadline of their own, and what goes wrong there is only logged.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACleanUpThatFailsOrStallsDoesNotHideWhyTheSaveFailed(bool stalls)
    {
        await PrepareAsync();
        AttachmentFaultInjector store = Store().FailBefore("SaveAsync", 2, new IOException("the reason"));
        _ = stalls ? store.Hang("DeleteAsync", 1) : store.FailBefore("DeleteAsync", 1, new IOException("another"));
        var clock = new ObservedClock();
        var logger = new RecordingLogger<MongoDBChatHistoryProvider>();
        MongoDBChatHistoryProvider provider = Provider(store, clock, logger);

        Task<int> save = SaveAsync(provider, Photo("a"), Photo("b"));
        if (stalls)
        {
            await store.WaitUntilReachedAsync("DeleteAsync", 1, save);
            clock.Advance(Deadline);
        }

        MongoDBPersistenceException failed = await Assert.ThrowsAsync<MongoDBPersistenceException>(() => save);
        Assert.Equal("the reason", failed.InnerException!.Message);
        Assert.Contains(logger.Entries, static entry =>
            entry.Message.Contains("DeleteUnreferencedAttachmentsAsync", StringComparison.Ordinal));
        // The clean-up it points to does remove it.
        Assert.Equal(1, await Provider(Store()).DeleteUnreferencedAttachmentsAsync(TimeSpan.Zero));
    }

    // Each delete is shorter than the deadline; together they are longer.
    [Fact]
    public async Task AClearGetsToItsEndWithASlowStoreHoweverManyFilesThereAre()
    {
        await PrepareAsync();
        await Provider(Store()).SaveMessagesAsync(Session, [Photo("a"), Photo("b"), Photo("c")]);
        var clock = new ObservedClock();
        AttachmentFaultInjector store = Store();
        for (int nth = 1; nth <= 3; nth++)
        {
            store.OnCall("DeleteAsync", nth, () =>
            {
                clock.Advance(Deadline - TimeSpan.FromSeconds(1));
                return Task.CompletedTask;
            });
        }

        Assert.Equal(3, await Provider(store, clock).ClearMessagesAsync(Session));

        Assert.Empty(await FilesAsync());
    }

    [Fact]
    public async Task AClearThatStopsAtTheSecondFileKeepsTheMessagesAndIsFinishedByAnother()
    {
        await PrepareAsync();
        await Provider(Store()).SaveMessagesAsync(Session, [Photo("a"), Photo("b")]);
        AttachmentFaultInjector store = Store().FailBefore("DeleteAsync", 2, new IOException("the blob service"));

        await Assert.ThrowsAsync<MongoDBPersistenceException>(() => Provider(store).ClearMessagesAsync(Session));
        Assert.Equal(2, (await MessageDocumentsAsync()).Count);
        Assert.Single(await FilesAsync());

        Assert.Equal(2, await Provider(store).ClearMessagesAsync(Session));
        Assert.Empty(await FilesAsync());
    }

    private AttachmentFaultInjector Store() => new(new MongoDBGridFSAttachments(Db.Database));

    private MongoDBChatHistoryProvider Provider(
        MongoDBAttachmentStore store, TimeProvider? clock = null, RecordingLogger<MongoDBChatHistoryProvider>? logger = null)
    {
        MongoDBChatHistoryProviderOptions options = Options();
        options.Attachments = store;
        options.MaxInlineAttachmentBytes = 0;
        options.PersistenceTimeout = Deadline;
        var provider = new MongoDBChatHistoryProvider(Collection, options, logger);
        if (clock is not null)
        {
            provider.TimeProvider = clock;
        }

        return provider;
    }

    private static async Task<int> SaveAsync(MongoDBChatHistoryProvider provider, params ChatMessage[] messages)
    {
        await provider.SaveMessagesAsync(Session, messages);
        return messages.Length;
    }

    private static ChatMessage Photo(string id) =>
        new(ChatRole.User, [new DataContent(new byte[1000], "image/png")]) { MessageId = id };

    private Task<List<BsonDocument>> FilesAsync() => Db.DocumentsAsync("agent_attachments.files");
}
