using System.Runtime.CompilerServices;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// The <see cref="FaultInjector"/> of an attachment store: forwards every call to a real store, and can fail, hang or hook
/// the nth call to a method (<c>SaveAsync</c>, <c>OpenReadAsync</c>, <c>DeleteAsync</c>, <c>ListAsync</c>). It stands for
/// an application's own store, a blob service say, which fails in ways GridFS cannot be made to. The files themselves go
/// through the real store, and no success is ever faked.
/// </summary>
internal sealed class AttachmentFaultInjector(MongoDBAttachmentStore inner) : MongoDBAttachmentStore
{
    private readonly object _gate = new();
    private readonly List<Rule> _rules = [];
    private readonly List<(string Method, string Key)> _calls = [];
    private readonly Dictionary<(string Method, int Nth), TaskCompletionSource<bool>> _reached = [];

    /// <summary>The keys the calls to <paramref name="method"/> were made with, in order.</summary>
    public IReadOnlyList<string> KeysOf(string method)
    {
        lock (_gate)
        {
            return _calls.Where(call => call.Method == method).Select(static call => call.Key).ToArray();
        }
    }

    /// <summary>The call fails before it reaches the real store.</summary>
    public AttachmentFaultInjector FailBefore(string method, int nth, Exception exception) =>
        Add(new Rule(method, nth, Before: _ => throw exception, After: null));

    /// <summary>The real store does what it was asked, and the call fails all the same.</summary>
    public AttachmentFaultInjector FailAfter(string method, int nth, Exception exception) =>
        Add(new Rule(method, nth, Before: null, After: () => throw exception));

    /// <summary>The call does not return until its token is cancelled.</summary>
    public AttachmentFaultInjector Hang(string method, int nth) =>
        Add(new Rule(method, nth, Before: static token => Task.Delay(Timeout.Infinite, token), After: null));

    /// <summary>Runs before the call reaches the real store.</summary>
    public AttachmentFaultInjector OnCall(string method, int nth, Func<Task> hook) =>
        Add(new Rule(method, nth, Before: _ => hook(), After: null));

    /// <summary>
    /// The stream of the nth <c>OpenReadAsync</c> gives some of the file and then fails. <paramref name="opened"/> runs once
    /// the file is open.
    /// </summary>
    public AttachmentFaultInjector FailWhileReading(int nth, Exception exception, Func<Task>? opened = null) =>
        Add(new Rule(nameof(OpenReadAsync), nth, Before: null, After: null, WhileReading: exception, Opened: opened));

    /// <summary>Completes when the nth call to the method has started.</summary>
    public async Task WaitUntilReachedAsync(string method, int nth, Task operation)
    {
        Task reached;
        lock (_gate)
        {
            reached = _calls.Count(call => call.Method == method) >= nth
                ? Task.CompletedTask
                : Signal(method, nth).Task;
        }

        Task<Task> first = Task.WhenAny(reached, operation);
        await HangGuard.WaitAsync(first, $"the operation to reach call {nth} to {method}");
        if (await first != reached)
        {
            await operation;
            Assert.Fail($"The operation completed before it reached call {nth} to {method}.");
        }
    }

    public override async Task SaveAsync(
        string key, ReadOnlyMemory<byte> content, string mediaType, CancellationToken cancellationToken = default)
    {
        Rule? rule = await StartAsync(nameof(SaveAsync), key, cancellationToken);
        await inner.SaveAsync(key, content, mediaType, cancellationToken);
        rule?.After?.Invoke();
    }

    public override async Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        Rule? rule = await StartAsync(nameof(OpenReadAsync), key, cancellationToken);
        Stream? stream = await inner.OpenReadAsync(key, cancellationToken);
        rule?.After?.Invoke();
        if (rule?.Opened is { } opened)
        {
            await opened();
        }

        return rule?.WhileReading is { } failure ? new BreakingStream(stream!, failure) : stream;
    }

    public override async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        Rule? rule = await StartAsync(nameof(DeleteAsync), key, cancellationToken);
        await inner.DeleteAsync(key, cancellationToken);
        rule?.After?.Invoke();
    }

    public override async IAsyncEnumerable<string> ListAsync(
        string keyPrefix, DateTimeOffset savedBefore, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Rule? rule = await StartAsync(nameof(ListAsync), keyPrefix, cancellationToken);
        await foreach (string key in inner.ListAsync(keyPrefix, savedBefore, cancellationToken))
        {
            yield return key;
        }

        rule?.After?.Invoke();
    }

    internal override Task EnsureAsync(CancellationToken cancellationToken) => inner.EnsureAsync(cancellationToken);

    internal override Task ValidateAsync(CancellationToken cancellationToken) => inner.ValidateAsync(cancellationToken);

    internal override Task DeleteIncompleteAsync(DateTimeOffset startedBefore, CancellationToken cancellationToken) =>
        inner.DeleteIncompleteAsync(startedBefore, cancellationToken);

    private AttachmentFaultInjector Add(Rule rule)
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

    private async Task<Rule?> StartAsync(string method, string key, CancellationToken cancellationToken)
    {
        Rule? rule;
        TaskCompletionSource<bool> reached;
        lock (_gate)
        {
            _calls.Add((method, key));
            int nth = _calls.Count(call => call.Method == method);
            rule = _rules.Find(candidate => candidate.Method == method && candidate.Nth == nth);
            reached = Signal(method, nth);
        }

        reached.TrySetResult(true);
        if (rule?.Before is { } before)
        {
            await before(cancellationToken);
        }

        return rule;
    }

    private TaskCompletionSource<bool> Signal(string method, int nth)
    {
        if (!_reached.TryGetValue((method, nth), out TaskCompletionSource<bool>? signal))
        {
            signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _reached[(method, nth)] = signal;
        }

        return signal;
    }

    private sealed record Rule(
        string Method,
        int Nth,
        Func<CancellationToken, Task>? Before,
        Action? After,
        Exception? WhileReading = null,
        Func<Task>? Opened = null);

    // Gives the first bytes of the file, then fails, as a connection that breaks does.
    private sealed class BreakingStream(Stream inner, Exception failure) : Stream
    {
        private bool _started;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_started)
            {
                throw failure;
            }

            _started = true;
            return inner.Read(buffer, offset, Math.Min(count, 100));
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
