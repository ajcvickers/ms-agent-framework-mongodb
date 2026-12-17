using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// A real database shared by the tests of a class (reset between tests; see <see cref="RealDatabase.ForTestAsync"/>), or
/// the test's own database when it is marked <see cref="FreshDatabaseAttribute"/>. In the shared mode the collection and
/// the provider's three indexes (scoped message, scoped sequence and the TTL index) are created once up front, so the class's baseline structure does not depend on which
/// test runs first; a test that needs the collection or its indexes absent, or changes the structure, must be marked
/// <see cref="FreshDatabaseAttribute"/>. Concrete classes carry the <c>Integration</c> and <c>integration-history</c>
/// traits themselves.
/// </summary>
public abstract class HistoryRealServerTestBase : IAsyncLifetime
{
    protected const string CollectionName = "chat_history";

    /// <summary>Two full clear batches and five more messages.</summary>
    protected const int TwoBatchesAndFive = (MongoDBChatHistoryProvider.ClearBatchSize * 2) + 5;

    protected RealDatabase Db { get; private set; } = null!;

    protected IMongoCollection<BsonDocument> Collection => Db.Collection(CollectionName);

    public async ValueTask InitializeAsync() => Db = await OpenSharedAsync(GetType());

    /// <summary>
    /// The History classes' first step of <c>InitializeAsync</c>: <see cref="RealDatabase.ForSharedTestAsync"/> with the
    /// <c>chat_history</c> collection and, when the database is shared, the provider's indexes (the two scoped unique
    /// indexes and the TTL index, which exists only when a Retention is set), so the baseline structure does not depend on
    /// which test of the class runs first. Idempotent. It is the last state-leaving step, and a failure releases the view
    /// (xUnit skips <c>DisposeAsync</c> when <c>InitializeAsync</c> throws). A fresh database is left as the test expects it.
    /// </summary>
    internal static async Task<RealDatabase> OpenSharedAsync(Type testClass)
    {
        RealDatabase db = await RealDatabase.ForSharedTestAsync(testClass, CollectionName);
        if (!db.IsShared)
        {
            return db;
        }

        try
        {
            await using var setup = new MongoDBChatHistoryProvider(
                db.Collection(CollectionName),
                new MongoDBChatHistoryProviderOptions
                {
                    ApplicationId = "app",
                    AgentId = "agent",
                    SessionId = "session",
                    Retention = TimeSpan.FromDays(1),
                });
            await setup.EnsureIndexesAsync();
        }
        catch
        {
            try
            {
                await db.DisposeAsync();
            }
            catch
            {
                // Never mask the failure being reported.
            }

            throw;
        }

        return db;
    }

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

    // Whether any recorded command names the legacy reservation documents. It recognises only a _kind value naming
    // "reservation", at any depth (also inside an operator such as $in); the tests' exact call lists back it up for any
    // other shape. Builds before L-038 wrote them; this build neither writes nor clears them.
    internal static bool SentReservationQuery(CommandRecorder recorder) =>
        recorder.Documents.Any(static document => NamesReservation(document));

    private static bool NamesReservation(BsonValue value) => value switch
    {
        BsonDocument document => document.Elements.Any(static element =>
            (element.Name == "_kind" && ContainsReservation(element.Value)) || NamesReservation(element.Value)),
        BsonArray array => array.Any(static child => NamesReservation(child)),
        _ => false,
    };

    private static bool ContainsReservation(BsonValue value) => value switch
    {
        BsonString text => text.Value == "reservation",
        BsonDocument document => document.Values.Any(static child => ContainsReservation(child)),
        BsonArray array => array.Any(static child => ContainsReservation(child)),
        _ => false,
    };

    // Every command inside a transaction carries autocommit: false; the batch deletes run outside one.
    internal static int NonTransactionalDeletes(CommandRecorder recorder) =>
        recorder.Documents.Count(static document =>
            document.GetElement(0).Name == "delete" && !document.Contains("autocommit"));
}
