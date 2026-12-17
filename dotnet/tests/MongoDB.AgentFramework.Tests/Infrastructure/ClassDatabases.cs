using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// The class-scoped shared databases behind <see cref="RealDatabase.ForTestAsync"/>: one database and one client per
/// test class, created lazily by the class's first test and kept for the rest of the process. Tests in a class run
/// serially (each class is its own xUnit collection), so before each test the database is reset (every collection
/// emptied, indexes kept), and after each test its structure is compared with the structure the class's previous test
/// left (see <see cref="ClassDatabase"/>).
/// </summary>
/// <remarks>
/// A failed creation (no Docker, say) is cached like <see cref="AtlasLocalFixture"/>'s start, so every test of the
/// class fails fast with the same exception. With the per-process container nothing is dropped (the container is
/// removed with the process); against an external deployment <see cref="DropAllAsync"/> runs when the assembly fixture is
/// disposed (<see cref="MongoTestEnvironment.AddExternalCleanup"/>).
/// </remarks>
internal static class ClassDatabases
{
    internal static readonly TimeSpan DefaultResetTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Overrides the default reset deadline for the whole run, in seconds (a positive number, for example for a slow
    /// machine). Read once; an invalid value fails every test that asks for a shared database.
    /// </summary>
    internal const string ResetTimeoutVariable = "AF_TEST_RESET_TIMEOUT_SECONDS";

    private static readonly ConcurrentDictionary<Type, Lazy<Task<ClassDatabase>>> s_databases = new();

    private static readonly Lazy<TimeSpan> s_configuredResetTimeout =
        new(() => ParseResetTimeout(Environment.GetEnvironmentVariable(ResetTimeoutVariable)));

    // Async-local, so a test that shortens the deadline changes it only for its own calls, not for classes running in
    // parallel with it.
    private static readonly AsyncLocal<TimeSpan?> s_resetTimeout = new();

#pragma warning disable CA1810 // The registration is the point of the static constructor: it runs once, on first use.
    static ClassDatabases() => MongoTestEnvironment.AddExternalCleanup(DropAllAsync);
#pragma warning restore CA1810

    /// <summary>
    /// Bounds a reset (and a structure check): <see cref="ResetTimeoutVariable"/> if set, otherwise 30 s. A test can set
    /// it for its own async flow (this wins over the variable); restore it after.
    /// </summary>
    internal static TimeSpan ResetTimeout
    {
        get => s_resetTimeout.Value ?? s_configuredResetTimeout.Value;
        set => s_resetTimeout.Value = value;
    }

    internal static TimeSpan ParseResetTimeout(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return DefaultResetTimeout;
        }

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)
            && seconds > 0
            && seconds <= TimeSpan.FromDays(1).TotalSeconds)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        throw new InvalidOperationException(
            $"{ResetTimeoutVariable}='{value}' is not a reset deadline: use a positive number of seconds (at most one day).");
    }

    internal static Task<ClassDatabase> GetAsync(Type testClass) => GetAsync(testClass, CreateAsync);

    // The factory parameter lets a test make creation fail without a second container.
    internal static Task<ClassDatabase> GetAsync(Type testClass, Func<Type, Task<ClassDatabase>> create) =>
        s_databases.GetOrAdd(testClass, key => new Lazy<Task<ClassDatabase>>(() => InvokeAsync(create, key))).Value;

    /// <summary>The cleanup registered for external deployments: drops every class database this process created.</summary>
    internal static Task DropAllAsync() => DropAsync([.. s_databases.Keys]);

    /// <summary>
    /// Drops the databases of <paramref name="testClasses"/> concurrently (so an unreachable deployment costs one server
    /// selection timeout, not one per class), disposes their clients and forgets them. Each failure is written to
    /// stderr, and all of them are thrown together.
    /// </summary>
    internal static async Task DropAsync(IEnumerable<Type> testClasses)
    {
        var entries = new List<Lazy<Task<ClassDatabase>>>();
        foreach (Type testClass in testClasses)
        {
            if (s_databases.TryRemove(testClass, out Lazy<Task<ClassDatabase>>? entry) && entry.IsValueCreated)
            {
                entries.Add(entry);
            }
        }

        Exception?[] results = await Task.WhenAll(entries.Select(DropOneAsync)).ConfigureAwait(false);
        List<Exception> failures = [.. results.OfType<Exception>()];
        if (failures.Count > 0)
        {
            throw new AggregateException("Dropping the shared class databases failed.", failures);
        }
    }

    private static async Task<Exception?> DropOneAsync(Lazy<Task<ClassDatabase>> entry)
    {
        ClassDatabase database;
        try
        {
            database = await entry.Value.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A failed creation created nothing on the server.
            return null;
        }

        try
        {
            await database.Client.DropDatabaseAsync(database.Name).ConfigureAwait(false);
            return null;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(
                $"Shared test databases: could not drop {database.Name} ({database.TestClass.Name}): " +
                $"{exception.GetType().Name}: {exception.Message}");
            return exception;
        }
        finally
        {
            database.Client.Dispose();
        }
    }

    private static async Task<ClassDatabase> CreateAsync(Type testClass)
    {
        await AtlasLocalFixture.EnsureStartedAsync().ConfigureAwait(false);
        return new ClassDatabase(
            testClass, new MongoClient(MongoTestEnvironment.Uri), MongoTestEnvironment.CreateDatabaseName(testClass.Name));
    }

    // Async, so a factory that throws synchronously still gives a faulted (and cached) task rather than a Lazy that throws.
    private static async Task<ClassDatabase> InvokeAsync(Func<Type, Task<ClassDatabase>> create, Type testClass) =>
        await create(testClass).ConfigureAwait(false);
}

