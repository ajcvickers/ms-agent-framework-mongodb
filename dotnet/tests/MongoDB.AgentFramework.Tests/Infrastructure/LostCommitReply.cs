using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;
using System.Reflection;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// Wraps a real collection so its transaction commits on the server but the caller sees a connection failure, as
/// if the commit reply were lost. Or the transaction runs again after it committed, as the driver has it do when the answer to
/// a commit says that it may be retried from the start.
/// </summary>
public static class LostCommitReply
{
    internal static IMongoCollection<BsonDocument> Wrap(IMongoCollection<BsonDocument> inner, bool runAgain = false)
    {
        IMongoCollection<BsonDocument> collection =
            DispatchProxy.Create<IMongoCollection<BsonDocument>, LostCommitCollectionProxy>();
        ((LostCommitCollectionProxy)(object)collection).Inner = inner;
        ((LostCommitCollectionProxy)(object)collection).RunAgain = runAgain;
        return collection;
    }

    public class LostCommitCollectionProxy : DispatchProxy
    {
        public IMongoCollection<BsonDocument> Inner { get; set; } = null!;

        public bool RunAgain { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name.StartsWith("With", StringComparison.Ordinal) &&
                targetMethod.ReturnType == typeof(IMongoCollection<BsonDocument>))
            {
                // Every derived collection (read preference, read concern, write concern) keeps its settings and stays wrapped.
                return Wrap((IMongoCollection<BsonDocument>)Forward(Inner, targetMethod, args)!, RunAgain);
            }

            switch (targetMethod.Name)
            {
                case "get_Database":
                    IMongoDatabase database = DispatchProxy.Create<IMongoDatabase, LostCommitDatabaseProxy>();
                    ((LostCommitDatabaseProxy)(object)database).Inner = Inner.Database;
                    ((LostCommitDatabaseProxy)(object)database).RunAgain = RunAgain;
                    return database;
                default:
                    return Forward(Inner, targetMethod, args);
            }
        }
    }

    public class LostCommitDatabaseProxy : DispatchProxy
    {
        public IMongoDatabase Inner { get; set; } = null!;

        public bool RunAgain { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == "get_Client")
            {
                IMongoClient client = DispatchProxy.Create<IMongoClient, LostCommitClientProxy>();
                ((LostCommitClientProxy)(object)client).Inner = Inner.Client;
                ((LostCommitClientProxy)(object)client).RunAgain = RunAgain;
                return client;
            }

            return Forward(Inner, targetMethod, args);
        }
    }

    public class LostCommitClientProxy : DispatchProxy
    {
        public IMongoClient Inner { get; set; } = null!;

        public bool RunAgain { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == "StartSessionAsync")
            {
                return WrapSessionAsync((Task<IClientSessionHandle>)Forward(Inner, targetMethod, args)!, RunAgain);
            }

            return Forward(Inner, targetMethod, args);
        }

        private static async Task<IClientSessionHandle> WrapSessionAsync(Task<IClientSessionHandle> inner, bool runAgain)
        {
            IClientSessionHandle real = await inner.ConfigureAwait(false);
            IClientSessionHandle session = DispatchProxy.Create<IClientSessionHandle, LostCommitSessionProxy>();
            ((LostCommitSessionProxy)(object)session).Inner = real;
            ((LostCommitSessionProxy)(object)session).RunAgain = runAgain;
            return session;
        }
    }

    public class LostCommitSessionProxy : DispatchProxy
    {
        public IClientSessionHandle Inner { get; set; } = null!;

        public bool RunAgain { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            object? result = Forward(Inner, targetMethod!, args);
            if (targetMethod!.Name != "WithTransactionAsync")
            {
                return result;
            }

            MethodInfo method = typeof(LostCommitSessionProxy)
                .GetMethod(RunAgain ? nameof(RunAgainAfterAsync) : nameof(ThrowAfterAsync), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(targetMethod.GetGenericArguments()[0]);
            return RunAgain
                ? method.Invoke(null, [result, () => Forward(Inner, targetMethod, args)])
                : method.Invoke(null, [result]);
        }

        private static async Task<TResult> RunAgainAfterAsync<TResult>(Task<TResult> committed, Func<object?> run)
        {
            await committed.ConfigureAwait(false);
            return await ((Task<TResult>)run()!).ConfigureAwait(false);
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
