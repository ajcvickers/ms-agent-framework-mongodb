using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Internal;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

// RAG test support. RAG has no server doubles left except RerankDoubles.cs (Atlas Local rejects $rerank, R-050); its
// behavior tests run on Atlas Local. What remains here is not a server double: RecordingEmbeddingGenerator (the
// embedding-model stand-in), ListCursor<T> (a cursor helper used by the rerank double and the fault tests), and
// SingleUseFieldNames (a list that throws when enumerated too often, for the construction-lifecycle tests).

internal sealed class RecordingEmbeddingGenerator :
    IEmbeddingGenerator<string, Embedding<float>>
{
    public List<string[]> Calls { get; } = [];

    /// <summary>How many <see cref="GenerateAsync"/> calls have started (before any cancellation, failure or delay).</summary>
    public int Started => Volatile.Read(ref _started);

    private int _started;

    /// <summary>When set, the caller cancels this while the model works.</summary>
    public CancellationTokenSource? Cancel { get; set; }

    public TimeSpan Delay { get; set; }

    /// <summary>The clock <see cref="Delay"/> is measured on; null means the real clock.</summary>
    public TimeProvider? Clock { get; set; }

    public int Dimensions { get; set; } = 3;

    public Func<string, float[]>? EmbeddingFactory { get; set; }

    public Exception? FailWith { get; set; }

    public int ReturnedVectorCount { get; set; } = -1;

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _started);
        cancellationToken.ThrowIfCancellationRequested();
        if (Cancel is not null)
        {
            Cancel.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (FailWith is { } failure)
        {
            throw failure;
        }

        if (Delay > TimeSpan.Zero)
        {
            await (Clock ?? TimeProvider.System).DelayAsync(Delay, cancellationToken);
        }

        string[] inputs = values.ToArray();
        Calls.Add(inputs);
        int count = ReturnedVectorCount >= 0 ? ReturnedVectorCount : inputs.Length;
        return new GeneratedEmbeddings<Embedding<float>>(
            Enumerable.Range(0, count).Select(index => new Embedding<float>(
                EmbeddingFactory is not null && index < inputs.Length
                    ? EmbeddingFactory(inputs[index])
                    : Enumerable.Repeat(0.1f, Dimensions).ToArray())));
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

internal sealed class ListCursor<T>(IReadOnlyList<T> values) : IAsyncCursor<T>
{
    private bool _moved;

    public IEnumerable<T> Current { get; private set; } = [];

    public bool MoveNext(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_moved)
        {
            Current = [];
            return false;
        }

        _moved = true;
        Current = values;
        return true;
    }

    public Task<bool> MoveNextAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(MoveNext(cancellationToken));

    public void Dispose()
    {
    }
}

/// <summary>
/// An <see cref="IReadOnlyList{T}"/> that tolerates only a bounded number of enumerations before throwing,
/// simulating a caller-controlled collection that changes shape or becomes invalid across repeated reads. Used to
/// prove that construction never enumerates an options list a second time after an owned client already exists.
/// </summary>
internal sealed class SingleUseFieldNames(IReadOnlyList<string> values, int toleratedEnumerations) :
    IReadOnlyList<string>
{
    private int _enumerations;

    public int Count => values.Count;

    public string this[int index] => values[index];

    public IEnumerator<string> GetEnumerator()
    {
        _enumerations++;
        if (_enumerations > toleratedEnumerations)
        {
            throw new InvalidOperationException(
                $"This list was enumerated more than the tolerated {toleratedEnumerations} time(s).");
        }

        return values.GetEnumerator();
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
