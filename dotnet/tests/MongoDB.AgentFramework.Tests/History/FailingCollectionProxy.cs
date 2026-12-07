using MongoDB.Bson;
using MongoDB.Driver;
using System.Reflection;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// Forwards every call to a real collection, but fails the Nth <c>InsertManyAsync</c> call after forwarding it.
/// Unlike <c>HistoryCollectionProxy</c> the data goes through a real server, so BSON encoding, unique indexes and
/// transactions are real. Failing after the forward proves an abort rolls back inserted documents and the counter.
/// </summary>
public class FailingCollectionProxy : DispatchProxy
{
    private IMongoCollection<BsonDocument> _inner = null!;
    private int _failOnInsertMany;
    private int _insertManyCalls;

    public static IMongoCollection<BsonDocument> Create(
        IMongoCollection<BsonDocument> inner,
        int failOnInsertMany = 1)
    {
        IMongoCollection<BsonDocument> proxy =
            DispatchProxy.Create<IMongoCollection<BsonDocument>, FailingCollectionProxy>();
        var self = (FailingCollectionProxy)(object)proxy;
        self._inner = inner;
        self._failOnInsertMany = failOnInsertMany;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name is "WithReadPreference" or "WithWriteConcern")
        {
            return this;
        }

        object? result;
        try
        {
            result = targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException exception)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException!).Throw();
            throw;
        }

        if (targetMethod.Name == "InsertManyAsync" &&
            Interlocked.Increment(ref _insertManyCalls) == _failOnInsertMany)
        {
            return FailAfterAsync((Task)result!);
        }

        return result;
    }

    private static async Task FailAfterAsync(Task inner)
    {
        await inner.ConfigureAwait(false);
        throw new MongoClientException("injected network failure");
    }
}
