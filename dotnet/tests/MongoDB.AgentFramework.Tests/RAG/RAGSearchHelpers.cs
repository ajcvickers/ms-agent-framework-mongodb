using System.Diagnostics;
using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>Polling and wire-inspection helpers for real-server RAG tests.</summary>
internal static class RAGSearchHelpers
{
    /// <summary>How often <see cref="SearchUntilCountAsync"/> searches again.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    // xUnit cancels it when the test times out, so that a poll does not go on against a database that is gone.
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>
    /// Searches on the real clock until a search returns exactly <paramref name="expected"/> results and that set (the
    /// ids in order) is the same on two consecutive polls, then returns it. The settle is exact only for a count that
    /// can only grow towards <paramref name="expected"/>, such as documents all seeded before the index existed (the
    /// first full answer is the final one); a test that writes after the index is queryable, or whose count can shrink,
    /// should assert on a single search instead. An <paramref name="expected"/> of 0 settles trivially (two consecutive
    /// empty polls prove nothing about an index that is behind), so pair it with a control, see
    /// <see cref="EmptyProofAsync"/>. Throws <see cref="TimeoutException"/> naming the last count
    /// seen when <paramref name="deadline"/> passes first.
    /// </summary>
    public static async Task<IReadOnlyList<MongoDBSearchResult>> SearchUntilCountAsync(
        MongoDBRetriever provider,
        string query,
        int expected,
        TimeSpan deadline)
    {
        var waited = Stopwatch.StartNew();
        string[]? previous = null;
        int lastCount = -1;
        while (true)
        {
            IReadOnlyList<MongoDBSearchResult> results = await provider.SearchAsync(query, Token);
            string[] ids = results.Select(result => result.Id).ToArray();
            lastCount = ids.Length;
            if (ids.Length == expected)
            {
                if (previous is not null && previous.SequenceEqual(ids))
                {
                    return results;
                }

                previous = ids;
            }
            else
            {
                previous = null;
            }

            if (waited.Elapsed >= deadline)
            {
                throw new TimeoutException(
                    $"A search for '{query}' did not settle on {expected} result(s) within {deadline.TotalSeconds:0.#} s " +
                    $"(last count {lastCount}).");
            }

            await Task.Delay(PollInterval, Token);
        }
    }

