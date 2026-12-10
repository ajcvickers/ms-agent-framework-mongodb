using MongoDB.Bson;
using MongoDB.Driver;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// Forwards every call to a real collection, and can fail, hang or hook the nth call to a named method. Unlike a
/// hand-written double, the data goes through a real server, so BSON encoding, unique indexes and transactions are
/// real; the injector only adds a failure the server can't produce (a write that commits and then reports a lost
/// reply, a call that never returns). Failures are injected on the task a collection method returns; an error raised
/// later while iterating a cursor is not injectable.
/// </summary>
public sealed class FaultInjector
{
    private readonly object _gate = new();
    private readonly List<Rule> _rules = [];
    private readonly List<string> _calls = [];
    private readonly Dictionary<string, int> _counts = [];
    private readonly Dictionary<(string Method, int Nth), TaskCompletionSource<bool>> _reached = [];

    private FaultInjector(IMongoCollection<BsonDocument> inner) => Collection = Wrap(inner);

    public static FaultInjector Over(IMongoCollection<BsonDocument> inner) => new(inner);

    public IMongoCollection<BsonDocument> Collection { get; }

    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (_gate)
            {
                return _calls.ToArray();
            }
        }
    }

    public int CallCount(string method)
    {
        lock (_gate)
        {
            return _counts.TryGetValue(method, out int count) ? count : 0;
        }
    }

    /// <summary>
    /// Completes when the <paramref name="nth"/> call to <paramref name="method"/> has started, before any rule for
    /// that call runs. Lets a test wait until a <see cref="Hang"/> holds the call before it moves a fake clock.
    /// </summary>
    public Task Reached(string method, int nth)
    {
        lock (_gate)
        {
            if (_counts.TryGetValue(method, out int count) && count >= nth)
            {
                return Task.CompletedTask;
            }

            if (!_reached.TryGetValue((method, nth), out TaskCompletionSource<bool>? reached))
            {
                reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _reached[(method, nth)] = reached;
            }

            return reached.Task;
        }
    }

    /// <summary>
    /// Waits, without moving any clock, until <paramref name="operation"/> has reached the <paramref name="nth"/> call
    /// to <paramref name="method"/> (where a <see cref="Hang"/> rule holds it), so the real server calls before it are
    /// never cut short by a fake-clock deadline. Fails if the operation ends first.
    /// </summary>
    public async Task WaitUntilReachedAsync(string method, int nth, Task operation)
    {
        Task reached = Reached(method, nth);
        Task<Task> first = Task.WhenAny(reached, operation);
        await HangGuard.WaitAsync(first, $"the operation to reach call {nth} to {method}");
        if (await first != reached)
        {
            await operation;
            Assert.Fail($"The operation completed before it reached call {nth} to {method}.");
        }
    }

    public FaultInjector FailBefore(string method, int nth, Exception exception) =>
        Add(new Rule(method, nth, Phase.Before, exception, null));

    public FaultInjector FailAfter(string method, int nth, Exception exception) =>
        Add(new Rule(method, nth, Phase.After, exception, null));

    public FaultInjector Hang(string method, int nth) =>
        Add(new Rule(method, nth, Phase.Hang, null, null));

    public FaultInjector OnCall(string method, int nth, Func<Task> hook) =>
        Add(new Rule(method, nth, Phase.Hook, null, hook));

    // One rule per call: a second rule for the same call would never run, so registering one is a test bug.
    private FaultInjector Add(Rule rule)
    {
        lock (_gate)
        {
            if (_rules.Exists(existing => existing.Method == rule.Method && existing.Nth == rule.Nth))
            {
                throw new InvalidOperationException(
                    $"Call {rule.Nth} to {rule.Method} already has a rule; only one rule per call can run.");
            }

            _rules.Add(rule);
        }

        return this;
    }

    private IMongoCollection<BsonDocument> Wrap(IMongoCollection<BsonDocument> inner)
    {
        IMongoCollection<BsonDocument> proxy =
            DispatchProxy.Create<IMongoCollection<BsonDocument>, FaultInjectingCollectionProxy>();
        var self = (FaultInjectingCollectionProxy)(object)proxy;
        self.Inner = inner;
        self.Injector = this;
        return proxy;
    }

    internal Rule? Record(string method)
    {
        Rule? rule;
        TaskCompletionSource<bool>? reached;
        lock (_gate)
        {
            _calls.Add(method);
            _counts.TryGetValue(method, out int previous);
            int count = previous + 1;
            _counts[method] = count;
            rule = _rules.Find(candidate => candidate.Method == method && candidate.Nth == count);
            if (_reached.TryGetValue((method, count), out reached))
            {
                _reached.Remove((method, count));
            }
        }

        reached?.TrySetResult(true);
        return rule;
    }

    internal IMongoCollection<BsonDocument> Rewrap(IMongoCollection<BsonDocument> inner) => Wrap(inner);

    internal enum Phase { Before, After, Hang, Hook }

    internal sealed record Rule(string Method, int Nth, Phase Phase, Exception? Exception, Func<Task>? Hook);
}

