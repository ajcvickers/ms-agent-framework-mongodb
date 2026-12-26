namespace MongoDB.AgentFramework.Samples.Ingestion;

/// <summary>
/// The production <see cref="IChildChunkSearcher"/> implementation: a thin adapter over the runtime
/// <see cref="MongoDBRetriever"/>, reusing its public <see cref="MongoDBRetriever.SearchAsync"/> seam exactly as
/// direct RAG retrieval does. The wrapped provider must already be configured (via
/// <see cref="MongoDBRetrieverOptions.MandatoryFilter"/>) to constrain retrieval to authorized child records --
/// this adapter performs no additional filtering of its own.
/// </summary>
public sealed class MongoDBRetrieverChildChunkSearcher : IChildChunkSearcher
{
    private readonly MongoDBRetriever _provider;

    /// <summary>
    /// Initializes an adapter over an injected, already-configured provider.
    /// </summary>
    /// <param name="provider">
    /// A provider whose options already constrain <see cref="MongoDBRetrieverOptions.MandatoryFilter"/> to
    /// authorized child records (for example <c>record_type == "child"</c> AND the caller's tenant).
    /// </param>
    public MongoDBRetrieverChildChunkSearcher(MongoDBRetriever provider)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<MongoDBSearchResult>> SearchAsync(
        string query,
        CancellationToken cancellationToken = default) =>
        _provider.SearchAsync(query, cancellationToken);
}
