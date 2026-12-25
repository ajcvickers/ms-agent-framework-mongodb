using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Internal;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

// Memory has no server doubles left: its behavior tests run on Atlas Local. This file (kept under its old name)
// holds only two helpers: RecordingEmbeddingGenerator, the embedding-model stand-in used by the Memory and EndToEnd
// tests, and ListCursor<T>, a cursor helper used by the Memory fault tests. RAG has its own
// copies of both in RAG/RAGTestSupport.cs, in its own namespace.

internal sealed class RecordingEmbeddingGenerator :
    IEmbeddingGenerator<string, Embedding<float>>
{
    public List<string[]> Calls { get; } = [];

    /// <summary>When set, the caller cancels this while the model works.</summary>
    public CancellationTokenSource? Cancel { get; set; }

    public TimeSpan Delay { get; set; }

    /// <summary>The clock <see cref="Delay"/> is measured on; null means the real clock.</summary>
    public TimeProvider? Clock { get; set; }

    /// <summary>
    /// When set, replaces the default vectors: the call is still recorded, then this returns (or throws) what the
    /// model would. For a model's wrong answers (a short batch, a wrong size, NaN) or its own failure.
    /// </summary>
    public Func<string[], GeneratedEmbeddings<Embedding<float>>>? Respond { get; set; }

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Cancel is not null)
        {
            Cancel.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (Delay > TimeSpan.Zero)
        {
            await (Clock ?? TimeProvider.System).DelayAsync(Delay, cancellationToken);
        }

        string[] inputs = values.ToArray();
        lock (Calls)
        {
            Calls.Add(inputs);
        }

        if (Respond is not null)
        {
            return Respond(inputs);
        }

        return new GeneratedEmbeddings<Embedding<float>>(
            inputs.Select(static value => new Embedding<float>(
                value.Contains("blue", StringComparison.OrdinalIgnoreCase)
                    ? new float[] { 1, 0, 0 }
                    : new float[] { 0, 1, 0 })));
    }

    /// <summary>The dimensions the model reports, whatever it returns. Null when it reports none.</summary>
    public int? ReportedDimensions { get; set; } = 3;

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(EmbeddingGeneratorMetadata)
            ? new EmbeddingGeneratorMetadata(defaultModelDimensions: ReportedDimensions)
            : null;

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