public class FaultInjectingCollectionProxy : DispatchProxy
{
    public IMongoCollection<BsonDocument> Inner { get; set; } = null!;

    internal FaultInjector Injector { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        MethodInfo method = targetMethod!;

        // WithReadPreference/WithReadConcern/WithWriteConcern return a derived collection; keep it behind the same
        // injector so rules and counts apply to it too.
        if (method.Name.StartsWith("With", StringComparison.Ordinal) &&
            method.ReturnType == typeof(IMongoCollection<BsonDocument>))
        {
            return Injector.Rewrap((IMongoCollection<BsonDocument>)Forward(method, args)!);
        }

        Type returnType = method.ReturnType;
        if (returnType == typeof(Task))
        {
            return RunAsync(method, args!);
        }

        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            return typeof(FaultInjectingCollectionProxy)
                .GetMethod(nameof(RunAsyncOf), BindingFlags.Instance | BindingFlags.NonPublic)!
                .MakeGenericMethod(returnType.GenericTypeArguments[0])
                .Invoke(this, [method, args]);
        }

        return Forward(method, args);
    }

    private async Task RunAsync(MethodInfo method, object?[] args)
    {
        FaultInjector.Rule? rule = Injector.Record(method.Name);
        await BeforeAsync(rule, args).ConfigureAwait(false);
        await ((Task)Forward(method, args)!).ConfigureAwait(false);
        After(rule);
    }

    private async Task<T> RunAsyncOf<T>(MethodInfo method, object?[] args)
    {
        FaultInjector.Rule? rule = Injector.Record(method.Name);
        await BeforeAsync(rule, args).ConfigureAwait(false);
        T result = await ((Task<T>)Forward(method, args)!).ConfigureAwait(false);
        After(rule);
        return result;
    }

    private static async Task BeforeAsync(FaultInjector.Rule? rule, object?[] args)
    {
        switch (rule?.Phase)
        {
            case FaultInjector.Phase.Before:
                throw rule.Exception!;
            case FaultInjector.Phase.Hang:
                CancellationToken token = args.OfType<CancellationToken>().LastOrDefault();
                if (!token.CanBeCanceled)
                {
                    // Without a token that can be cancelled the hang would never end, and nor would the test run.
                    throw new InvalidOperationException(
                        $"Hang on {rule.Method} needs a call with a cancellable CancellationToken; this call has none.");
                }

                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                break;
            case FaultInjector.Phase.Hook:
                await rule.Hook!().ConfigureAwait(false);
                break;
        }
    }

    private static void After(FaultInjector.Rule? rule)
    {
        if (rule?.Phase == FaultInjector.Phase.After)
        {
            throw rule.Exception!;
        }
    }

    private object? Forward(MethodInfo method, object?[]? args)
    {
        try
        {
            return method.Invoke(Inner, args);
        }
        catch (TargetInvocationException exception)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException!).Throw();
            throw;
        }
    }
}
