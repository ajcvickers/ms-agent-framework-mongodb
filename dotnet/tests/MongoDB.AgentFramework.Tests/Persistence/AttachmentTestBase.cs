using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>A collection of documents whose files are kept in GridFS, for the tests of both stores.</summary>
public abstract class AttachmentTestBase : IAsyncLifetime
{
    protected const string CollectionName = "records";

    // Not the default, to show that the option counts. Long, because only a fake clock should reach it: the first upload also
    // creates indexes, which took over 7 seconds on a busy machine.
    protected static readonly TimeSpan Deadline = TimeSpan.FromSeconds(40);

    internal RealDatabase Db { get; private set; } = null!;

    protected IMongoCollection<BsonDocument> Collection => Db.Collection(CollectionName);

    public async ValueTask InitializeAsync()
    {
        Db = await RealDatabase.ForSharedTestAsync(GetType(), CollectionName);
        await Db.Database.CreateCollectionAsync(CollectionName);
    }

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (Db is not null)
        {
            await Db.DisposeAsync();
        }
    }

    internal AttachmentFaultInjector Store() => new(new MongoDBGridFSAttachments(Db.Database));

    protected async Task<string[]> FileKeysAsync() =>
        [.. (await Db.DocumentsAsync("agent_attachments.files")).Select(static file => file["filename"].AsString)];

    protected async Task DeleteFilesAsync()
    {
        var store = new MongoDBGridFSAttachments(Db.Database);
        foreach (string key in await FileKeysAsync())
        {
            await store.DeleteAsync(key);
        }
    }

    protected static string[] KeysOf(BsonDocument document) =>
        [.. document["attachments"].AsBsonArray.Select(static file => file["key"].AsString)];

    protected static string DataUri(int size, int seed)
    {
        byte[] bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        return "data:image/png;base64," + Convert.ToBase64String(bytes);
    }
}
