using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using System.Reflection;

namespace MongoDB.AgentFramework.Tests.History;

public sealed class HistoryCollectionState
{
    private readonly object _gate = new();

    public List<BsonDocument> Documents { get; } = [];

    public BsonDocument? LastFindFilter { get; set; }

    public BsonDocument? LastFindSort { get; set; }

    public int? LastFindLimit { get; set; }

    public List<CreateIndexModel<BsonDocument>> CreatedIndexes { get; } = [];

    public int OperationCount { get; set; }

    public int FindCount;

    public Exception? Failure { get; set; }

    public Exception? InsertException { get; set; }

    public Func<BsonDocument, CancellationToken, Task>? InsertHandler { get; set; }

    public List<BsonDocument> InsertAttempts { get; } = [];

    public SemaphoreSlim TransactionGate { get; } = new(1, 1);

    public Func<CancellationToken, Task>? BeforeTransaction { get; set; }

    public Exception? TransactionsUnsupportedException { get; set; }

    public bool UnacknowledgedDeletes { get; set; }

    /// <summary>Runs after each DeleteMany that is not part of a transaction, with the number it removed.</summary>
    public Action<long>? AfterNonTransactionalDelete { get; set; }

    /// <summary>One entry per DeleteMany: whether it ran in a transaction, and how many documents it removed.</summary>
    public List<(bool InTransaction, long Deleted)> DeleteManyCalls { get; } = [];

    public int TransactionAttempts;

    public HistoryTransactionLog? CurrentTransaction { get; set; }

    public async Task<T> LockedAsync<T>(Func<T> action)
    {
        await Task.Yield();
        lock (_gate)
        {
            return action();
        }
    }
}

public sealed class HistoryTransactionLog
{
    public List<BsonValue> InsertedIds { get; } = [];

    /// <summary>Counter document pre-images by _id; a null value means the transaction created it.</summary>
    public Dictionary<BsonValue, BsonDocument?> CounterPreImages { get; } = [];
}

public class HistoryCollectionProxy : DispatchProxy
{
    public HistoryCollectionState State { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name is "WithReadPreference" or "WithWriteConcern")
        {
            return this;
        }

        if (targetMethod.Name == "get_Database")
        {
            return HistoryFakeDatabaseProxy.Create(State);
        }

        State.OperationCount++;
        if (State.Failure is not null)
        {
            return FailedTask(targetMethod!.ReturnType, State.Failure);
        }

