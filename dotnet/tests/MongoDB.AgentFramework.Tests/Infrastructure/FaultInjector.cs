using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Search;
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
        Add(new Rule(method, nth, Phase.Before, exception, null, null));

    public FaultInjector FailAfter(string method, int nth, Exception exception) =>
        Add(new Rule(method, nth, Phase.After, exception, null, null));

    public FaultInjector Hang(string method, int nth) =>
        Add(new Rule(method, nth, Phase.Hang, null, null, null));

    public FaultInjector OnCall(string method, int nth, Func<Task> hook) =>
        Add(new Rule(method, nth, Phase.Hook, null, _ => hook(), null));

    /// <summary>Like <see cref="OnCall(string, int, Func{Task})"/>, with the arguments of the call that is about to be forwarded.</summary>
    public FaultInjector OnCall(string method, int nth, Func<object?[], Task> hook) =>
        Add(new Rule(method, nth, Phase.Hook, null, hook, null));

    /// <summary>
    /// Runs <paramref name="hook"/> after the real server completed the call and before the call returns, for
    /// example to cancel a token while the write has succeeded and nothing is committed yet. An exception from the
    /// hook fails the call; what the server did stays.
    /// </summary>
    public FaultInjector OnCallCompleted(string method, int nth, Func<Task> hook) =>
        Add(new Rule(method, nth, Phase.Completed, null, _ => hook(), null));

    /// <summary>Like <see cref="OnCallCompleted(string, int, Func{Task})"/>, with the arguments of the call that completed.</summary>
    public FaultInjector OnCallCompleted(string method, int nth, Func<object?[], Task> hook) =>
        Add(new Rule(method, nth, Phase.Completed, null, hook, null));

    /// <summary>
    /// Forwards the call to the real server, then returns <paramref name="replace"/>(result) to the caller. For a
    /// result the server can't be made to produce, such as an unacknowledged <see cref="DeleteResult"/>.
    /// </summary>
    public FaultInjector ReplaceResult<T>(string method, int nth, Func<T, T> replace) =>
        Add(new Rule(method, nth, Phase.Replace, null, null, result => replace((T)result!)));

    /// <summary>
    /// Like <see cref="ReplaceResult{T}(string, int, Func{T, T})"/>, and also runs <paramref name="onCall"/> with the
    /// arguments of the call before it is forwarded (a call has one rule, so this is how a test both observes a call's
    /// token or arguments and replaces its result).
    /// </summary>
    public FaultInjector ReplaceResult<T>(string method, int nth, Func<object?[], Task> onCall, Func<T, T> replace) =>
        Add(new Rule(method, nth, Phase.Replace, null, onCall, result => replace((T)result!)));

    /// <summary>
    /// Like <see cref="ReplaceResult{T}"/>, for call <paramref name="fromNth"/> and every later call to
    /// <paramref name="method"/>.
    /// </summary>
    public FaultInjector ReplaceResultFromCall<T>(string method, int fromNth, Func<T, T> replace) =>
        Add(new Rule(method, fromNth, Phase.Replace, null, null, result => replace((T)result!), FromNth: true));

    // One rule per call: a second rule for the same call would never run, so registering one is a test bug.
    private FaultInjector Add(Rule rule)
    {
        lock (_gate)
        {
            if (_rules.Exists(existing => existing.Method == rule.Method && Overlaps(existing, rule)))
            {
                throw new InvalidOperationException(
                    rule.FromNth
                        ? $"The rule from call {rule.Nth} onward to {rule.Method} overlaps an existing rule; only one rule per call can run."
                        : $"Call {rule.Nth} to {rule.Method} already has a rule; only one rule per call can run.");
            }

            _rules.Add(rule);
        }

        return this;
    }

    // An exact rule covers one call; a FromNth rule covers its call and every later one.
    private static bool Overlaps(Rule existing, Rule added) =>
        (existing.FromNth, added.FromNth) switch
        {
            (false, false) => existing.Nth == added.Nth,
            (true, false) => added.Nth >= existing.Nth,
            (false, true) => existing.Nth >= added.Nth,
            _ => true,
        };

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
            rule = _rules.Find(candidate => candidate.Method == method &&
                (candidate.FromNth ? count >= candidate.Nth : candidate.Nth == count));
            if (_reached.TryGetValue((method, count), out reached))
            {
                _reached.Remove((method, count));
            }
        }

        reached?.TrySetResult(true);
        return rule;
    }

    internal IMongoSearchIndexManager WrapSearchIndexes(IMongoSearchIndexManager inner)
    {
        IMongoSearchIndexManager proxy =
            DispatchProxy.Create<IMongoSearchIndexManager, FaultInjectingSearchIndexManagerProxy>();
        var self = (FaultInjectingSearchIndexManagerProxy)(object)proxy;
        self.Inner = inner;
        self.Injector = this;
        return proxy;
    }

    internal IMongoDatabase WrapDatabase(IMongoDatabase inner)
    {
        IMongoDatabase proxy = DispatchProxy.Create<IMongoDatabase, FaultInjectingDatabaseProxy>();
        var self = (FaultInjectingDatabaseProxy)(object)proxy;
        self.Inner = inner;
        self.Injector = this;
        return proxy;
    }

    internal IMongoCollection<BsonDocument> Rewrap(IMongoCollection<BsonDocument> inner) => Wrap(inner);

    internal enum Phase { Before, After, Hang, Hook, Completed, Replace }

    internal sealed record Rule(
        string Method,
        int Nth,
        Phase Phase,
        Exception? Exception,
        Func<object?[], Task>? Hook,
        Func<object?, object?>? Replace,
        bool FromNth = false);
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
            return Injector.Rewrap((IMongoCollection<BsonDocument>)Forward(Inner, method, args)!);
        }

        if (method.Name == "get_SearchIndexes")
        {
            return Injector.WrapSearchIndexes((IMongoSearchIndexManager)Forward(Inner, method, args)!);
        }

        if (method.Name == "get_Database")
        {
            return Injector.WrapDatabase((IMongoDatabase)Forward(Inner, method, args)!);
        }

        return Run(Inner, Injector, string.Empty, method, args);
    }

    internal static object? Run(object inner, FaultInjector injector, string methodPrefix, MethodInfo method, object?[]? args)
    {
        Type returnType = method.ReturnType;
        if (returnType == typeof(Task))
        {
            return RunAsync(inner, injector, methodPrefix, method, args!);
        }

        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            return typeof(FaultInjectingCollectionProxy)
                .GetMethod(nameof(RunAsyncOf), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(returnType.GenericTypeArguments[0])
                .Invoke(null, [inner, injector, methodPrefix, method, args]);
        }

        return Forward(inner, method, args);
    }

    private static async Task RunAsync(object inner, FaultInjector injector, string methodPrefix, MethodInfo method, object?[] args)
    {
        FaultInjector.Rule? rule = injector.Record(methodPrefix + method.Name);
        await BeforeAsync(rule, args).ConfigureAwait(false);
        await ((Task)Forward(inner, method, args)!).ConfigureAwait(false);
        if (rule?.Phase == FaultInjector.Phase.Replace)
        {
            throw new InvalidOperationException(
                $"ReplaceResult on {rule.Method} needs a call that returns a result; this call returns none.");
        }

        await AfterAsync(rule, args).ConfigureAwait(false);
    }

    private static async Task<T> RunAsyncOf<T>(object inner, FaultInjector injector, string methodPrefix, MethodInfo method, object?[] args)
    {
        FaultInjector.Rule? rule = injector.Record(methodPrefix + method.Name);
        await BeforeAsync(rule, args).ConfigureAwait(false);
        T result = await ((Task<T>)Forward(inner, method, args)!).ConfigureAwait(false);
        await AfterAsync(rule, args).ConfigureAwait(false);
        return rule?.Phase == FaultInjector.Phase.Replace ? (T)rule.Replace!(result)! : result;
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
                await rule.Hook!(args).ConfigureAwait(false);
                break;
            case FaultInjector.Phase.Replace when rule.Hook is not null:
                await rule.Hook(args).ConfigureAwait(false);
                break;
        }
    }

    private static async Task AfterAsync(FaultInjector.Rule? rule, object?[] args)
    {
        switch (rule?.Phase)
        {
            case FaultInjector.Phase.After:
                throw rule.Exception!;
            case FaultInjector.Phase.Completed:
                await rule.Hook!(args).ConfigureAwait(false);
                break;
        }
    }

    private static object? Forward(object inner, MethodInfo method, object?[]? args)
    {
        try
        {
            return method.Invoke(inner, args);
        }
        catch (TargetInvocationException exception)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException!).Throw();
            throw;
        }
    }
}

public class FaultInjectingSearchIndexManagerProxy : DispatchProxy
{
    public IMongoSearchIndexManager Inner { get; set; } = null!;

    internal FaultInjector Injector { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        FaultInjectingCollectionProxy.Run(Inner, Injector, "SearchIndexes.", targetMethod!, args);
}

public class FaultInjectingDatabaseProxy : DispatchProxy
{
    public IMongoDatabase Inner { get; set; } = null!;

    internal FaultInjector Injector { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        FaultInjectingCollectionProxy.Run(Inner, Injector, "Database.", targetMethod!, args);
}