/// <summary>
/// One test class's shared database and client (see <see cref="ClassDatabases"/>), and the view of it that is open, if
/// any. <see cref="OpenAsync"/> (for <see cref="RealDatabase.ForTestAsync"/>) resets the database; <see cref="CloseAsync"/>
/// (the view's dispose) checks its structure. xUnit does not dispose a test class whose <c>InitializeAsync</c> threw, so
/// a view can stay open: the next <see cref="OpenAsync"/> then checks the structure first, against the open view's test.
/// </summary>
internal sealed class ClassDatabase
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _baseline;
    private string? _previousTest;
    private object? _openView;
    private string? _openTest;

    internal ClassDatabase(Type testClass, MongoClient client, string name)
    {
        TestClass = testClass;
        Client = client;
        Name = name;
        Database = client.GetDatabase(name);
    }

    public Type TestClass { get; }

    public MongoClient Client { get; }

    public string Name { get; }

    public IMongoDatabase Database { get; }

    /// <summary>
    /// Opens <paramref name="view"/> for <paramref name="testName"/>: checks the structure a still-open earlier view left,
    /// then resets the database (every collection but views and <c>system.</c> collections emptied with
    /// <c>deleteMany({})</c>, collections and indexes kept) within <see cref="ClassDatabases.ResetTimeout"/>.
    /// </summary>
    internal async Task OpenAsync(object view, string testName)
    {
        TimeSpan timeout = ClassDatabases.ResetTimeout;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_openView is not null)
            {
                string openTest = _openTest!;
                if (openTest == testName)
                {
                    throw new InvalidOperationException(
                        $"{testName} asked for the database the tests of {TestClass.Name} share (RealDatabase.ForTestAsync) " +
                        "a second time while its first view is still open; a second view would empty the first one's " +
                        "collections. Use one view per test, or dispose the first before asking again.");
                }

                // The earlier test's view was never disposed (its InitializeAsync threw after ForTestAsync, say): check
                // what it left now, and blame it, not this test.
                _openView = null;
                _openTest = null;
                await CheckStructureAsync(openTest, timeout, reportedBy: testName).ConfigureAwait(false);
            }

            await ResetAsync(timeout).ConfigureAwait(false);
            _openView = view;
            _openTest = testName;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Closes <paramref name="view"/>: compares the database's structure with the structure the class's previous shared
    /// test left, and throws, naming the view's test, when it changed. The first shared test records the baseline, and
    /// after a report the changed structure becomes the baseline, so the class's later tests are not blamed for it. A view
    /// that is no longer the open one (a later <see cref="OpenAsync"/> already checked it) is not checked again.
    /// </summary>
    internal async Task CloseAsync(object view)
    {
        TimeSpan timeout = ClassDatabases.ResetTimeout;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(_openView, view))
            {
                return;
            }

            string openTest = _openTest!;
            _openView = null;
            _openTest = null;
            await CheckStructureAsync(openTest, timeout, reportedBy: null).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ResetAsync(TimeSpan timeout)
    {
        var elapsed = Stopwatch.StartNew();
        // The server's maxTimeMS normally ends a blocked delete first; this client-side backstop (a little later) only
        // stops the wait if the server doesn't answer.
        using var backstop = new CancellationTokenSource(timeout + TimeSpan.FromSeconds(5));
        string? current = null;
        try
        {
            var filter = new BsonDocument { { "type", new BsonDocument("$ne", "view") } };
            List<BsonDocument> collections = await (await Database
                    .ListCollectionsAsync(new ListCollectionsOptions { Filter = filter }, backstop.Token)
                    .ConfigureAwait(false))
                .ToListAsync(backstop.Token).ConfigureAwait(false);
            foreach (string name in collections.Select(static info => info["name"].AsString).Where(static name => !IsSystem(name)))
            {
                current = name;
                long remaining = (long)(timeout - elapsed.Elapsed).TotalMilliseconds;
                if (remaining <= 0)
                {
                    throw ResetTimedOut(current, timeout, elapsed.Elapsed, innerException: null);
                }

                // deleteMany({}) as a command with maxTimeMS, so the server stops a delete blocked by a leftover
                // transaction at the deadline. Cancelling the driver call alone only stops the wait: the server carries
                // on, and the delete would empty the collection under the next test once the lock is gone.
                BsonDocument reply = await WithinAsync(Database.RunCommandAsync<BsonDocument>(
                    new BsonDocument
                    {
                        { "delete", name },
                        { "deletes", new BsonArray { new BsonDocument { { "q", new BsonDocument() }, { "limit", 0 } } } },
                        { "maxTimeMS", remaining },
                    },
                    cancellationToken: backstop.Token), backstop.Token).ConfigureAwait(false);
                if (reply.TryGetValue("writeErrors", out BsonValue errors) || reply.TryGetValue("writeConcernError", out errors))
                {
                    throw new InvalidOperationException(
                        $"Resetting the database {Name} that the tests of {TestClass.Name} share failed to empty " +
                        $"collection '{name}': {errors.ToJson()}");
                }
            }
        }
        catch (Exception exception) when (exception is MongoExecutionTimeoutException || backstop.IsCancellationRequested)
        {
            throw ResetTimedOut(current, timeout, elapsed.Elapsed, exception);
        }
    }

    private TimeoutException ResetTimedOut(string? collection, TimeSpan timeout, TimeSpan elapsed, Exception? innerException) =>
        new(
            $"Resetting the database {Name} that the tests of {TestClass.Name} share " +
            $"(emptying {(collection is null ? "it" : $"collection '{collection}'")}) did not finish within {timeout} " +
            $"(gave up after {elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s). " +
            $"A previous test of the class{PreviousTestClause()} probably left a transaction or a lock behind, or the " +
            "collection is too large to empty in time; the timed-out delete may already have removed some documents. " +
            "Give that test its own database: add [FreshDatabase(\"<why>\")] to it (or raise the deadline with " +
            $"{ClassDatabases.ResetTimeoutVariable}).",
            innerException);

    private async Task CheckStructureAsync(string testName, TimeSpan timeout, string? reportedBy)
    {
        string snapshot;
        using (var deadline = new CancellationTokenSource(timeout))
        {
            try
            {
                snapshot = await WithinAsync(SnapshotAsync(Database, deadline.Token), deadline.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (deadline.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Reading the structure of the database {Name} that the tests of {TestClass.Name} share did not " +
                    $"finish within {timeout}: {testName} probably left a lock behind. Give it its own database: add " +
                    "[FreshDatabase(\"<why>\")] to it.",
                    exception);
            }
        }

        string? baseline = _baseline;
        _baseline = snapshot;
        _previousTest = testName;
        if (baseline is null || baseline == snapshot)
        {
            return;
        }

        string where = reportedBy is null
            ? ""
            : $" Its view of the database was never disposed (xUnit skips DisposeAsync when InitializeAsync throws), so " +
              $"this was found when the next test, {reportedBy}, asked for the database; that test changed nothing.";
        throw new InvalidOperationException(
            $"{testName} changed the structure of the database {Name} that the tests of {TestClass.Name} share " +
            $"(RealDatabase.ForTestAsync): {Describe(baseline, snapshot)}.{where} The tests of a class share one database: " +
            "its collections are emptied between tests, but its collections, views, indexes and search indexes are kept, " +
            "so a test that changes them changes what the class's later tests see. Give the test its own database: add " +
            "[FreshDatabase(\"<why>\")] to it (or to its class). The changed structure is now the baseline, so the " +
            "class's next test is not blamed for it.");
    }

    /// <summary>
    /// One line per collection or view (with its options), index (its full specification but the version) and search
    /// index (name and type), sorted; <c>system.</c> collections excluded. Search-index state (pending, building,
    /// ready) is not part of it, as it changes on its own.
    /// </summary>
    internal static async Task<string> SnapshotAsync(IMongoDatabase database, CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        List<BsonDocument> collections = await (await database
                .ListCollectionsAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (BsonDocument info in collections)
        {
            string name = info["name"].AsString;
            if (IsSystem(name))
            {
                continue;
            }

            string type = info.GetValue("type", "collection").AsString;
            lines.Add($"{type} {name} {info.GetValue("options", new BsonDocument()).ToJson()}");
            if (type == "view")
            {
                continue;
            }

            IMongoCollection<BsonDocument> collection = database.GetCollection<BsonDocument>(name);
            List<BsonDocument> indexes = await (await collection.Indexes.ListAsync(cancellationToken).ConfigureAwait(false))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (BsonDocument index in indexes)
            {
                BsonDocument specification = index.DeepClone().AsBsonDocument;
                specification.Remove("v");
                lines.Add($"index {name} {index["name"].AsString} {specification.ToJson()}");
            }

            try
            {
                List<BsonDocument> searchIndexes = await (await collection.SearchIndexes
                        .ListAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                foreach (BsonDocument searchIndex in searchIndexes)
                {
                    lines.Add(
                        $"search index {name} {searchIndex["name"].AsString} ({searchIndex.GetValue("type", "search").AsString})");
                }
            }
            catch (MongoCommandException)
            {
                // A server without search (a plain mongod) has no search indexes to list.
            }
        }

        lines.Sort(StringComparer.Ordinal);
        return string.Join("\n", lines);
    }

    // Stops waiting when the token fires even if the driver call does not observe it. (The net472 test polyfill has only
    // Task.WaitAsync, not Task<T>.WaitAsync.)
    private static async Task<T> WithinAsync<T>(Task<T> task, CancellationToken cancellationToken)
    {
        await ((Task)task).WaitAsync(cancellationToken).ConfigureAwait(false);
        return await task.ConfigureAwait(false);
    }

    private static bool IsSystem(string collectionName) => collectionName.StartsWith("system.", StringComparison.Ordinal);

    private static string Describe(string baseline, string snapshot)
    {
        string[] before = baseline.Length == 0 ? [] : baseline.Split('\n');
        string[] after = snapshot.Length == 0 ? [] : snapshot.Split('\n');
        string[] added = [.. after.Except(before, StringComparer.Ordinal)];
        string[] removed = [.. before.Except(after, StringComparer.Ordinal)];
        var parts = new List<string>();
        if (added.Length > 0)
        {
            parts.Add($"added [{string.Join("; ", added)}]");
        }

        if (removed.Length > 0)
        {
            parts.Add($"removed [{string.Join("; ", removed)}]");
        }

        return string.Join(", ", parts);
    }

    private string PreviousTestClause() => _previousTest is null ? "" : $" (the last one was {_previousTest})";
}