        switch (targetMethod.Name)
        {
            case "get_DocumentSerializer":
                return BsonDocumentSerializer.Instance;
            case "get_Settings":
                return new MongoCollectionSettings();
            case "get_Indexes":
                var manager = DispatchProxy.Create<
                    IMongoIndexManager<BsonDocument>,
                    HistoryIndexManagerProxy>();
                ((HistoryIndexManagerProxy)(object)manager).State = State;
                return manager;
            case "FindAsync":
                return FindAsync(args!);
            case "FindOneAndUpdateAsync":
                return FindOneAndUpdateAsync(args!);
            case "InsertOneAsync":
                return InsertOneAsync(args!);
            case "InsertManyAsync":
                return InsertManyAsync(args!);
            case "DeleteManyAsync":
                return DeleteManyAsync(args!);
            case "DeleteOneAsync":
                return DeleteOneAsync(args!);
            default:
                throw new NotSupportedException($"Unexpected collection call: {targetMethod}");
        }
    }

    public static IMongoCollection<BsonDocument> Create(HistoryCollectionState state)
    {
        var collection =
            DispatchProxy.Create<IMongoCollection<BsonDocument>, HistoryCollectionProxy>();
        ((HistoryCollectionProxy)(object)collection).State = state;
        return collection;
    }

    private async Task<IAsyncCursor<BsonDocument>> FindAsync(object?[] args)
    {
        bool inSession = InSession(args);
        args = StripSession(args);
        Interlocked.Increment(ref State.FindCount);
        BsonDocument filter = Render((FilterDefinition<BsonDocument>)args[0]!);
        var options = (FindOptions<BsonDocument, BsonDocument>)args[1]!;
        State.LastFindFilter = filter;
        State.LastFindSort = options.Sort?.Render(
            new RenderArgs<BsonDocument>(
                BsonDocumentSerializer.Instance,
                BsonSerializer.SerializerRegistry));
        State.LastFindLimit = options.Limit;

        // Snapshot-and-enumerate under the same gate InsertOneAsync/FindOneAndUpdateAsync use, so a concurrent
        // insert can never mutate State.Documents while this LINQ pipeline is enumerating it (previously
        // unguarded here, causing an intermittent "Collection was modified" failure under true concurrency).
        // A read outside the transaction must not see the transaction's own uncommitted inserts.
        BsonDocument[] documents = await State.LockedAsync(() =>
        {
            HistoryTransactionLog? log = inSession ? null : State.CurrentTransaction;
            return State.Documents
                .Where(document => log is null || !log.InsertedIds.Contains(document["_id"]))
                .ToArray();
        });
        IEnumerable<BsonDocument> values = documents
            .Where(document => Matches(document, filter))
            .Select(static document => document.DeepClone().AsBsonDocument);
        if (State.LastFindSort is { ElementCount: > 0 } sort)
        {
            BsonElement element = sort.GetElement(0);
            values = element.Value.AsInt32 < 0
                ? values.OrderByDescending(document => document[element.Name])
                : values.OrderBy(document => document[element.Name]);
        }

        if (options.Limit is { } limit)
        {
            values = values.Take(limit);
        }

        return new HistoryCursor(values.ToArray());
    }

    private static object?[] StripSession(object?[] args) =>
        args is [IClientSessionHandle, ..] ? args.Skip(1).ToArray() : args;

    private static bool InSession(object?[] args) => args is [IClientSessionHandle, ..];

    private Task<BsonDocument> FindOneAndUpdateAsync(object?[] args)
    {
        bool inSession = InSession(args);
        args = StripSession(args);
        BsonDocument filter = Render((FilterDefinition<BsonDocument>)args[0]!);
        BsonDocument update = ((UpdateDefinition<BsonDocument>)args[1]!).Render(
            new RenderArgs<BsonDocument>(
                BsonDocumentSerializer.Instance,
                BsonSerializer.SerializerRegistry)).AsBsonDocument;
        return State.LockedAsync(() =>
        {
            BsonDocument? document = State.Documents.FirstOrDefault(item => Matches(item, filter));
            if (inSession && State.CurrentTransaction is { } log)
            {
                BsonValue id = document is null ? filter["_id"] : document["_id"];
                if (!log.CounterPreImages.ContainsKey(id))
                {
                    log.CounterPreImages.Add(id, document?.DeepClone().AsBsonDocument);
                }
            }

            if (document is null)
            {
                document = new BsonDocument();
                foreach (BsonElement element in filter)
                {
                    if (element.Value is not BsonDocument)
                    {
                        document[element.Name] = element.Value;
                    }
                }

                document["_kind"] = "sequence";
                document["sequence"] = 0L;
                if (update.TryGetValue("$setOnInsert", out BsonValue setOnInsert))
                {
                    foreach (BsonElement element in setOnInsert.AsBsonDocument)
                    {
                        document[element.Name] = element.Value;
                    }
                }

                State.Documents.Add(document);
            }

            if (update.TryGetValue("$inc", out BsonValue increment))
            {
                document["sequence"] = document["sequence"].ToInt64() + increment["sequence"].ToInt64();
            }

            if (update.TryGetValue("$max", out BsonValue maximum))
            {
                document["sequence"] = Math.Max(document["sequence"].ToInt64(), maximum["sequence"].ToInt64());
            }

            return document.DeepClone().AsBsonDocument;
        });
    }

    private async Task InsertManyAsync(object?[] args)
    {
        bool inSession = InSession(args);
        args = StripSession(args);
        var documents = ((IEnumerable<BsonDocument>)args[0]!).ToArray();
        var cancellationToken = (CancellationToken)args[^1]!;
        foreach (BsonDocument source in documents)
        {
            BsonDocument document = source.DeepClone().AsBsonDocument;
            bool isMessage = document.GetValue("_kind", "") == "message";
            if (isMessage)
            {
                State.InsertAttempts.Add(document.DeepClone().AsBsonDocument);
            }

            if (isMessage && State.InsertException is not null)
            {
                throw State.InsertException;
            }

            if (isMessage && State.InsertHandler is not null)
            {
                await State.InsertHandler(document.DeepClone().AsBsonDocument, cancellationToken);
            }

            await State.LockedAsync(() =>
            {
                if (State.Documents.Any(item => item["_id"] == document["_id"]))
                {
                    throw TransactionTestInfrastructure.BulkDuplicateKey();
                }

                State.Documents.Add(document);
                if (inSession)
                {
                    State.CurrentTransaction?.InsertedIds.Add(document["_id"]);
                }

                return true;
            });
        }
    }

    /// <summary>A code-11000 command error, the shape <c>findAndModify</c> raises for a duplicate key.</summary>
    internal static MongoCommandException HistoryDuplicateKey() =>
        new(
            new MongoDB.Driver.Core.Connections.ConnectionId(
                new MongoDB.Driver.Core.Servers.ServerId(
                    new MongoDB.Driver.Core.Clusters.ClusterId(),
                    new System.Net.DnsEndPoint("localhost", 27017))),
            "findAndModify",
            new BsonDocument(),
            new BsonDocument { { "ok", 0 }, { "code", 11000 }, { "errmsg", "duplicate" } });

    private async Task InsertOneAsync(object?[] args)
    {
        var document = ((BsonDocument)args[0]!).DeepClone().AsBsonDocument;
        var cancellationToken = (CancellationToken)args[^1]!;
        bool isMessage = document.GetValue("_kind", "") == "message";
        if (isMessage)
        {
            State.InsertAttempts.Add(document.DeepClone().AsBsonDocument);
        }

        if (isMessage && State.InsertException is not null)
        {
            throw State.InsertException;
        }

        if (isMessage && State.InsertHandler is not null)
        {
            await State.InsertHandler(document.DeepClone().AsBsonDocument, cancellationToken);
        }

        await State.LockedAsync(() =>
        {
            if (State.Documents.Any(item => item["_id"] == document["_id"]))
            {
                throw new InvalidOperationException("duplicate test document");
            }

            State.Documents.Add(document);
            return true;
        });
    }

    // Both deletes mutate State.Documents, so they take the same gate InsertOneAsync/FindOneAndUpdateAsync/
    // FindAsync use. Without it a concurrent insert and delete corrupt the List<BsonDocument> (previously
    // unguarded here, causing an intermittent NullReferenceException in Matches under true concurrency).
    private Task<DeleteResult> DeleteManyAsync(object?[] args)
    {
        bool inSession = InSession(args);
        args = StripSession(args);
        BsonDocument filter = Render((FilterDefinition<BsonDocument>)args[0]!);
        return State.LockedAsync<DeleteResult>(() =>
        {
            int before = State.Documents.Count;
            State.Documents.RemoveAll(document => Matches(document, filter));
            State.DeleteManyCalls.Add((inSession, before - State.Documents.Count));
            if (!inSession)
            {
                State.AfterNonTransactionalDelete?.Invoke(before - State.Documents.Count);
            }
            return new HistoryDeleteResult(before - State.Documents.Count, !State.UnacknowledgedDeletes);
        });
    }

    private Task<DeleteResult> DeleteOneAsync(object?[] args)
    {
        args = StripSession(args);
        BsonDocument filter = Render((FilterDefinition<BsonDocument>)args[0]!);
        return State.LockedAsync<DeleteResult>(() =>
        {
            int index = State.Documents.FindIndex(document => Matches(document, filter));
            if (index >= 0)
            {
                State.Documents.RemoveAt(index);
            }

            return new HistoryDeleteResult(index >= 0 ? 1 : 0);
        });
    }

    private static BsonDocument Render(FilterDefinition<BsonDocument> filter) =>
        filter.Render(
            new RenderArgs<BsonDocument>(
                BsonDocumentSerializer.Instance,
                BsonSerializer.SerializerRegistry));

    private static bool HasType(BsonValue actual, BsonValue type) =>
        type switch
        {
            BsonString { Value: "string" } => actual.IsString,
            BsonString { Value: "int" } => actual.IsInt32,
            BsonString { Value: "long" } => actual.IsInt64,
            _ => throw new NotSupportedException($"$type {type} in the fake collection."),
        };

    private static bool Matches(BsonDocument document, BsonDocument filter)
    {
        foreach (BsonElement element in filter)
        {
            if (element.Name == "$and")
            {
                if (!element.Value.AsBsonArray.All(clause => Matches(document, clause.AsBsonDocument)))
                {
                    return false;
                }

                continue;
            }

            if (!document.TryGetValue(element.Name, out BsonValue actual))
            {
                return false;
            }

            if (element.Value is BsonDocument operators &&
                operators.ElementCount > 0 &&
                operators.GetElement(0).Name.StartsWith('$'))
            {
                foreach (BsonElement condition in operators)
                {
                    bool satisfied = condition.Name switch
                    {
                        "$in" => condition.Value.AsBsonArray.Contains(actual),
                        "$gte" => actual.CompareTo(condition.Value) >= 0,
                        "$lte" => actual.CompareTo(condition.Value) <= 0,
                        "$eq" => actual == condition.Value,
                        "$type" => (condition.Value is BsonArray types ? types : new BsonArray { condition.Value })
                            .Any(type => HasType(actual, type)),
                        _ => throw new NotSupportedException($"{condition.Name} in the fake collection."),
                    };
                    if (!satisfied)
                    {
                        return false;
                    }
                }
            }
            else if (actual != element.Value)
            {
                return false;
            }
        }

        return true;
    }

    private static object FailedTask(Type returnType, Exception exception)
    {
        if (returnType == typeof(Task))
        {
            return Task.FromException(exception);
        }

        Type valueType = returnType.GenericTypeArguments[0];
        return typeof(Task).GetMethod(nameof(Task.FromException), 1, [typeof(Exception)])!
            .MakeGenericMethod(valueType)
            .Invoke(null, [exception])!;
    }
}