    /// <summary>
    /// Searches on the real clock until a search throws <typeparamref name="TException"/> and returns it. For stored
    /// documents the provider can't map: until the index has caught up a search returns nothing, so the first search
    /// may be empty; any other exception fails at once. Throws <see cref="TimeoutException"/> when
    /// <paramref name="deadline"/> passes first.
    /// </summary>
    public static async Task<TException> SearchUntilThrowsAsync<TException>(
        MongoDBRetriever provider,
        string query,
        TimeSpan deadline)
        where TException : Exception
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await provider.SearchAsync(query, Token);
            }
            catch (TException exception)
            {
                return exception;
            }

            if (waited.Elapsed >= deadline)
            {
                throw new TimeoutException(
                    $"A search for '{query}' did not throw {typeof(TException).Name} within {deadline.TotalSeconds:0.#} s.");
            }

            await Task.Delay(PollInterval, Token);
        }
    }

    /// <summary>
    /// Proves an empty result is genuine and not an index that is merely behind: first a control search, one the same
    /// index must answer with <paramref name="controlExpected"/> results (through <paramref name="controlProvider"/>, or
    /// <paramref name="provider"/> when null), is polled to its settled answer with
    /// <see cref="SearchUntilCountAsync"/>; then <paramref name="emptyQuery"/> on <paramref name="provider"/> must return
    /// nothing. The control document must have been seeded before the index existed, like any
    /// <see cref="SearchUntilCountAsync"/> caller's.
    /// </summary>
    public static async Task EmptyProofAsync(
        MongoDBRetriever provider,
        string emptyQuery,
        string controlQuery,
        int controlExpected,
        TimeSpan deadline,
        MongoDBRetriever? controlProvider = null)
    {
        IReadOnlyList<MongoDBSearchResult> control =
            await SearchUntilCountAsync(controlProvider ?? provider, controlQuery, controlExpected, deadline);
        Assert.NotEmpty(control);
        Assert.Empty(await provider.SearchAsync(emptyQuery));
    }

    /// <summary>The real <c>listSearchIndexes</c> documents of <paramref name="collection"/>.</summary>
    public static async Task<List<BsonDocument>> ListIndexesAsync(IMongoCollection<BsonDocument> collection) =>
        await (await collection.SearchIndexes.ListAsync(cancellationToken: Token)).ToListAsync(Token);

    /// <summary>
    /// Polls the real index listing on the real clock until <paramref name="name"/> is listed (and, when
    /// <paramref name="queryable"/>, reports <c>queryable: true</c>); returns that listing entry. Bounded by
    /// <paramref name="deadline"/>, which throws <see cref="TimeoutException"/>. Atlas Local lists a new index at once
    /// as PENDING and makes it queryable within about 0.1 to 1 s.
    /// </summary>
    public static async Task<BsonDocument> WaitForIndexAsync(
        IMongoCollection<BsonDocument> collection,
        string name,
        bool queryable,
        TimeSpan deadline)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            BsonDocument? index = (await ListIndexesAsync(collection))
                .FirstOrDefault(candidate => candidate.GetValue("name", BsonNull.Value) == name);
            if (index is not null && (!queryable || index.GetValue("queryable", false).ToBoolean()))
            {
                return index;
            }

            if (waited.Elapsed >= deadline)
            {
                throw new TimeoutException(
                    $"Search index '{name}' was not {(queryable ? "queryable" : "listed")} within {deadline.TotalSeconds:0.#} s.");
            }

            await Task.Delay(PollInterval, Token);
        }
    }

    /// <summary>
    /// Creates the indexes these definitions describe, for a test that needs other names, fields or filters than a
    /// component's options give, and waits until each is queryable. A null definition creates no index of that kind.
    /// </summary>
    internal static async Task ProvisionAsync(
        IMongoCollection<BsonDocument> collection,
        MongoDBVectorSearchIndexDefinition? vector,
        MongoDBSearchIndexDefinition? search,
        TimeSpan deadline)
    {
        var models = new List<CreateSearchIndexModel>(2);
        if (vector is not null)
        {
            models.Add(new(
                vector.IndexName, SearchIndexType.VectorSearch, VectorSearchIndexEquivalence.BuildDefinition(vector)));
        }

        if (search is not null)
        {
            models.Add(new(search.IndexName, SearchIndexType.Search, SearchIndexEquivalence.BuildDefinition(search)));
        }

        foreach (CreateSearchIndexModel model in models)
        {
            await MongoDBSearchIndexes.CreateAsync(collection, model, static exception => exception, default);
        }

        foreach (CreateSearchIndexModel model in models)
        {
            await WaitForIndexAsync(collection, model.Name, queryable: true, deadline);
        }
    }

    /// <summary>Polls the real index listing until <paramref name="name"/> is no longer listed (bounded).</summary>
    public static async Task WaitForIndexAbsentAsync(
        IMongoCollection<BsonDocument> collection,
        string name,
        TimeSpan deadline)
    {
        var waited = Stopwatch.StartNew();
        while ((await ListIndexesAsync(collection)).Any(index => index.GetValue("name", BsonNull.Value) == name))
        {
            if (waited.Elapsed >= deadline)
            {
                throw new TimeoutException($"Search index '{name}' was still listed after {deadline.TotalSeconds:0.#} s.");
            }

            await Task.Delay(PollInterval, Token);
        }
    }

    /// <summary>
    /// The pipeline stages of the last <c>aggregate</c> command <paramref name="recorder"/> saw. Fails when none was
    /// recorded.
    /// </summary>
    public static IReadOnlyList<BsonDocument> AggregateStages(CommandRecorder recorder)
    {
        IReadOnlyList<string> commands = recorder.Commands;
        IReadOnlyList<BsonDocument> documents = recorder.Documents;
        for (int index = commands.Count - 1; index >= 0; index--)
        {
            if (commands[index] == "aggregate")
            {
                return documents[index]["pipeline"].AsBsonArray.Select(stage => stage.AsBsonDocument).ToList();
            }
        }

        throw new Xunit.Sdk.XunitException("No aggregate command was recorded.");
    }
}
