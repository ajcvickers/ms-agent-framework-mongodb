using MongoDB.Bson;
using MongoDB.Driver;
using System.Runtime.CompilerServices;

namespace MongoDB.AgentFramework;

/// <summary>
/// Lists what Memory recalled and RAG retrieved while it is open, for an application that shows what an answer came from.
/// </summary>
/// <remarks>
/// <para>
/// Start one before running the agent, read it after the run, and dispose it. It follows the asynchronous flow of the code
/// that started it, so a provider that serves every user reports a run's searches to that run's report and to no other,
/// including the searches the model asks for as tool calls. Start it in the method that runs the agent, or in one that
/// calls that method: a report that an <see langword="async"/> helper starts and returns collects nothing for its caller.
/// An iterator, a method with <see langword="yield"/>, loses it at the first one, and with it the searches the model asks for:
/// read the agent's updates through <see cref="Follow"/> there.
/// </para>
/// <para>
/// A search is listed once it has completed, with the results its caller got. A search that failed is not listed. Reports
/// can be nested, and a search is listed in every one that is open around it. Queries and results are what users said and
/// what is stored: handle them as such.
/// </para>
/// </remarks>
public sealed class MongoDBRunReport : IDisposable
{
    private static readonly AsyncLocal<OpenReport?> Current = new();

    private readonly object _gate = new();
    private readonly List<MongoDBMemoryRecall> _memoryRecalls = [];
    private readonly List<MongoDBRetrieval> _retrievals = [];
    private readonly OpenReport? _outer;
    private volatile bool _disposed;

    private MongoDBRunReport(OpenReport? outer) => _outer = outer;

    /// <summary>Gets the Memory searches, in the order they completed.</summary>
    public IReadOnlyList<MongoDBMemoryRecall> MemoryRecalls => Snapshot(_memoryRecalls);

    /// <summary>Gets the RAG searches, in the order they completed.</summary>
    public IReadOnlyList<MongoDBRetrieval> Retrievals => Snapshot(_retrievals);

    /// <summary>Opens a report on the searches made from here on.</summary>
    public static MongoDBRunReport Start()
    {
        OpenReport? open = Current.Value;
        while (open is { Report._disposed: true })
        {
            open = open.Around;
        }

        var report = new MongoDBRunReport(open);
        Current.Value = new(report, open);
        return report;
    }

    /// <summary>
    /// Passes on the items of a stream, such as an agent's updates, and lists the searches made while they are read. A method
    /// with <see langword="yield"/> needs it, because .NET forgets there after each one which report is open. So does a method
    /// that got the report from an <see langword="async"/> helper. Elsewhere it changes nothing.
    /// </summary>
    /// <example>
    /// <code>
    /// using MongoDBRunReport report = MongoDBRunReport.Start();
    /// await foreach (AgentResponseUpdate update in report.Follow(agent.RunStreamingAsync(question, session)))
    /// {
    ///     yield return update.Text;
    /// }
    /// </code>
    /// </example>
    /// <param name="stream">What to read. It must not have started yet.</param>
    /// <param name="cancellationToken">Cancels the reading.</param>
    public IAsyncEnumerable<T> Follow<T>(IAsyncEnumerable<T> stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return FollowCoreAsync(stream, cancellationToken);
    }

    private async IAsyncEnumerable<T> FollowCoreAsync<T>(
        IAsyncEnumerable<T> stream, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Before the enumerator too: a stream may start its work when it is asked for one.
        OpenHere();
        await using ConfiguredCancelableAsyncEnumerable<T>.Enumerator items =
            stream.WithCancellation(cancellationToken).ConfigureAwait(false).GetAsyncEnumerator();
        while (true)
        {
            // Each step starts with the reports that its caller has open, and this one need not be among them.
            OpenHere();
            if (!await items.MoveNextAsync())
            {
                yield break;
            }

            yield return items.Current;
        }
    }