public class HistoryFakeDatabaseProxy : DispatchProxy
{
    public HistoryCollectionState State { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == "get_Client")
        {
            return HistoryFakeClientProxy.Create(State);
        }

        throw new NotSupportedException($"Unexpected database call: {targetMethod}");
    }

    public static IMongoDatabase Create(HistoryCollectionState state)
    {
        var database = DispatchProxy.Create<IMongoDatabase, HistoryFakeDatabaseProxy>();
        ((HistoryFakeDatabaseProxy)(object)database).State = state;
        return database;
    }
}

public class HistoryFakeClientProxy : DispatchProxy
{
    public HistoryCollectionState State { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == "StartSessionAsync")
        {
            var cancellationToken = args is [_, CancellationToken token] ? token : default;
            cancellationToken.ThrowIfCancellationRequested();
            State.OperationCount++;
            return Task.FromResult(HistoryFakeSessionProxy.Create(State));
        }

        throw new NotSupportedException($"Unexpected client call: {targetMethod}");
    }

    public static IMongoClient Create(HistoryCollectionState state)
    {
        var client = DispatchProxy.Create<IMongoClient, HistoryFakeClientProxy>();
        ((HistoryFakeClientProxy)(object)client).State = state;
        return client;
    }
}

/// <summary>
/// Approximates <c>WithTransactionAsync</c> against the shared in-memory state: callbacks are serialized (as a
/// write conflict on the counter would), and an exception rolls back only what the transaction itself inserted
/// and the counter changes it made, so documents added by a "concurrent writer" survive.
/// </summary>
public class HistoryFakeSessionProxy : DispatchProxy
{
    public HistoryCollectionState State { get; set; } = null!;

