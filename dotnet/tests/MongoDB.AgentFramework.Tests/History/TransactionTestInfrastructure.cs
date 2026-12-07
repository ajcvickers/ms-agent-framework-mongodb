using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Configuration;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Events;
using MongoDB.Driver.Core.Servers;
using System.Net;
using System.Reflection;

namespace MongoDB.AgentFramework.Tests.History;

internal static class TransactionTestInfrastructure
{
    /// <summary>A duplicate-key <see cref="MongoBulkWriteException{TDocument}"/> as <c>InsertMany</c> throws it.</summary>
    internal static MongoBulkWriteException<BsonDocument> BulkDuplicateKey(string index = "_id_")
    {
        // BulkWriteError has no public constructor.
        ConstructorInfo constructor = typeof(BulkWriteError).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            [typeof(int), typeof(ServerErrorCategory), typeof(int), typeof(string), typeof(BsonDocument)],
            modifiers: null)
            ?? throw new InvalidOperationException("MongoDB.Driver changed BulkWriteError's internal constructor.");
        var error = (BulkWriteError)constructor.Invoke(
            [0, ServerErrorCategory.DuplicateKey, 11000, $"E11000 duplicate key error collection: test.chat_history index: {index} dup key: {{ }}", new BsonDocument()]);
        return new MongoBulkWriteException<BsonDocument>(
            new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            new BulkWriteResult<BsonDocument>.Unacknowledged(1, []),
            [error],
            writeConcernError: null!,
            unprocessedRequests: []);
    }

    /// <summary>
    /// A client with its own cluster and server-session pool (the application name is part of the driver's cluster
    /// key), as another application instance would have. Clients built from identical settings share one pool, so a
    /// "separate" client of that kind would reuse a stranded server session, whose next transaction number aborts the
    /// stranded transaction and hides the bug.
    /// </summary>
    internal static MongoClient UnsharedClient(bool strictApi = false)
    {
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(MongoTestEnvironment.Uri);
        settings.ApplicationName = "app-" + Guid.NewGuid().ToString("N");
        if (strictApi)
        {
            // killSessions is not part of Stable API version 1.
            settings.ServerApi = new ServerApi(ServerApiVersion.V1, strict: true);
        }

        return new MongoClient(settings);
    }

    /// <summary>A client whose command-started events are recorded, for counting round trips.</summary>
    internal static MongoClient CreateRecordingClient(string uri, CommandRecorder recorder)
    {
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(uri);
        settings.ClusterConfigurator = builder => builder.Subscribe<CommandStartedEvent>(recorder.Record);
        return new MongoClient(settings);
    }
}

internal sealed class CommandRecorder
{
    private readonly List<string> _commands = [];
    private readonly List<BsonDocument> _documents = [];

    public string? DatabaseName { get; set; }

    public IReadOnlyList<string> Commands
    {
        get
        {
            lock (_commands)
            {
                return _commands.ToArray();
            }
        }
    }

    /// <summary>The command documents, in the order <see cref="Commands"/> names them.</summary>
    public IReadOnlyList<BsonDocument> Documents
    {
        get
        {
            lock (_commands)
            {
                return _documents.ToArray();
            }
        }
    }

    public void Clear()
    {
        lock (_commands)
        {
            _commands.Clear();
            _documents.Clear();
        }
    }

    public void Record(CommandStartedEvent started)
    {
        // commitTransaction and abortTransaction go to the admin database.
        bool relevant = started.CommandName is "commitTransaction" or "abortTransaction" ||
            (DatabaseName is not null && started.DatabaseNamespace.DatabaseName == DatabaseName);
        if (!relevant)
        {
            return;
        }

        lock (_commands)
        {
            _commands.Add(started.CommandName);
            _documents.Add(started.Command.DeepClone().AsBsonDocument);
        }
    }
}

/// <summary>Hooks <c>Task</c>- and <c>Task&lt;T&gt;</c>-returning collection calls; every other call passes through.</summary>
public class InterceptingCollectionProxy : DispatchProxy
{
    private IMongoCollection<BsonDocument> _inner = null!;
    private Func<string, object?[], Task>? _before;
    private Func<string, object?[], Task>? _after;

    public static IMongoCollection<BsonDocument> Create(
        IMongoCollection<BsonDocument> inner,
        Func<string, object?[], Task>? after = null,
        Func<string, object?[], Task>? before = null)
    {
        IMongoCollection<BsonDocument> proxy =
            DispatchProxy.Create<IMongoCollection<BsonDocument>, InterceptingCollectionProxy>();
        var self = (InterceptingCollectionProxy)(object)proxy;
        self._inner = inner;
        self._after = after;
        self._before = before;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name is "WithReadPreference" or "WithWriteConcern")
        {
            return this;
        }

