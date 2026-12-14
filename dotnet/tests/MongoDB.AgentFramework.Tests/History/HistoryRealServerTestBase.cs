using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// One uniquely named real database per test (xUnit builds a new instance per test). Concrete classes carry the
/// <c>Integration</c> and <c>integration-history</c> traits themselves.
/// </summary>
public abstract class HistoryRealServerTestBase : IAsyncLifetime
{
    protected const string CollectionName = "chat_history";

    /// <summary>Two full clear batches and five more messages.</summary>
    protected const int TwoBatchesAndFive = (MongoDBChatHistoryProvider.ClearBatchSize * 2) + 5;

    protected RealDatabase Db { get; private set; } = null!;

    protected IMongoCollection<BsonDocument> Collection => Db.Collection(CollectionName);

    public async ValueTask InitializeAsync() => Db = await RealDatabase.CreateAsync(GetType().Name);

    // Null when InitializeAsync failed (no Docker, say); a NullReferenceException here would hide that failure.
    public async ValueTask DisposeAsync()
    {
        if (Db is not null)
        {
            await Db.DisposeAsync();
        }
    }

    protected static MongoDBChatHistoryProviderOptions Options(string sessionId = "session") =>
        new() { ApplicationId = "app", AgentId = "agent", SessionId = sessionId };

    /// <summary>Creates the provider's indexes on the real collection (the provider never provisions them itself, ADR 0006).</summary>
    protected async Task PrepareAsync()
    {
        await using var setup = CreateProvider();
        await setup.EnsureIndexesAsync();
    }

    protected MongoDBChatHistoryProvider CreateProvider(
        IMongoCollection<BsonDocument>? collection = null,
        MongoDBChatHistoryProviderOptions? options = null) =>
        new(collection ?? Collection, options ?? Options());

    protected async Task<List<BsonDocument>> AllDocumentsAsync() => await Db.DocumentsAsync(CollectionName);

    protected async Task<List<BsonDocument>> MessageDocumentsAsync() =>
        (await AllDocumentsAsync())
            .Where(document => document["_kind"] == "message")
            .OrderBy(document => document["sequence"].AsInt64)
            .ToList();

    protected IMongoCollection<BsonDocument> RecordingCollection(MongoClient recording) =>
        recording.GetDatabase(Db.Name).GetCollection<BsonDocument>(CollectionName);

    internal static int Count(CommandRecorder recorder, string command) =>
        recorder.Commands.Count(name => name == command);

    // The commands that started a transaction (the first command of each carries startTransaction: true).
    internal static int Transactions(CommandRecorder recorder) =>
        recorder.Documents.Count(static document =>
            document.TryGetValue("startTransaction", out BsonValue start) && start.ToBoolean());

    // Every command inside a transaction carries autocommit: false; the batch deletes run outside one.
    internal static int NonTransactionalDeletes(CommandRecorder recorder) =>
        recorder.Documents.Count(static document =>
            document.GetElement(0).Name == "delete" && !document.Contains("autocommit"));
}