    public IClientSessionHandle Self { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod!.Name)
        {
            case "WithTransactionAsync":
                return typeof(HistoryFakeSessionProxy)
                    .GetMethod(nameof(RunAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
                    .MakeGenericMethod(targetMethod.GetGenericArguments()[0])
                    .Invoke(this, [args![0], args[2]]);
            case "AbortTransactionAsync":
                return Task.CompletedTask;
            case "Dispose":
                return null;
            default:
                throw new NotSupportedException($"Unexpected session call: {targetMethod}");
        }
    }

    private async Task<TResult> RunAsync<TResult>(
        Func<IClientSessionHandle, CancellationToken, Task<TResult>> callback,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (State.BeforeTransaction is { } before)
        {
            await before(cancellationToken).ConfigureAwait(false);
        }

        await State.TransactionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State.TransactionsUnsupportedException is { } unsupported)
            {
                throw unsupported;
            }

            Interlocked.Increment(ref State.TransactionAttempts);
            var log = new HistoryTransactionLog();
            State.CurrentTransaction = log;
            try
            {
                return await callback(Self, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await State.LockedAsync(() =>
                {
                    State.Documents.RemoveAll(d => log.InsertedIds.Contains(d["_id"]));
                    foreach (KeyValuePair<BsonValue, BsonDocument?> counter in log.CounterPreImages)
                    {
                        State.Documents.RemoveAll(d => d["_id"] == counter.Key);
                        if (counter.Value is not null)
                        {
                            State.Documents.Add(counter.Value);
                        }
                    }

                    return true;
                }).ConfigureAwait(false);
                throw;
            }
            finally
            {
                State.CurrentTransaction = null;
            }
        }
        finally
        {
            State.TransactionGate.Release();
        }
    }