        Type returnType = targetMethod.ReturnType;
        if (returnType == typeof(Task))
        {
            return InterceptAsync(targetMethod, args!);
        }

        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            return typeof(InterceptingCollectionProxy)
                .GetMethod(nameof(InterceptResultAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
                .MakeGenericMethod(returnType.GenericTypeArguments[0])
                .Invoke(this, [targetMethod, args]);
        }

        return Forward(targetMethod, args);
    }

    private async Task<T> InterceptResultAsync<T>(MethodInfo method, object?[] args)
    {
        if (_before is not null)
        {
            await _before(method.Name, args).ConfigureAwait(false);
        }

        T result = await ((Task<T>)Forward(method, args)!).ConfigureAwait(false);
        if (_after is not null)
        {
            await _after(method.Name, args).ConfigureAwait(false);
        }

        return result;
    }

    private async Task InterceptAsync(MethodInfo method, object?[] args)
    {
        if (_before is not null)
        {
            await _before(method.Name, args).ConfigureAwait(false);
        }

        await ((Task)Forward(method, args)!).ConfigureAwait(false);
        if (_after is not null)
        {
            await _after(method.Name, args).ConfigureAwait(false);
        }
    }

    private object? Forward(MethodInfo method, object?[]? args)
    {
        try
        {
            return method.Invoke(_inner, args);
        }
        catch (TargetInvocationException exception)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException!).Throw();
            throw;
        }
    }
}

/// <summary>
/// Wraps a real collection so its transaction commits on the server but the caller sees a connection failure, as
/// if the commit reply were lost.
/// </summary>
public static class LostCommitReply
{
    internal static IMongoCollection<BsonDocument> Wrap(IMongoCollection<BsonDocument> inner)
    {
        IMongoCollection<BsonDocument> collection =
            DispatchProxy.Create<IMongoCollection<BsonDocument>, LostCommitCollectionProxy>();
        ((LostCommitCollectionProxy)(object)collection).Inner = inner;
        return collection;
    }

    public class LostCommitCollectionProxy : DispatchProxy
    {
        public IMongoCollection<BsonDocument> Inner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case "WithReadPreference":
                case "WithWriteConcern":
                    return this;
                case "get_Database":
                    IMongoDatabase database = DispatchProxy.Create<IMongoDatabase, LostCommitDatabaseProxy>();
                    ((LostCommitDatabaseProxy)(object)database).Inner = Inner.Database;
                    return database;
                default:
                    return Forward(Inner, targetMethod, args);
            }
        }
    }

    public class LostCommitDatabaseProxy : DispatchProxy
    {
        public IMongoDatabase Inner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == "get_Client")
            {
                IMongoClient client = DispatchProxy.Create<IMongoClient, LostCommitClientProxy>();
                ((LostCommitClientProxy)(object)client).Inner = Inner.Client;
                return client;
            }

            return Forward(Inner, targetMethod, args);
        }
    }

    public class LostCommitClientProxy : DispatchProxy
    {
        public IMongoClient Inner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == "StartSessionAsync")
            {
                return WrapSessionAsync((Task<IClientSessionHandle>)Forward(Inner, targetMethod, args)!);
            }

            return Forward(Inner, targetMethod, args);
        }

        private static async Task<IClientSessionHandle> WrapSessionAsync(Task<IClientSessionHandle> inner)
        {
            IClientSessionHandle real = await inner.ConfigureAwait(false);
            IClientSessionHandle session = DispatchProxy.Create<IClientSessionHandle, LostCommitSessionProxy>();
            ((LostCommitSessionProxy)(object)session).Inner = real;
            return session;
        }
    }

    public class LostCommitSessionProxy : DispatchProxy
    {
        public IClientSessionHandle Inner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            object? result = Forward(Inner, targetMethod!, args);
            if (targetMethod!.Name != "WithTransactionAsync")
            {
                return result;
            }

            return typeof(LostCommitSessionProxy)
                .GetMethod(nameof(ThrowAfterAsync), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(targetMethod.GetGenericArguments()[0])
                .Invoke(null, [result]);
        }

        private static async Task<TResult> ThrowAfterAsync<TResult>(Task<TResult> committed)
        {
            await committed.ConfigureAwait(false);
            throw new MongoConnectionException(
                new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
                "commit reply lost");
        }
    }

    private static object? Forward(object target, MethodInfo method, object?[]? args)
    {
        try
        {
            return method.Invoke(target, args);
        }
        catch (TargetInvocationException exception)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException!).Throw();
            throw;
        }
    }
}