    private void OpenHere()
    {
        if (!OpenReports().Contains(this))
        {
            Current.Value = new(this, Current.Value);
        }
    }

    /// <summary>
    /// The reports a search is listed in: those open here, and those that were open where each of them was started, which an
    /// iterator loses as it does the report itself.
    /// </summary>
    private static HashSet<MongoDBRunReport> OpenReports()
    {
        var reports = new HashSet<MongoDBRunReport>();
        Add(Current.Value);
        return reports;

        void Add(OpenReport? open)
        {
            for (; open is not null; open = open.Around)
            {
                if (reports.Add(open.Report))
                {
                    Add(open.Report._outer);
                }
            }
        }
    }

    /// <summary>Closes the report. It lists nothing more, and can still be read.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        if (Current.Value?.Report == this)
        {
            Current.Value = _outer;
        }
    }

    internal static async Task<IReadOnlyList<MongoDBMemorySearchResult>> ReportMemoryAsync(
        string query, Task<IReadOnlyList<MongoDBMemorySearchResult>> search)
    {
        IReadOnlyList<MongoDBMemorySearchResult> results = await search.ConfigureAwait(false);
        AddMemoryRecall(query, results);
        return results;
    }

    internal static void AddMemoryRecall(string query, IReadOnlyList<MongoDBMemorySearchResult> results)
    {
        if (Current.Value is null)
        {
            return;
        }

        var recall = new MongoDBMemoryRecall { Query = query, Results = [.. results] };
        foreach (MongoDBRunReport report in OpenReports())
        {
            report.Add(report._memoryRecalls, recall);
        }
    }

    internal static async Task<IReadOnlyList<MongoDBSearchResult>> ReportRetrievalAsync(
        IMongoCollection<BsonDocument> collection,
        MongoDBSearchMode searchMode,
        string query,
        Task<IReadOnlyList<MongoDBSearchResult>> search)
    {
        IReadOnlyList<MongoDBSearchResult> results = await search.ConfigureAwait(false);
        if (Current.Value is not null)
        {
            var retrieval = new MongoDBRetrieval
            {
                CollectionName = collection.CollectionNamespace.CollectionName,
                SearchMode = searchMode,
                Query = query,
                Results = [.. results],
            };
            foreach (MongoDBRunReport report in OpenReports())
            {
                report.Add(report._retrievals, retrieval);
            }
        }

        return results;
    }

    /// <summary>An open report and what was open around it.</summary>
    private sealed record OpenReport(MongoDBRunReport Report, OpenReport? Around);

    private void Add<T>(List<T> list, T item)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                list.Add(item);
            }
        }
    }

    private IReadOnlyList<T> Snapshot<T>(List<T> list)
    {
        lock (_gate)
        {
            return [.. list];
        }
    }
}

/// <summary>A Memory search that a <see cref="MongoDBRunReport"/> lists.</summary>
public sealed record MongoDBMemoryRecall
{
    /// <summary>Gets the text that was searched for.</summary>
    public required string Query { get; init; }

    /// <summary>
    /// Gets what the search returned, best first. For the search a run makes before calling the model these are the
    /// memories given to the model: without those below <see cref="MongoDBMemoryProviderOptions.MinScore"/> and without
    /// repeats of the same words.
    /// </summary>
    public required IReadOnlyList<MongoDBMemorySearchResult> Results { get; init; }
}

/// <summary>A RAG search that a <see cref="MongoDBRunReport"/> lists.</summary>
public sealed record MongoDBRetrieval
{
    /// <summary>Gets the name of the collection that was searched.</summary>
    public required string CollectionName { get; init; }

    /// <summary>Gets how it was searched, which says what the scores mean.</summary>
    public required MongoDBSearchMode SearchMode { get; init; }

    /// <summary>Gets the text that was searched for.</summary>
    public required string Query { get; init; }

    /// <summary>Gets what the search returned, best first.</summary>
    public required IReadOnlyList<MongoDBSearchResult> Results { get; init; }
}