    public static IClientSessionHandle Create(HistoryCollectionState state)
    {
        var session = DispatchProxy.Create<IClientSessionHandle, HistoryFakeSessionProxy>();
        var self = (HistoryFakeSessionProxy)(object)session;
        self.State = state;
        self.Self = session;
        return session;
    }
}

public class HistoryIndexManagerProxy : DispatchProxy
{
    public HistoryCollectionState State { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == "CreateManyAsync")
        {
            var models = ((IEnumerable<CreateIndexModel<BsonDocument>>)args![0]!).ToArray();
            State.CreatedIndexes.AddRange(models);
            return Task.FromResult<IEnumerable<string>>(
                models.Select(static model => model.Options.Name!));
        }

        if (targetMethod.Name == "ListAsync")
        {
            BsonDocument[] indexes = State.CreatedIndexes.Select(model =>
                new BsonDocument
                {
                    { "name", model.Options.Name },
                    {
                        "key",
                        model.Keys.Render(
                            new RenderArgs<BsonDocument>(
                                BsonDocumentSerializer.Instance,
                                BsonSerializer.SerializerRegistry))
                    },
                    { "unique", model.Options.Unique ?? false },
                    {
                        "partialFilterExpression",
                        model.Options.PartialFilterExpression is null
                            ? BsonNull.Value
                            : model.Options.PartialFilterExpression.Render(
                                new RenderArgs<BsonDocument>(
                                    BsonDocumentSerializer.Instance,
                                    BsonSerializer.SerializerRegistry))
                    },
                    {
                        "expireAfterSeconds",
                        model.Options.ExpireAfter is { } ttl
                            ? (BsonValue)ttl.TotalSeconds
                            : BsonNull.Value
                    },
                }).ToArray();
            return Task.FromResult<IAsyncCursor<BsonDocument>>(new HistoryCursor(indexes));
        }

        throw new NotSupportedException($"Unexpected index call: {targetMethod}");
    }
}

internal sealed class HistoryCursor(IReadOnlyList<BsonDocument> values) :
    IAsyncCursor<BsonDocument>
{
    private bool _moved;

    public IEnumerable<BsonDocument> Current { get; private set; } = [];

    public bool MoveNext(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Current = _moved ? [] : values;
        return !_moved && (_moved = true);
    }

    public Task<bool> MoveNextAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(MoveNext(cancellationToken));

    public void Dispose()
    {
    }
}

internal sealed class HistoryDeleteResult(long count, bool acknowledged = true) : DeleteResult
{
    public override bool IsAcknowledged => acknowledged;

    public override long DeletedCount => count;
}

/// <summary>
/// Tracks calls made to a <see cref="FakeMongoClientProxy"/>, used to prove a connection-string constructor
/// disposes its owned client if a step after client creation (for example resolving the database/collection)
/// throws.
/// </summary>
public sealed class FakeMongoClientState
{
    public Exception? GetDatabaseException { get; set; }

    public int DisposeCount { get; set; }
}

/// <summary>
/// A minimal <see cref="IMongoClient"/> test double built the same way as <see cref="HistoryCollectionProxy"/>: a
/// <see cref="DispatchProxy"/> only needs to handle the specific members exercised by production code
/// (<c>GetDatabase</c> and <c>Dispose</c>); every other member is intentionally unsupported.
/// </summary>
public class FakeMongoClientProxy : DispatchProxy
{
    public FakeMongoClientState State { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        string method = targetMethod!.Name;
        if (method == "GetDatabase")
        {
            if (State.GetDatabaseException is not null)
            {
                throw State.GetDatabaseException;
            }

            throw new NotSupportedException("Fake client requires a configured GetDatabaseException.");
        }

        if (method == "Dispose")
        {
            State.DisposeCount++;
            return null;
        }

        throw new NotSupportedException($"Unexpected client call: {targetMethod}");
    }

    public static IMongoClient Create(FakeMongoClientState state)
    {
        var client = DispatchProxy.Create<IMongoClient, FakeMongoClientProxy>();
        ((FakeMongoClientProxy)(object)client).State = state;
        return client;
    }
}
