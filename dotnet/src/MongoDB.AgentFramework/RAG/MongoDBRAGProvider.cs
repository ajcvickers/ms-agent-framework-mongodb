using System.Globalization;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Driver;

namespace MongoDB.AgentFramework;

/// <summary>
/// Executes direct MongoDB RAG retrieval (<see cref="MongoDBSearchMode.VectorAnn"/>,
/// <see cref="MongoDBSearchMode.VectorEnn"/>, <see cref="MongoDBSearchMode.FullText"/>, and
/// <see cref="MongoDBSearchMode.HybridRrf"/>) through the public
/// <see cref="SearchAsync(string, CancellationToken)"/> seam. Authorization and multitenancy are expressed entirely
/// through the immutable <see cref="MongoDBRAGProviderOptions.MandatoryFilter"/>, translated into every active
/// retrieval branch, independently for each of <see cref="MongoDBSearchMode.HybridRrf"/>'s two input branches;
/// there is no separate scope/state concept as in <see cref="MongoDBMemoryProvider"/> because RAG retrieval is
/// read-only and stateless per call.
/// </summary>
public sealed class MongoDBRAGProvider : IAsyncDisposable
{
    /// <summary>
    /// How long a successful <see cref="ValidateSearchIndexAsync"/> result is trusted before the next call
    /// re-inspects the index, bounding repeated-call cost (rag.md's cacheable-detection requirement) without
    /// letting a caller-invoked health check ever go permanently stale.
    /// </summary>
    private static readonly TimeSpan SearchIndexValidationCacheDuration = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a successful <see cref="ValidateHybridSearchCapabilityAsync"/> result is trusted before the next
    /// call re-inspects the server version and both indexes, mirroring
    /// <see cref="SearchIndexValidationCacheDuration"/>'s "no forced extra round trip per query" design.
    /// </summary>
    private static readonly TimeSpan HybridCapabilityValidationCacheDuration = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How much of a text the framework's provider searches for. About a quarter as many tokens in English, and about as
    /// many in Chinese: within the usual 8,192 of an embedding model either way.
    /// </summary>
    private const int MaxSearchTextLength = 4_000;

    /// <summary>
    /// How long a successful <see cref="ValidateRerankCapabilityAsync"/> result is trusted, mirroring
    /// <see cref="HybridCapabilityValidationCacheDuration"/>'s "no forced extra round trip per query" design for
    /// the <c>$rerank</c> server-version gate.
    /// </summary>
    private static readonly TimeSpan RerankCapabilityValidationCacheDuration = TimeSpan.FromSeconds(30);

    /// <summary>The minimum MongoDB server major version that supports the <c>$rankFusion</c> aggregation stage.</summary>
    private const int MinimumHybridServerMajorVersion = 8;

    /// <summary>
    /// The minimum MongoDB server major version that supports the native <c>$rerank</c> aggregation stage, per
    /// the Atlas Native Reranking requirements (MongoDB 9.0+, Atlas-only with Native Reranking enabled in
    /// Project Settings).
    /// </summary>
    private const int MinimumRerankServerMajorVersion = 9;

    private const int ProblemNone = 0;
    private const int ProblemMissing = 1;
    private const int ProblemNotQueryable = 2;
    private const int ProblemFailed = 3;

    // The last problem DiagnoseEmptySearch warned about per index kind (ProblemNone once the index was seen healthy).
    private int _diagnosedVectorProblem;
    private int _diagnosedSearchProblem;

    private readonly IMongoCollection<BsonDocument> _collection;
    private readonly IEmbeddingGenerator<string, Embedding<float>>? _embeddingGenerator;
    private readonly MongoDBRAGProviderOptions _options;
    private readonly int _vectorDimensions;
    private readonly OwnedResource<IMongoClient>? _client;
    private readonly ILogger<MongoDBRAGProvider> _logger;
    private (DateTimeOffset ValidatedAt, bool RequireReady)? _searchIndexValidation;
    private HybridValidation? _hybridCapabilityValidation;

    /// <summary>What a Hybrid check asks of the state of both indexes, from least to most.</summary>
    private enum IndexReadiness
    {
        None,

        /// <summary>The index answers searches. It also does while a newer version of it is being built.</summary>
        Queryable,
        Ready,
    }

    // A class, so that concurrent searches read and write it whole.
    private sealed record HybridValidation(DateTimeOffset ValidatedAt, IndexReadiness Readiness);
    private DateTimeOffset? _rerankCapabilityValidatedAt;

    /// <summary>
    /// Test-only seam controlling the clock behind this provider's <c>RetrievalTimeout</c> deadline and its
    /// bounded Search-index, Hybrid and rerank capability caches; defaults to <see cref="TimeProvider.System"/>
    /// and is never part of the public construction surface.
    /// </summary>
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>Creates a provider over an injected database, which remains caller-owned.</summary>
    public MongoDBRAGProvider(
        IMongoDatabase database,
        string collectionName,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        int vectorDimensions,
        MongoDBRAGProviderOptions options,
        ILogger<MongoDBRAGProvider>? logger = null)
        : this(
            (database ?? throw new ArgumentNullException(nameof(database)))
                .GetCollection<BsonDocument>(
                    MongoDBRAGProviderOptions.RequireText(collectionName, nameof(collectionName))),
            embeddingGenerator,
            vectorDimensions,
            options,
            logger)
    {
    }

    /// <summary>Creates a provider over an injected collection, which remains caller-owned.</summary>
    public MongoDBRAGProvider(
        IMongoCollection<BsonDocument> collection,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        int vectorDimensions,
        MongoDBRAGProviderOptions options,
        ILogger<MongoDBRAGProvider>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Copy();
        EmbeddingValidator.ValidateDimensions(vectorDimensions);

        _collection = collection ?? throw new ArgumentNullException(nameof(collection));
        _embeddingGenerator = embeddingGenerator ??
            throw new ArgumentNullException(nameof(embeddingGenerator));
        _vectorDimensions = vectorDimensions;
        _logger = logger ?? NullLogger<MongoDBRAGProvider>.Instance;
    }

    /// <summary>
    /// Wraps an <see cref="MongoDBRAGProviderOptions"/> value already known to be a validated, independent
    /// snapshot (produced by a single <see cref="MongoDBRAGProviderOptions.Copy"/> call). It exists purely to give
    /// the "already validated, do not copy again" core constructors a distinct parameter type from the public
    /// collection constructors, which must still validate and copy caller-supplied options themselves; it carries
    /// no behavior of its own.
    /// </summary>
    private readonly record struct ValidatedOptions(MongoDBRAGProviderOptions Value);

    /// <summary>
    /// Core constructor for the connection-string-owned-client family only: unlike every other constructor,
    /// <paramref name="options"/> here is already a validated, independent snapshot (produced by
    /// <see cref="Connect"/> before the owned client was created), so this does not call
    /// <see cref="MongoDBRAGProviderOptions.Copy"/> again. A second call would re-enumerate any caller-controlled
    /// <see cref="IReadOnlyList{T}"/> option value (for example <see cref="MongoDBRAGProviderOptions.MetadataFieldNames"/>)
    /// after the client already exists; if that second enumeration ever threw, the owned client would leak, since
    /// no <see cref="MongoDBRAGProvider"/> instance would ever exist to dispose it. <see cref="ValidatedOptions"/>
    /// exists purely so this overload cannot be confused with (or accidentally called in place of) the public
    /// collection constructor above, which must copy caller-supplied options itself.
    /// </summary>
    private MongoDBRAGProvider(
        IMongoCollection<BsonDocument> collection,
        ValidatedOptions options,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        int vectorDimensions,
        ILogger<MongoDBRAGProvider>? logger)
    {
        _options = options.Value;
        _collection = collection ?? throw new ArgumentNullException(nameof(collection));
        _embeddingGenerator = embeddingGenerator ??
            throw new ArgumentNullException(nameof(embeddingGenerator));
        _vectorDimensions = vectorDimensions;
        _logger = logger ?? NullLogger<MongoDBRAGProvider>.Instance;
    }

    /// <summary>Creates a provider over an injected client, which remains caller-owned.</summary>
    public MongoDBRAGProvider(
        IMongoClient client,
        string databaseName,
        string collectionName,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        int vectorDimensions,
        MongoDBRAGProviderOptions options,
        ILogger<MongoDBRAGProvider>? logger = null)
        : this(
            (client ?? throw new ArgumentNullException(nameof(client))).GetDatabase(
                MongoDBRAGProviderOptions.RequireText(databaseName, nameof(databaseName))),
            collectionName,
            embeddingGenerator,
            vectorDimensions,
            options,
            logger)
    {
    }

    /// <summary>Creates a provider-owned client from a connection string.</summary>
    public MongoDBRAGProvider(
        string connectionString,
        string databaseName,
        string collectionName,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        int vectorDimensions,
        MongoDBRAGProviderOptions options,
        ILogger<MongoDBRAGProvider>? logger = null)
        : this(
            connectionString,
            databaseName,
            collectionName,
            embeddingGenerator,
            vectorDimensions,
            options,
            logger,
            clientFactory: null)
    {
    }

    /// <summary>
    /// Test-only seam mirroring <see cref="MongoClientFactory.FromConnectionString"/>'s existing
    /// <c>clientFactory</c> override. It exists solely so tests can substitute the underlying
    /// <see cref="IMongoClient"/> and prove that a validation/construction failure occurring after the owned
    /// client is created still disposes it; it is internal because it is not part of the public surface.
    /// </summary>
    internal MongoDBRAGProvider(
        string connectionString,
        string databaseName,
        string collectionName,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        int vectorDimensions,
        MongoDBRAGProviderOptions options,
        ILogger<MongoDBRAGProvider>? logger,
        Func<string, IMongoClient>? clientFactory)
        : this(
            Connect(
                connectionString,
                databaseName,
                collectionName,
                embeddingGenerator,
                vectorDimensions,
                options,
                clientFactory),
            embeddingGenerator,
            vectorDimensions,
            logger)
    {
    }

    private MongoDBRAGProvider(
        (OwnedResource<IMongoClient> Client, IMongoCollection<BsonDocument> Collection, MongoDBRAGProviderOptions Options) connected,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        int vectorDimensions,
        ILogger<MongoDBRAGProvider>? logger)
        : this(connected.Collection, new ValidatedOptions(connected.Options), embeddingGenerator, vectorDimensions, logger)
    {
        _client = connected.Client;
    }

    /// <summary>
    /// Creates a <see cref="MongoDBSearchMode.FullText"/>-only provider over an injected database, which remains
    /// caller-owned. This overload accepts no embedding generator or vector dimensions: unlike the vector-family
    /// constructors, it never embeds a query, so a caller that only needs <see cref="MongoDBSearchMode.FullText"/>
    /// retrieval is not required to supply an <see cref="IEmbeddingGenerator{TInput,TEmbedding}"/> it would never
    /// use. <paramref name="options"/> must configure <see cref="MongoDBSearchMode.FullText"/>.
    /// </summary>
    /// <exception cref="MongoDBConfigurationException">
    /// <paramref name="options"/> configures a mode other than <see cref="MongoDBSearchMode.FullText"/>.
    /// </exception>
    public MongoDBRAGProvider(
        IMongoDatabase database,
        string collectionName,
        MongoDBRAGProviderOptions options,
        ILogger<MongoDBRAGProvider>? logger = null)
        : this(
            (database ?? throw new ArgumentNullException(nameof(database)))
                .GetCollection<BsonDocument>(
                    MongoDBRAGProviderOptions.RequireText(collectionName, nameof(collectionName))),
            options,
            logger)
    {
    }

    /// <summary>
    /// Creates a <see cref="MongoDBSearchMode.FullText"/>-only provider over an injected collection, which remains
    /// caller-owned. See the database-constructor overload's remarks for why this family accepts no embedding
    /// generator or vector dimensions.
    /// </summary>
    /// <exception cref="MongoDBConfigurationException">
    /// <paramref name="options"/> configures a mode other than <see cref="MongoDBSearchMode.FullText"/>.
    /// </exception>
    public MongoDBRAGProvider(
        IMongoCollection<BsonDocument> collection,
        MongoDBRAGProviderOptions options,
        ILogger<MongoDBRAGProvider>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Copy();
        RequireFullTextOnlyConstructionMode(_options.SearchMode);

        _collection = collection ?? throw new ArgumentNullException(nameof(collection));
        _embeddingGenerator = null;
        _vectorDimensions = 0;
        _logger = logger ?? NullLogger<MongoDBRAGProvider>.Instance;
    }

    /// <summary>
    /// The <see cref="MongoDBSearchMode.FullText"/>-only analogue of the vector family's <c>ValidatedOptions</c>
    /// core constructor; see its remarks for why this does not call <see cref="MongoDBRAGProviderOptions.Copy"/>.
    /// </summary>
    private MongoDBRAGProvider(
        IMongoCollection<BsonDocument> collection,
        ValidatedOptions options,
        ILogger<MongoDBRAGProvider>? logger)
    {
        _options = options.Value;
        _collection = collection ?? throw new ArgumentNullException(nameof(collection));
        _embeddingGenerator = null;
        _vectorDimensions = 0;
        _logger = logger ?? NullLogger<MongoDBRAGProvider>.Instance;
    }

    /// <summary>
    /// Creates a <see cref="MongoDBSearchMode.FullText"/>-only provider over an injected client, which remains
    /// caller-owned. See the database-constructor overload's remarks for why this family accepts no embedding
    /// generator or vector dimensions.
    /// </summary>
    /// <exception cref="MongoDBConfigurationException">
    /// <paramref name="options"/> configures a mode other than <see cref="MongoDBSearchMode.FullText"/>.
    /// </exception>
    public MongoDBRAGProvider(
        IMongoClient client,
        string databaseName,
        string collectionName,
        MongoDBRAGProviderOptions options,
        ILogger<MongoDBRAGProvider>? logger = null)
        : this(
            (client ?? throw new ArgumentNullException(nameof(client))).GetDatabase(
                MongoDBRAGProviderOptions.RequireText(databaseName, nameof(databaseName))),
            collectionName,
            options,
            logger)
    {
    }

    /// <summary>
    /// Creates a <see cref="MongoDBSearchMode.FullText"/>-only provider-owned client from a connection string. See
    /// the database-constructor overload's remarks for why this family accepts no embedding generator or vector
    /// dimensions.
    /// </summary>
    /// <exception cref="MongoDBConfigurationException">
    /// <paramref name="options"/> configures a mode other than <see cref="MongoDBSearchMode.FullText"/>.
    /// </exception>
    public MongoDBRAGProvider(
        string connectionString,
        string databaseName,
        string collectionName,
        MongoDBRAGProviderOptions options,
        ILogger<MongoDBRAGProvider>? logger = null)
        : this(connectionString, databaseName, collectionName, options, logger, clientFactory: null)
    {
    }

    /// <summary>
    /// Test-only <see cref="MongoDBSearchMode.FullText"/>-only seam mirroring the vector-family internal
    /// connection-string constructor's <c>clientFactory</c> override; see its remarks for why it exists.
    /// </summary>
    internal MongoDBRAGProvider(
        string connectionString,
        string databaseName,
        string collectionName,
        MongoDBRAGProviderOptions options,
        ILogger<MongoDBRAGProvider>? logger,
        Func<string, IMongoClient>? clientFactory)
        : this(
            ConnectFullTextOnly(connectionString, databaseName, collectionName, options, clientFactory),
            logger)
    {
    }

    private MongoDBRAGProvider(
        (OwnedResource<IMongoClient> Client, IMongoCollection<BsonDocument> Collection, MongoDBRAGProviderOptions Options) connected,
        ILogger<MongoDBRAGProvider>? logger)
        : this(connected.Collection, new ValidatedOptions(connected.Options), logger)
    {
        _client = connected.Client;
    }

    /// <summary>
    /// Validates every argument that does not require a MongoDB client first, producing a single validated,
    /// independent <paramref name="options"/> snapshot via <see cref="MongoDBRAGProviderOptions.Copy"/> — entirely
    /// before this creates a client. The tuple-connected core constructor threads that snapshot through
    /// unmodified and never calls <c>Copy()</c>/<c>Validate()</c> a second time, so a caller-controlled
    /// <see cref="IReadOnlyList{T}"/> option value can never be enumerated again after the client already exists;
    /// if it threw only on a later enumeration, the owned client would otherwise leak, since no
    /// <see cref="MongoDBRAGProvider"/> instance would ever exist to dispose it. If resolving the
    /// database/collection afterward throws, the client is disposed here before rethrowing, since no
    /// <see cref="MongoDBRAGProvider"/> instance will ever exist to do it.
    /// </summary>
    private static (OwnedResource<IMongoClient> Client, IMongoCollection<BsonDocument> Collection, MongoDBRAGProviderOptions Options) Connect(
        string connectionString,
        string databaseName,
        string collectionName,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        int vectorDimensions,
        MongoDBRAGProviderOptions options,
        Func<string, IMongoClient>? clientFactory)
    {
        ArgumentNullException.ThrowIfNull(options);
        MongoDBRAGProviderOptions snapshot = options.Copy();
        EmbeddingValidator.ValidateDimensions(vectorDimensions);
        ArgumentNullException.ThrowIfNull(embeddingGenerator);
        (OwnedResource<IMongoClient> client, IMongoCollection<BsonDocument> collection) =
            ConnectClient(connectionString, databaseName, collectionName, clientFactory);
        return (client, collection, snapshot);
    }

    /// <summary>
    /// The <see cref="MongoDBSearchMode.FullText"/>-only analogue of <see cref="Connect"/>: it produces a single
    /// validated <paramref name="options"/> snapshot and requires <see cref="MongoDBSearchMode.FullText"/> — since
    /// this family accepts no embedding generator to validate — before creating a client, with the same
    /// single-snapshot and client-disposal-on-later-failure guarantees.
    /// </summary>
    private static (OwnedResource<IMongoClient> Client, IMongoCollection<BsonDocument> Collection, MongoDBRAGProviderOptions Options) ConnectFullTextOnly(
        string connectionString,
        string databaseName,
        string collectionName,
        MongoDBRAGProviderOptions options,
        Func<string, IMongoClient>? clientFactory)
    {
        ArgumentNullException.ThrowIfNull(options);
        MongoDBRAGProviderOptions snapshot = options.Copy();
        RequireFullTextOnlyConstructionMode(snapshot.SearchMode);
        (OwnedResource<IMongoClient> client, IMongoCollection<BsonDocument> collection) =
            ConnectClient(connectionString, databaseName, collectionName, clientFactory);
        return (client, collection, snapshot);
    }

    private static (OwnedResource<IMongoClient> Client, IMongoCollection<BsonDocument> Collection) ConnectClient(
        string connectionString,
        string databaseName,
        string collectionName,
        Func<string, IMongoClient>? clientFactory)
    {
        string validDatabaseName = MongoDBRAGProviderOptions.RequireText(databaseName, nameof(databaseName));
        string validCollectionName = MongoDBRAGProviderOptions.RequireText(collectionName, nameof(collectionName));

        OwnedResource<IMongoClient> client = MongoClientFactory.FromConnectionString(
            connectionString,
            clientFactory);
        try
        {
            IMongoCollection<BsonDocument> collection = client.Value
                .GetDatabase(validDatabaseName)
                .GetCollection<BsonDocument>(validCollectionName);
            return (client, collection);
        }
        catch
        {
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    /// <summary>
    /// Guards the <see cref="MongoDBSearchMode.FullText"/>-only constructor family: since it accepts no embedding
    /// generator or vector dimensions, any other configured mode would be silently unusable at search time, so
    /// this fails fast and actionably at construction instead.
    /// </summary>
    private static void RequireFullTextOnlyConstructionMode(MongoDBSearchMode mode)
    {
        if (mode != MongoDBSearchMode.FullText)
        {
            throw new MongoDBConfigurationException(
                $"This constructor overload does not accept an embedding generator, so it only supports " +
                $"'{MongoDBSearchMode.FullText}'; configured mode was '{mode}'. Use a constructor overload that " +
                "accepts an embedding generator and vector dimensions for modes that require vector search.");
        }
    }


    /// <summary>Gets whether the provider owns its MongoDB client.</summary>
    public bool OwnsClient => _client?.OwnsValue is true;

    /// <summary>
    /// The Vector Search index definition Hybrid's vector branch and <see cref="ValidateHybridSearchCapabilityAsync"/>
    /// validate against -- similarity is intentionally not compared (see <see cref="MongoDBVectorSearchIndexDefinition.Similarity"/>'s
    /// remarks) because <c>$rankFusion</c> combines rank order across branches rather than raw similarity scores.
    /// Not valid to evaluate for a <see cref="MongoDBSearchMode.FullText"/>-only constructed provider (<see cref="_vectorDimensions"/>
    /// is <c>0</c> in that case); every caller must call <see cref="RequireHybridCapabilityMode"/> first, which
    /// rejects that construction mode before this is ever evaluated.
    /// </summary>
    private MongoDBVectorSearchIndexDefinition VectorIndexDefinition =>
        new(
            _options.VectorIndexName,
            _options.VectorFieldName,
            _vectorDimensions,
            similarity: null,
            filterFieldPaths: [.. RAGFilterFieldReferences.Enumerate(_options.MandatoryFilter)
                .Select(static reference => reference.FieldPath)]);

    /// <summary>
    /// The Search index definition <see cref="ValidateSearchIndexAsync"/> and Hybrid's text branch/
    /// <see cref="ValidateHybridSearchCapabilityAsync"/> validate against.
    /// </summary>
    private MongoDBSearchIndexDefinition SearchIndexDefinition =>
        new(_options.SearchIndexName, _options.SearchTextFieldNames, _options.MandatoryFilter);

    /// <summary>
    /// Validates the <see cref="MongoDBSearchMode.FullText"/> Search index (rag.md's capability matrix, 291-314)
    /// without ever mutating MongoDB: existence, index type, configured field mappings where the definition is
    /// available, and (when <paramref name="requireReady"/>) readiness/queryability. <see cref="SearchAsync"/>
    /// never calls this method, so a query never pays for the extra round trip this performs; a caller that wants
    /// a startup or health-check gate should invoke it explicitly instead. A successful result is cached for a
    /// bounded interval (see <see cref="SearchIndexValidationCacheDuration"/>) so repeated caller-side checks
    /// (for example, a periodic health check) do not re-inspect the index on every call; pass
    /// <paramref name="refresh"/><c>: true</c> to force a fresh check regardless of the cache.
    /// </summary>
    /// <param name="requireReady">
    /// When <c>true</c> (the default), also requires the index to report <c>READY</c>/queryable status. A cached
    /// result only satisfies this when it was itself validated with <paramref name="requireReady"/><c>: true</c>,
    /// so a prior lenient check can never silently satisfy a later readiness-requiring one.
    /// </param>
    /// <param name="refresh">When <c>true</c>, bypasses the cache and re-inspects the index.</param>
    /// <param name="cancellationToken">A token used to cancel the check.</param>
    /// <exception cref="MongoDBCapabilityException">
    /// The configured <see cref="MongoDBRAGProviderOptions.SearchMode"/> does not use a Search index, or the
    /// deployment/driver could not be inspected (for example, <c>$listSearchIndexes</c> is unsupported).
    /// </exception>
    /// <exception cref="MongoDBIndexMissingException">The configured Search index does not exist.</exception>
    /// <exception cref="MongoDBIndexMismatchException">
    /// The index is not a Search index, or does not map a configured text field to a text-compatible type.
    /// </exception>
    /// <exception cref="MongoDBIndexNotReadyException">
    /// <paramref name="requireReady"/> is <c>true</c> and the index is not queryable.
    /// </exception>
    public Task ValidateSearchIndexAsync(
        bool requireReady = true,
        bool refresh = false,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Rag,
            MongoDBTelemetryOperation.ValidateIndex,
            mode: null,
            () => ValidateSearchIndexInnerAsync(requireReady, refresh, cancellationToken),
            static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    private async Task ValidateSearchIndexInnerAsync(
        bool requireReady,
        bool refresh,
        CancellationToken cancellationToken)
    {
        RequireSearchIndexMode();

        if (!refresh &&
            _searchIndexValidation is { } cached &&
            (cached.RequireReady || !requireReady) &&
            TimeProvider.GetUtcNow() - cached.ValidatedAt < SearchIndexValidationCacheDuration)
        {
            return;
        }

        BsonDocument index = await MongoDBSearchIndexes.FindAsync(
            _collection.SearchIndexes,
            _options.SearchIndexName,
            MapSearchInspectionException,
            cancellationToken).ConfigureAwait(false) ??
            throw new MongoDBIndexMissingException(
                $"Search index '{_options.SearchIndexName}' does not exist; create it explicitly.");

        SearchIndexEquivalence.Validate(index, SearchIndexDefinition, requireReady);
        _searchIndexValidation = (TimeProvider.GetUtcNow(), requireReady);
    }

    /// <summary>
    /// Validates the <see cref="MongoDBSearchMode.HybridRrf"/> capability matrix row: a MongoDB server new enough
    /// to support the <c>$rankFusion</c> aggregation stage (major version 8+), both the Vector Search index used
    /// by Hybrid's vector input branch and the Search index used by its text input branch, and -- when
    /// <see cref="MongoDBRAGProviderOptions.MandatoryFilter"/> references any fields -- that every referenced
    /// field is indexed compatibly with the operator it is used with in both branches. Unlike
    /// <see cref="ValidateSearchIndexAsync"/>, <see cref="SearchAsync(string, CancellationToken)"/> calls this
    /// method before every Hybrid aggregation (never silently downgrading a missing/incapable deployment into a
    /// generic retrieval failure), but a successful result is cached for a bounded interval (see
    /// <see cref="HybridCapabilityValidationCacheDuration"/>) so a query does not pay for the extra round trips on
    /// every call; pass <paramref name="refresh"/><c>: true</c> to force a fresh check regardless of the cache.
    /// A result is only cached when every mandatory-filter field could be statically verified -- a dynamic Search
    /// mapping (see <see cref="SearchIndexComparisonResult.DynamicMappingFieldsUnverified"/>) cannot be checked per
    /// field, so in that case (only when the filter actually references fields) this method re-validates on every
    /// call rather than caching an unverifiable authorization surface.
    /// </summary>
    /// <param name="requireReady">
    /// When <c>true</c> (the default), also requires both indexes to report <c>READY</c>/queryable status. A
    /// cached result only satisfies this when it was itself validated with <paramref name="requireReady"/>
    /// <c>: true</c>, so a prior lenient check can never silently satisfy a later readiness-requiring one. The check
    /// before a search asks only that both indexes are queryable: they also are while a changed index is being rebuilt.
    /// </param>
    /// <param name="refresh">When <c>true</c>, bypasses the cache and re-inspects the server and both indexes.</param>
    /// <param name="cancellationToken">A token used to cancel the check.</param>
    /// <exception cref="MongoDBCapabilityException">
    /// The configured <see cref="MongoDBRAGProviderOptions.SearchMode"/> is not <see cref="MongoDBSearchMode.HybridRrf"/>,
    /// the connected server reports a major version below 8, or the deployment/driver could not be inspected.
    /// </exception>
    /// <exception cref="MongoDBIndexMissingException">The configured Vector Search or Search index does not exist.</exception>
    /// <exception cref="MongoDBIndexMismatchException">
    /// Either index does not match its required Hybrid definition (wrong type, dimension, or field mapping), or a
    /// <see cref="MongoDBRAGProviderOptions.MandatoryFilter"/> field is not indexed compatibly with its operator
    /// in either branch.
    /// </exception>
    /// <exception cref="MongoDBIndexNotReadyException">
    /// <paramref name="requireReady"/> is <c>true</c> and either index is not queryable.
    /// </exception>
    public Task ValidateHybridSearchCapabilityAsync(
        bool requireReady = true,
        bool refresh = false,
        CancellationToken cancellationToken = default) =>
        CheckHybridSearchCapabilityAsync(
            requireReady ? IndexReadiness.Ready : IndexReadiness.None, refresh, cancellationToken);

    private Task CheckHybridSearchCapabilityAsync(
        IndexReadiness readiness,
        bool refresh,
        CancellationToken cancellationToken) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Rag,
            MongoDBTelemetryOperation.ValidateIndex,
            MongoDBTelemetryMode.HybridRrf,
            () => ValidateHybridSearchCapabilityInnerAsync(readiness, refresh, cancellationToken),
            static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    private async Task ValidateHybridSearchCapabilityInnerAsync(
        IndexReadiness readiness,
        bool refresh,
        CancellationToken cancellationToken)
    {
        RequireHybridCapabilityMode();

        if (!refresh &&
            _hybridCapabilityValidation is { } cached &&
            cached.Readiness >= readiness &&
            TimeProvider.GetUtcNow() - cached.ValidatedAt < HybridCapabilityValidationCacheDuration)
        {
            return;
        }

        await RequireServerVersionAsync(
            MinimumHybridServerMajorVersion,
            $"'{MongoDBSearchMode.HybridRrf}' ($rankFusion support)",
            cancellationToken).ConfigureAwait(false);

        BsonDocument vectorIndex = await MongoDBSearchIndexes.FindAsync(
            _collection.SearchIndexes,
            _options.VectorIndexName,
            MapVectorInspectionException,
            cancellationToken).ConfigureAwait(false) ??
            throw new MongoDBIndexMissingException(
                $"Vector Search index '{_options.VectorIndexName}' does not exist; create it explicitly.");
        VectorSearchIndexEquivalence.Validate(
            vectorIndex, VectorIndexDefinition, requireReady: readiness == IndexReadiness.Ready);
        RequireQueryable(vectorIndex, "Vector Search", _options.VectorIndexName);

        BsonDocument searchIndex = await MongoDBSearchIndexes.FindAsync(
            _collection.SearchIndexes,
            _options.SearchIndexName,
            MapSearchInspectionException,
            cancellationToken).ConfigureAwait(false) ??
            throw new MongoDBIndexMissingException(
                $"Search index '{_options.SearchIndexName}' does not exist; create it explicitly.");
        SearchIndexComparisonResult searchResult = SearchIndexEquivalence.Validate(
            searchIndex, SearchIndexDefinition, requireReady: readiness == IndexReadiness.Ready);
        RequireQueryable(searchIndex, "Search", _options.SearchIndexName);

        // A dynamic Search mapping cannot be statically checked per referenced field (see
        // SearchIndexEquivalence.Compare), so a result covering unverified mandatory-filter fields is never
        // cached: every call re-validates rather than silently trusting an unverifiable authorization surface. If
        // a prior call had cached success (for example before the Search index's mapping became dynamic), that
        // stale cache entry must be explicitly cleared here rather than left in place, or a later plain
        // (non-refresh) call could still short-circuit on it and skip re-validating an authorization surface
        // that is no longer statically verifiable.
        _hybridCapabilityValidation = searchResult.DynamicMappingFieldsUnverified
            ? null
            : new(TimeProvider.GetUtcNow(), readiness);

        void RequireQueryable(BsonDocument index, string kind, string name)
        {
            if (readiness == IndexReadiness.Queryable && !index.GetValue("queryable", false).ToBoolean())
            {
                throw new MongoDBIndexNotReadyException($"{kind} index '{name}' is not queryable.");
            }
        }
    }

    /// <summary>
    /// Validates the deployment capability native reranking requires (MongoDB 9.0+ for the <c>$rerank</c>
    /// aggregation stage) without ever mutating MongoDB. <see cref="SearchAsync(string, CancellationToken)"/>
    /// calls this before every reranking retrieval (never silently surfacing an unsupported deployment as a
    /// generic retrieval failure), but a successful result is cached for a bounded interval (see
    /// <see cref="RerankCapabilityValidationCacheDuration"/>) so a query does not pay for the extra round trip on
    /// every call; pass <paramref name="refresh"/><c>: true</c> to force a fresh check regardless of the cache.
    /// The version gate cannot detect every unsupported topology on its own -- Atlas Native Reranking also
    /// requires the feature enabled in Project Settings and is unavailable on self-managed/Atlas Local
    /// deployments regardless of reported version -- so a recognized server rejection of <c>$rerank</c> is still
    /// mapped to <see cref="MongoDBCapabilityException"/> at retrieval time even after this check passes.
    /// </summary>
    /// <param name="refresh">When <c>true</c>, bypasses the cache and re-inspects the server version.</param>
    /// <param name="cancellationToken">A token used to cancel the check.</param>
    /// <exception cref="MongoDBCapabilityException">
    /// <see cref="MongoDBRAGProviderOptions.EnableReranking"/> is not set, the connected server reports a major
    /// version below 9, or the deployment could not be inspected.
    /// </exception>
    public Task ValidateRerankCapabilityAsync(
        bool refresh = false,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Rag,
            MongoDBTelemetryOperation.ValidateIndex,
            mode: null,
            () => ValidateRerankCapabilityInnerAsync(refresh, cancellationToken),
            static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    private async Task ValidateRerankCapabilityInnerAsync(bool refresh, CancellationToken cancellationToken)
    {
        if (!_options.EnableReranking)
        {
            throw new MongoDBCapabilityException(
                $"{nameof(ValidateRerankCapabilityAsync)} validates the MongoDB " +
                $"{MinimumRerankServerMajorVersion}.0+ deployment capability required by " +
                $"{nameof(MongoDBRAGProviderOptions.EnableReranking)}; reranking is not enabled on this " +
                "provider's options.");
        }

        if (!refresh &&
            _rerankCapabilityValidatedAt is { } cached &&
            TimeProvider.GetUtcNow() - cached < RerankCapabilityValidationCacheDuration)
        {
            return;
        }

        await RequireServerVersionAsync(
            MinimumRerankServerMajorVersion,
            $"native reranking ($rerank with the '{_options.RerankModel ?? MongoDBRAGProviderOptions.DefaultRerankModel}' model)",
            cancellationToken).ConfigureAwait(false);
        _rerankCapabilityValidatedAt = TimeProvider.GetUtcNow();
    }

    /// <summary>
    /// Searches with the configured retrieval strategy. The configured
    /// <see cref="MongoDBRAGProviderOptions.MandatoryFilter"/> is always translated and placed inside the active
    /// retrieval stage(s) -- independently for each input branch of <see cref="MongoDBSearchMode.HybridRrf"/> --
    /// this is the sole supported authorization mechanism.
    /// </summary>
    /// <param name="query">
    /// The natural-language query. Embedded through the caller-provided generator for
    /// <see cref="MongoDBSearchMode.VectorAnn"/>/<see cref="MongoDBSearchMode.VectorEnn"/>/
    /// <see cref="MongoDBSearchMode.HybridRrf"/>; used as-is as the <c>$search</c> text query for
    /// <see cref="MongoDBSearchMode.FullText"/> (and, in addition to embedding, for <see cref="MongoDBSearchMode.HybridRrf"/>'s
    /// text input), which never invokes an embedding generator on its own.
    /// </param>
    /// <param name="cancellationToken">A token used to cancel the search.</param>
    /// <exception cref="MongoDBConfigurationException"><paramref name="query"/> is empty.</exception>
    /// <exception cref="MongoDBCapabilityException">
    /// The configured <see cref="MongoDBRAGProviderOptions.SearchMode"/> is not implemented; for
    /// <see cref="MongoDBSearchMode.HybridRrf"/>, also the capability-matrix failures described on
    /// <see cref="ValidateHybridSearchCapabilityAsync"/>, or a recognized server response indicating
    /// <c>$rankFusion</c> is unsupported/disabled by the connected deployment.
    /// </exception>
    /// <exception cref="MongoDBEmbeddingException">Embedding generation failed or returned invalid vectors.</exception>
    /// <exception cref="MongoDBIndexMismatchException">
    /// <see cref="MongoDBSearchMode.HybridRrf"/>'s Vector Search or Search index does not match its required
    /// definition, including any configured <see cref="MongoDBRAGProviderOptions.MandatoryFilter"/> field.
    /// </exception>
    /// <exception cref="MongoDBIndexMissingException">
    /// <see cref="MongoDBSearchMode.HybridRrf"/>'s configured Vector Search or Search index does not exist.
    /// </exception>
    /// <exception cref="MongoDBIndexNotReadyException">
    /// <see cref="MongoDBSearchMode.HybridRrf"/>'s Vector Search or Search index is not queryable.
    /// </exception>
    /// <exception cref="MongoDBMappingException">A retrieved document could not be mapped to a result.</exception>
    /// <exception cref="MongoDBRetrievalException">The retrieval pipeline failed.</exception>
    /// <exception cref="MongoDBTimeoutException"><see cref="MongoDBRAGProviderOptions.RetrievalTimeout"/> elapsed.</exception>
    public Task<IReadOnlyList<MongoDBRAGResult>> SearchAsync(
        string query,
        CancellationToken cancellationToken = default) =>
        SearchTrackedAsync(query, cancellationToken);

    /// <summary>
    /// Creates the Agent Framework's <see cref="TextSearchProvider"/> over this provider, for
    /// <c>ChatClientAgentOptions.AIContextProviders</c>. It searches before each model call, or gives the model a search
    /// tool when <see cref="TextSearchProviderOptions.SearchTime"/> is
    /// <see cref="TextSearchProviderOptions.TextSearchBehavior.OnDemandFunctionCalling"/>.
    /// </summary>
    /// <param name="configure">
    /// Changes the framework's options. Two of them start with values of ours. The
    /// <see cref="TextSearchProviderOptions.ContextFormatter"/> writes each passage as one line of JSON with its source
    /// name, URL and text, between <see cref="TextSearchProviderOptions.ContextPrompt"/> and
    /// <see cref="TextSearchProviderOptions.CitationsPrompt"/>, so that a passage cannot pose as another source.
    /// <see cref="TextSearchProviderOptions.RecentMessageMemoryLimit"/> is 3: a search before a model call also uses the
    /// last three things the user said, which are kept in the session. An agent with two of these providers must give one
    /// of them another <see cref="TextSearchProviderOptions.StateKey"/>, and for tools another
    /// <see cref="TextSearchProviderOptions.FunctionToolName"/>.
    /// </param>
    /// <param name="loggerFactory">
    /// Where the framework logs a failed search before a model call, with the whole exception, which can name the server. For
    /// any failure but cancellation the agent then answers without passages. A failed tool call is not logged here: it is
    /// reported to the model, and after a few in a row the framework throws it out of the run.
    /// </param>
    /// <returns>A provider that uses this instance for as long as the agent runs; it does not dispose it.</returns>
    /// <remarks>
    /// Of a text longer than 4,000 characters only the end is searched for. <see cref="SearchAsync(string, CancellationToken)"/>
    /// itself takes any length.
    /// Only <c>http</c> and <c>https</c> source URLs are passed on, percent-encoded. The complete <see cref="MongoDBRAGResult"/> is each
    /// search result's <see cref="TextSearchProvider.TextSearchResult.RawRepresentation"/>, for a formatter of your own.
    /// </remarks>
    public TextSearchProvider CreateTextSearchProvider(
        Action<TextSearchProviderOptions>? configure = null,
        ILoggerFactory? loggerFactory = null)
    {
        var options = new TextSearchProviderOptions { RecentMessageMemoryLimit = 3 };
        configure?.Invoke(options);
        if (options.SearchTime == TextSearchProviderOptions.TextSearchBehavior.OnDemandFunctionCalling)
        {
            // Only a search before a model call uses these. Without this the session would keep them for nothing.
            options.RecentMessageMemoryLimit = 0;
        }

        // The framework ignores its two prompts once there is a formatter, so ours has to write them.
        string? contextPrompt = options.ContextPrompt;
        string? citationsPrompt = options.CitationsPrompt;
        options.ContextFormatter ??= results => MongoDBRAGPassages.Format(results, contextPrompt, citationsPrompt);

        return new TextSearchProvider(
            // A message without text, such as an image, leaves nothing to search for.
            async (query, cancellationToken) => string.IsNullOrWhiteSpace(query)
                ? []
                : (await SearchAsync(EndOf(query), cancellationToken).ConfigureAwait(false))
                    .Select(MongoDBRAGPassages.ToSearchResult),
            options,
            loggerFactory);
    }

    /// <summary>
    /// The end of a text that is too long to search for, which is the end of the latest question. An embedding model
    /// refuses a pasted log or contract and full-text search finds nothing for it, and it would stay among the last
    /// questions for three more turns.
    /// </summary>
    private static string EndOf(string query)
    {
        if (query.Length <= MaxSearchTextLength)
        {
            return query;
        }

        int start = query.Length - MaxSearchTextLength;
        return query[(char.IsLowSurrogate(query[start]) ? start + 1 : start)..];
    }

    /// <summary>
    /// Computes the telemetry mode/candidate-bucket for the configured <see cref="MongoDBRAGProviderOptions.SearchMode"/>
    /// before tracking, then wraps <see cref="SearchCoreAsync"/> as the single <c>retrieve</c> operation --
    /// including its internal <see cref="ValidateHybridSearchCapabilityAsync"/> pre-check for Hybrid, which
    /// records its own distinct <c>validate_index</c> operation rather than being folded into this one.
    /// </summary>
    private Task<IReadOnlyList<MongoDBRAGResult>> SearchTrackedAsync(
        string query,
        CancellationToken cancellationToken)
    {
        string mode = _options.SearchMode switch
        {
            MongoDBSearchMode.VectorAnn => MongoDBTelemetryMode.Ann,
            MongoDBSearchMode.VectorEnn => MongoDBTelemetryMode.Enn,
            MongoDBSearchMode.FullText => MongoDBTelemetryMode.FullText,
            MongoDBSearchMode.HybridRrf => MongoDBTelemetryMode.HybridRrf,
            _ => MongoDBTelemetryMode.Ann,
        };
        int? rawCandidates = _options.SearchMode switch
        {
            MongoDBSearchMode.VectorAnn => _options.NumCandidates,
            MongoDBSearchMode.HybridRrf => HybridCandidateCount(_options.VectorCandidateLimit, _options.TextCandidateLimit),
            _ => null,
        };
        string? candidateBucket = MongoDBCandidateBucket.Bucket(rawCandidates);

        return MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Rag,
            MongoDBTelemetryOperation.Retrieve,
            mode,
            () => WithDeadlineAsync(
                token => SearchOrReportOutageAsync(query, token),
                _options.RetrievalTimeout,
                "MongoDB RAG retrieval deadline exceeded.",
                cancellationToken),
            results => new MongoDBTelemetryResult(
                results.Count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                results.Count,
                candidateBucket),
            cancellationToken);
    }

    /// <summary>The bounded candidate-count concept for Hybrid's two input branches: the larger of the vector
    /// and text candidate limits, or <see langword="null"/> when neither is configured (both default to the
    /// driver's own default rather than an explicit bounded value).</summary>
    private static int? HybridCandidateCount(int? vectorCandidateLimit, int? textCandidateLimit)
    {
        int max = Math.Max(vectorCandidateLimit ?? 0, textCandidateLimit ?? 0);
        return max > 0 ? max : null;
    }

    /// <summary>
    /// Reports a deployment that can't be reached as a retrieval failure wherever in the search it shows. A failed server
    /// selection is a <see cref="TimeoutException"/>, not a <see cref="MongoException"/>, and the capability checks that
    /// run before a Hybrid or reranking search report a <see cref="MongoDBConnectionException"/>.
    /// </summary>
    private async Task<IReadOnlyList<MongoDBRAGResult>> SearchOrReportOutageAsync(
        string query,
        CancellationToken cancellationToken)
    {
        try
        {
            return await SearchCoreAsync(query, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is TimeoutException or MongoDBConnectionException)
        {
            throw new MongoDBRetrievalException(
                "MongoDB RAG retrieval failed.",
                exception is MongoDBConnectionException { InnerException: { } cause } ? cause : exception);
        }
    }

    private async Task<IReadOnlyList<MongoDBRAGResult>> SearchCoreAsync(
        string query,
        CancellationToken cancellationToken)
    {
        string validQuery = MongoDBRAGProviderOptions.RequireText(query, nameof(query));
        RequireSupportedMode();

        // Unlike the analogous FullText ValidateSearchIndexAsync seam (which a caller must invoke explicitly),
        // Hybrid's $rankFusion capability/field validation runs before every aggregation: an unsupported
        // deployment or a mandatory-filter field that is not indexed compatibly must never silently reach
        // MongoDB as a generic retrieval failure. The bounded cache (see ValidateHybridSearchCapabilityAsync)
        // keeps this from costing a network round trip on every call.
        if (_options.SearchMode == MongoDBSearchMode.HybridRrf)
        {
            await CheckHybridSearchCapabilityAsync(IndexReadiness.Queryable, refresh: false, cancellationToken)
                .ConfigureAwait(false);
        }

        // The same fail-fast design as Hybrid's pre-check: a deployment too old for $rerank (or one where the
        // version gate cannot see the real rejection, for example Native Reranking disabled in Atlas Project
        // Settings, self-managed, or Atlas Local) must never surface as a generic retrieval failure. The bounded
        // cache keeps this from costing a network round trip on every call.
        if (_options.EnableReranking)
        {
            await ValidateRerankCapabilityAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        BsonDocument[] stages = _options.SearchMode switch
        {
            MongoDBSearchMode.FullText => BuildFullTextSearchStages(validQuery),
            MongoDBSearchMode.HybridRrf =>
                await BuildHybridSearchStagesAsync(validQuery, cancellationToken).ConfigureAwait(false),
            _ => await BuildVectorSearchStagesAsync(validQuery, cancellationToken).ConfigureAwait(false),
        };

        List<MongoDBRAGResult> results;
        int unreadable = 0;
        MongoDBMappingException? firstUnreadable = null;
        try
        {
            using IAsyncCursor<BsonDocument> cursor = await _collection
                .AggregateAsync<BsonDocument>(stages, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            results = [];
            while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                foreach (BsonDocument document in cursor.Current)
                {
                    string id, text;
                    try
                    {
                        (id, text) = ReadChunk(document);
                    }
                    catch (MongoDBMappingException exception)
                    {
                        unreadable++;
                        firstUnreadable ??= exception;
                        continue;
                    }

                    results.Add(MapResult(document, id, text));
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (MongoCommandException exception)
            when (_options.SearchMode == MongoDBSearchMode.HybridRrf && IsUnsupportedRankFusionError(exception))
        {
            throw new MongoDBCapabilityException(
                "The connected MongoDB deployment rejected the $rankFusion aggregation stage used by " +
                "HybridRrf; it may not support Hybrid search (MongoDB 8.0+ with $rankFusion enabled is " +
                "required). Call ValidateHybridSearchCapabilityAsync for a full capability diagnosis.",
                exception);
        }
        catch (MongoCommandException exception)
            when (_options.EnableReranking && IsUnsupportedRerankError(exception))
        {
            throw new MongoDBCapabilityException(
                "The connected MongoDB deployment rejected the $rerank aggregation stage; native reranking " +
                "requires MongoDB Atlas on MongoDB 9.0+ with Native Reranking enabled in Project Settings, and " +
                "is unavailable on self-managed or Atlas Local deployments. Call ValidateRerankCapabilityAsync " +
                "for a full capability diagnosis.",
                exception);
        }
        catch (MongoException exception)
        {
            throw new MongoDBRetrievalException("MongoDB RAG retrieval failed.", exception);
        }

        if (firstUnreadable is not null)
        {
            // Nothing readable at all: the configured field names are probably wrong, and an empty result would hide that.
            if (results.Count == 0)
            {
                throw firstUnreadable;
            }

            _logger.LogWarning(
                "MongoDB RAG left out {Count} documents it cannot read: they have no id, or no text in the configured field.",
                unreadable);
        }

        if (_options.DiagnoseEmptySearch)
        {
            if (results.Count == 0)
            {
                await DiagnoseEmptySearchAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // A hit proves the queried indexes are queryable: forget any earlier problem so a later regression warns again.
                Volatile.Write(ref _diagnosedVectorProblem, ProblemNone);
                Volatile.Write(ref _diagnosedSearchProblem, ProblemNone);
            }
        }

        return results;
    }

    /// <summary>
    /// Opt-in (<see cref="MongoDBRAGProviderOptions.DiagnoseEmptySearch"/>) read-only look at the index or indexes the
    /// configured mode queries (the vector index first, then the search index) after a search found nothing: Atlas
    /// answers a search against a missing or unbuilt index with an empty result, not an error.
    /// </summary>
    private async Task DiagnoseEmptySearchAsync(CancellationToken cancellationToken)
    {
        bool usesVector = _options.SearchMode is MongoDBSearchMode.VectorAnn or MongoDBSearchMode.VectorEnn
            or MongoDBSearchMode.HybridRrf;
        bool usesSearch = _options.SearchMode is MongoDBSearchMode.FullText or MongoDBSearchMode.HybridRrf;
        if (usesVector)
        {
            int? problem = await InspectIndexAsync(
                _options.VectorIndexName, MapVectorInspectionException, "vector search index", cancellationToken)
                .ConfigureAwait(false);
            if (problem is { } found)
            {
                ReportProblem(found, "vector search index", ref _diagnosedVectorProblem);
            }
        }

        if (usesSearch)
        {
            int? problem = await InspectIndexAsync(
                _options.SearchIndexName, MapSearchInspectionException, "search index", cancellationToken)
                .ConfigureAwait(false);
            if (problem is { } found)
            {
                ReportProblem(found, "search index", ref _diagnosedSearchProblem);
            }
        }
    }

    /// <summary>
    /// Lists one index and classifies it (a <c>Problem*</c> value), or returns <see langword="null"/> when the
    /// inspection failed: every inspection failure is swallowed at debug level, never naming the index and never
    /// changing the search outcome. Cancellation, including the retrieval deadline, still propagates.
    /// </summary>
    private async Task<int?> InspectIndexAsync(
        string indexName,
        Func<MongoException, Exception> mapException,
        string kind,
        CancellationToken cancellationToken)
    {
        int problem;
        try
        {
            BsonDocument? index = await MongoDBSearchIndexes
                .FindAsync(_collection.SearchIndexes, indexName, mapException, cancellationToken)
                .ConfigureAwait(false);
            // What matters is whether the index answers queries, so the listing's own queryable flag decides (a STALE
            // index that is still queryable is not a problem); only a missing or FAILED index is judged by status.
            problem = MongoDBSearchIndexes.Classify(index) switch
            {
                MongoDBIndexStatus.Missing => ProblemMissing,
                MongoDBIndexStatus.Failed => ProblemFailed,
                _ => index!.GetValue("queryable", false).ToBoolean() ? ProblemNone : ProblemNotQueryable,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is MongoException or MongoDBIntegrationException or TimeoutException)
        {
            // Cancellation and the retrieval deadline win over a failure the driver reported because of them.
            cancellationToken.ThrowIfCancellationRequested();
            string reason = exception.GetType().Name;
            if ((exception as MongoCommandException ?? exception.InnerException as MongoCommandException) is { } command)
            {
                reason += $" (code {command.Code.ToString(CultureInfo.InvariantCulture)})";
            }

            // The reason is a type name and a server code: never the exception message, which can name the index.
            _logger.LogDebug(
                "MongoDB RAG could not inspect the {Kind} after an empty search: {Reason}.",
                kind,
                reason);
            return null;
        }

        return problem;
    }

    /// <summary>
    /// Warns once per distinct problem (and again after the index was seen healthy in between), never naming the index.
    /// </summary>
    private void ReportProblem(int problem, string kind, ref int diagnosed)
    {
        int previous = Interlocked.Exchange(ref diagnosed, problem);
        if (problem == previous)
        {
            return;
        }

        switch (problem)
        {
            case ProblemMissing:
                _logger.LogWarning(
                    "The configured MongoDB RAG {Kind} was not found; searches return no results until it exists.",
                    kind);
                break;
            case ProblemNotQueryable:
                _logger.LogWarning(
                    "The configured MongoDB RAG {Kind} is not yet queryable; searches return no results until it is.",
                    kind);
                break;
            case ProblemFailed:
                _logger.LogWarning(
                    "The configured MongoDB RAG {Kind} is in a failed state; searches may return no results until it is rebuilt.",
                    kind);
                break;
        }
    }

    /// <summary>
    /// Recognizes a server command failure indicating the connected deployment does not support (or has
    /// disabled) the <c>$rankFusion</c> aggregation stage: an "unrecognized pipeline stage"/"command not
    /// supported" server error code, or an error message explicitly naming <c>rankFusion</c>. Anything else is a
    /// generic <see cref="MongoDBRetrievalException"/>, matching every other mode.
    /// </summary>
    private static bool IsUnsupportedRankFusionError(MongoCommandException exception) =>
        exception.Code is 40324 or 115 ||
        (exception.ErrorMessage is { } message &&
         message.Contains("rankfusion", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Recognizes a server command failure indicating the connected deployment does not support the native
    /// <c>$rerank</c> stage or does not have Native Reranking enabled: an "unrecognized pipeline stage"/"command
    /// not supported" server error code, or an error message explicitly naming <c>rerank</c> (for example
    /// "Unrecognized pipeline stage name: '$rerank'" on a pre-9.0, self-managed, Atlas Local, or
    /// feature-disabled deployment). Anything else is a generic <see cref="MongoDBRetrievalException"/>, matching
    /// every other retrieval failure. The rerank score model name contains "rerank" too, but the filter runs on
    /// the server-rejected stage/error, not on configuration, so a model-name typo surfaces as a retrieval error
    /// unless the server itself names reranking in the rejection.
    /// </summary>
    private static bool IsUnsupportedRerankError(MongoCommandException exception) =>
        exception.Code is 40324 or 115 ||
        (exception.ErrorMessage is { } message &&
         message.Contains("rerank", StringComparison.OrdinalIgnoreCase));

    private async Task<BsonDocument[]> BuildVectorSearchStagesAsync(string query, CancellationToken cancellationToken)
    {
        float[] vector = (await EmbedAsync([query], cancellationToken).ConfigureAwait(false))[0];
        bool exact = _options.SearchMode == MongoDBSearchMode.VectorEnn;
        RAGPipelineBuilder.RerankSpec? rerankSpec = CreateRerankSpec(query);
        int? numCandidates = exact
            ? null
            : _options.NumCandidates ?? AnnCandidates.Default(rerankSpec?.CandidateCount ?? _options.TopK);
        BsonDocument? filter = RAGFilterTranslator.TranslateVectorFilter(_options.MandatoryFilter);
        if (rerankSpec is { } rerank)
        {
            // The rerank candidate count, not TopK, becomes $vectorSearch.limit so the reranker re-sorts a real
            // candidate pool; numCandidates (already >= TopK by validation) must also cover the wider limit,
            // which $vectorSearch requires.
            return RAGPipelineBuilder.BuildVectorSearchPipeline(
                _options.VectorIndexName,
                _options.VectorFieldName,
                vector,
                _options.TopK,
                exact,
                Math.Max(numCandidates ?? 0, rerank.CandidateCount),
                filter,
                rerank);
        }

        return RAGPipelineBuilder.BuildVectorSearchPipeline(
            _options.VectorIndexName,
            _options.VectorFieldName,
            vector,
            _options.TopK,
            exact,
            numCandidates,
            filter);
    }

    private BsonDocument[] BuildFullTextSearchStages(string query)
    {
        BsonArray? filter = RAGFilterTranslator.TranslateSearchFilter(_options.MandatoryFilter);
        if (CreateRerankSpec(query) is { } rerank)
        {
            return RAGPipelineBuilder.BuildFullTextSearchPipeline(
                _options.SearchIndexName,
                _options.SearchTextFieldNames,
                query,
                _options.TopK,
                filter,
                rerank);
        }

        return RAGPipelineBuilder.BuildFullTextSearchPipeline(
            _options.SearchIndexName,
            _options.SearchTextFieldNames,
            query,
            _options.TopK,
            filter);
    }

    /// <summary>
    /// Builds the <see cref="MongoDBSearchMode.HybridRrf"/> pipeline: the vector input always runs ANN (never ENN)
    /// per rag.md's hybrid pipeline rules, and each input's mandatory filter is translated and placed
    /// independently, matching the ordinary ANN/FullText translation used by their own single-mode pipelines.
    /// </summary>
    private async Task<BsonDocument[]> BuildHybridSearchStagesAsync(string query, CancellationToken cancellationToken)
    {
        float[] vector = (await EmbedAsync([query], cancellationToken).ConfigureAwait(false))[0];
        int vectorCandidateLimit = _options.VectorCandidateLimit ?? MongoDBRAGProviderOptions.DefaultHybridLimit(_options.TopK);
        int vectorNumCandidates = _options.NumCandidates ?? AnnCandidates.Default(vectorCandidateLimit);
        int textCandidateLimit = _options.TextCandidateLimit ?? MongoDBRAGProviderOptions.DefaultHybridLimit(_options.TopK);
        BsonDocument? vectorFilter = RAGFilterTranslator.TranslateVectorFilter(_options.MandatoryFilter);
        BsonArray? searchFilter = RAGFilterTranslator.TranslateSearchFilter(_options.MandatoryFilter);
        if (CreateRerankSpec(query) is { } rerank)
        {
            // Hybrid's per-branch candidate limits (defaulted above with the 10x over-fetch heuristic) already
            // hand $rankFusion a pool at least rerank.CandidateCount deep, so only the post-fusion limit widens.
            return RAGPipelineBuilder.BuildHybridRankFusionPipeline(
                _options.VectorIndexName,
                _options.VectorFieldName,
                vector,
                vectorNumCandidates,
                vectorCandidateLimit,
                vectorFilter,
                _options.SearchIndexName,
                _options.SearchTextFieldNames,
                query,
                textCandidateLimit,
                searchFilter,
                _options.VectorWeight,
                _options.TextWeight,
                _options.IncludeScoreDetails,
                _options.TopK,
                rerank);
        }

        return RAGPipelineBuilder.BuildHybridRankFusionPipeline(
            _options.VectorIndexName,
            _options.VectorFieldName,
            vector,
            vectorNumCandidates,
            vectorCandidateLimit,
            vectorFilter,
            _options.SearchIndexName,
            _options.SearchTextFieldNames,
            query,
            textCandidateLimit,
            searchFilter,
            _options.VectorWeight,
            _options.TextWeight,
            _options.IncludeScoreDetails,
            _options.TopK);
    }

    /// <summary>
    /// Creates the validated rerank specification shared by every search mode, or <see langword="null"/> when
    /// reranking is disabled. The rerank query text is the caller's natural-language query unchanged (the same
    /// text full-text/hybrid search against), and the rerank path is the configured chunk text field -- the same
    /// content the vector/hybrid pipelines embed or match on.
    /// </summary>
    private RAGPipelineBuilder.RerankSpec? CreateRerankSpec(string query) =>
        _options.EnableReranking
            ? new RAGPipelineBuilder.RerankSpec(
                query,
                [_options.ChunkTextFieldName],
                _options.EffectiveRerankCandidateCount(),
                _options.RerankModel ?? MongoDBRAGProviderOptions.DefaultRerankModel,
                _options.TopK)
            : null;

    private void RequireSupportedMode()
    {
        if (_options.SearchMode is not
            (MongoDBSearchMode.VectorAnn or MongoDBSearchMode.VectorEnn or MongoDBSearchMode.FullText or
             MongoDBSearchMode.HybridRrf))
        {
            throw new MongoDBCapabilityException(
                $"Search mode '{_options.SearchMode}' is not implemented.");
        }
    }

    private void RequireSearchIndexMode()
    {
        if (_options.SearchMode != MongoDBSearchMode.FullText)
        {
            throw new MongoDBCapabilityException(
                $"{nameof(ValidateSearchIndexAsync)} validates the Search index used by " +
                $"'{MongoDBSearchMode.FullText}'; the configured search mode is '{_options.SearchMode}'.");
        }
    }

    private void RequireHybridCapabilityMode()
    {
        if (_options.SearchMode != MongoDBSearchMode.HybridRrf)
        {
            throw new MongoDBCapabilityException(
                $"{nameof(ValidateHybridSearchCapabilityAsync)} validates the MongoDB 8.0+ / index capability " +
                $"required by '{MongoDBSearchMode.HybridRrf}'; the configured search mode is " +
                $"'{_options.SearchMode}'.");
        }
    }

    /// <summary>
    /// Checks the connected server's <c>buildInfo</c> major version against
    /// <paramref name="minimumMajorVersion"/>: the minimum <see cref="MinimumHybridServerMajorVersion"/> for the
    /// <c>$rankFusion</c> aggregation stage <see cref="MongoDBSearchMode.HybridRrf"/> depends on, or
    /// <see cref="MinimumRerankServerMajorVersion"/> for the native <c>$rerank</c> stage.
    /// </summary>
    private async Task RequireServerVersionAsync(
        int minimumMajorVersion,
        string requirementDescription,
        CancellationToken cancellationToken)
    {
        BsonDocument buildInfo;
        try
        {
            buildInfo = await _collection.Database.RunCommandAsync<BsonDocument>(
                new BsonDocument("buildInfo", 1),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (MongoDBSearchIndexes.IsConnectionFailure(exception))
        {
            throw MongoDBSearchIndexes.ConnectionFailure(exception);
        }
        catch (MongoException exception)
        {
            throw new MongoDBCapabilityException(
                $"Unable to determine the connected MongoDB server version required by {requirementDescription}.",
                exception);
        }

        string version = buildInfo.GetValue("version", "").AsString;
        if (ParseMajorVersion(version) is not { } major || major < minimumMajorVersion)
        {
            throw new MongoDBCapabilityException(
                $"{requirementDescription} requires MongoDB {minimumMajorVersion}.0+; the connected server " +
                $"reports version '{version}'.");
        }
    }

    /// <summary>Parses the leading major-version component of a <c>buildInfo</c> version string, if present.</summary>
    private static int? ParseMajorVersion(string version)
    {
        string majorPart = version.Split('.')[0];
        return int.TryParse(majorPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int major)
            ? major
            : null;
    }

    private Exception MapVectorInspectionException(MongoException exception) =>
        MongoDBSearchIndexes.IsUnauthorized(exception)
            ? new MongoDBIndexPrivilegeException(
                $"Not authorized to inspect Vector Search index '{_options.VectorIndexName}'.", exception)
            : new MongoDBCapabilityException(
                $"Unable to inspect Vector Search index '{_options.VectorIndexName}'; the deployment type or " +
                "driver/server version may not support $listSearchIndexes.",
                exception);

    private Exception MapSearchInspectionException(MongoException exception) =>
        MongoDBSearchIndexes.IsUnauthorized(exception)
            ? new MongoDBIndexPrivilegeException(
                $"Not authorized to inspect Search index '{_options.SearchIndexName}'.", exception)
            : new MongoDBCapabilityException(
                $"Unable to inspect Search index '{_options.SearchIndexName}'; the deployment type or driver/" +
                "server version may not support $listSearchIndexes.",
                exception);

    private async Task<float[][]> EmbedAsync(
        IEnumerable<string> values,
        CancellationToken cancellationToken)
    {
        if (_embeddingGenerator is null)
        {
            // Structurally unreachable: only the FullText-only constructor family leaves this null, and that
            // family also rejects any mode other than FullText, which SearchCoreAsync never routes through this
            // vector embedding path. Guarded defensively so a future mode-gating regression fails loudly with an
            // actionable message instead of a NullReferenceException.
            throw new MongoDBConfigurationException(
                "An embedding generator is required for this search mode, but none was configured. Use a " +
                "constructor overload that accepts an embedding generator and vector dimensions.");
        }

        string[] inputs = values.ToArray();
        try
        {
            GeneratedEmbeddings<Embedding<float>> generated = await _embeddingGenerator.GenerateAsync(
                inputs,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            IReadOnlyList<ReadOnlyMemory<float>> normalized = EmbeddingValidator.Normalize(
                generated.Select(static embedding => embedding.Vector),
                inputs.Length,
                _vectorDimensions);
            return [.. normalized.Select(static vector => vector.ToArray())];
        }
        // An HTTP client whose own timeout passes also throws this, and then nobody cancelled.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (MongoDBEmbeddingException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new MongoDBEmbeddingException("Embedding generation failed.", exception);
        }
    }

    private (string Id, string Text) ReadChunk(BsonDocument document)
    {
        string id = MapId(FieldPath.Resolve(document, _options.IdFieldName));
        BsonValue text = FieldPath.Resolve(document, _options.ChunkTextFieldName);
        return text.IsString
            ? (id, text.AsString)
            : throw new MongoDBMappingException($"Field '{_options.ChunkTextFieldName}' must be a string.");
    }

    private MongoDBRAGResult MapResult(BsonDocument document, string id, string text)
    {
        double score = MapScore(document);
        // Strip the internal reserved aliases from the fetched document itself (not a copy) before it becomes the public
        // RawDocument; MongoDBRAGResult deep-clones its input. Each result the driver's cursor yields is a fresh document,
        // so nothing else observes the removal.
        document.Remove(FieldPath.ReservedScoreAlias);
        // The Hybrid rerank pipeline's transient preservation alias must never leak into RawDocument either.
        document.Remove(FieldPath.ReservedRetrievalScoreAlias);
        BsonDocument? scoreDetails = null;
        if (document.TryGetValue(FieldPath.ReservedScoreDetailsAlias, out BsonValue? scoreDetailsValue))
        {
            scoreDetails = scoreDetailsValue.AsBsonDocument;
            document.Remove(FieldPath.ReservedScoreDetailsAlias);
        }

        double? rerankScore = MapRerankScore(scoreDetails);

        string? sourceName = OptionalString(document, _options.SourceNameFieldName);
        string? sourceUrl = OptionalString(document, _options.SourceUrlFieldName);
        Dictionary<string, BsonValue>? metadata = null;
        if (_options.MetadataFieldNames is { } metadataFieldNames)
        {
            metadata = [];
            foreach (string field in metadataFieldNames)
            {
                if (FieldPath.TryResolve(document, field, out BsonValue? value))
                {
                    metadata[field] = value!;
                }
            }
        }

        return new MongoDBRAGResult(
            id,
            text,
            score,
            sourceName,
            sourceUrl,
            metadata,
            document,
            scoreDetails,
            rerankScore);
    }

    /// <summary>
    /// Extracts the rerank score the pipeline folded into <see cref="FieldPath.ReservedScoreDetailsAlias"/> when
    /// reranking is enabled, tolerating the numeric-type duality of <c>$meta</c> scores the same way
    /// <see cref="MapScore"/> does. Returns <see langword="null"/> when reranking is disabled or the details
    /// document carries <c>$rankFusion</c>'s raw (non-rerank) <c>scoreDetails</c> instead.
    /// </summary>
    private static double? MapRerankScore(BsonDocument? scoreDetails)
    {
        if (scoreDetails is null ||
            !scoreDetails.TryGetValue("rerankScore", out BsonValue? value))
        {
            return null;
        }

        double rerankScore = value.BsonType switch
        {
            BsonType.Double => value.AsDouble,
            BsonType.Int32 => value.AsInt32,
            BsonType.Int64 => value.AsInt64,
            BsonType.Decimal128 => (double)value.AsDecimal128,
            _ => throw new MongoDBMappingException(
                $"Field '{FieldPath.ReservedScoreDetailsAlias}.rerankScore' must be a numeric value."),
        };

        if (!double.IsFinite(rerankScore))
        {
            throw new MongoDBMappingException(
                $"Field '{FieldPath.ReservedScoreDetailsAlias}.rerankScore' must be a finite numeric value.");
        }

        return rerankScore;
    }

    /// <summary>
    /// Resolves and validates the reserved <see cref="FieldPath.ReservedScoreAlias"/> field. A missing,
    /// non-numeric, or non-finite score is a mapping defect per the RAG score contract, not a value to default to
    /// <c>0.0</c> for, since a fabricated score would silently corrupt result ranking for callers.
    /// </summary>
    private static double MapScore(BsonDocument document)
    {
        if (!document.TryGetValue(FieldPath.ReservedScoreAlias, out BsonValue? scoreValue))
        {
            throw new MongoDBMappingException(
                $"Required field '{FieldPath.ReservedScoreAlias}' is missing from the result.");
        }

        double score = scoreValue.BsonType switch
        {
            BsonType.Double => scoreValue.AsDouble,
            BsonType.Int32 => scoreValue.AsInt32,
            BsonType.Int64 => scoreValue.AsInt64,
            BsonType.Decimal128 => (double)scoreValue.AsDecimal128,
            _ => throw new MongoDBMappingException(
                $"Field '{FieldPath.ReservedScoreAlias}' must be a numeric value."),
        };

        if (!double.IsFinite(score))
        {
            throw new MongoDBMappingException(
                $"Field '{FieldPath.ReservedScoreAlias}' must be a finite numeric value.");
        }

        return score;
    }

    private static string MapId(BsonValue value) => value.BsonType switch
    {
        BsonType.String => value.AsString,
        BsonType.ObjectId => value.AsObjectId.ToString(),
        BsonType.Int32 => value.AsInt32.ToString(CultureInfo.InvariantCulture),
        BsonType.Int64 => value.AsInt64.ToString(CultureInfo.InvariantCulture),
        BsonType.Double => value.AsDouble.ToString(CultureInfo.InvariantCulture),
        BsonType.Binary when value.AsBsonBinaryData.SubType == BsonBinarySubType.UuidStandard =>
            value.AsBsonBinaryData.ToGuid().ToString(),
        BsonType.Null or BsonType.Undefined => throw new MongoDBMappingException(
            $"A '{value.BsonType}' value cannot be mapped to a result identifier."),
        // Settings of our own: the default ones belong to the application, which can change them.
        _ => value.ToJson(new JsonWriterSettings { OutputMode = JsonOutputMode.RelaxedExtendedJson }),
    };

    private static string? OptionalString(BsonDocument document, string? fieldPath)
    {
        if (fieldPath is null || !FieldPath.TryResolve(document, fieldPath, out BsonValue? value))
        {
            return null;
        }

        return value!.IsString ? value.AsString : null;
    }

    private async Task<T> WithDeadlineAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        TimeSpan? timeout,
        string message,
        CancellationToken cancellationToken)
    {
        if (timeout is null)
        {
            return await operation(cancellationToken).ConfigureAwait(false);
        }

        using CancellationTokenSource deadline = TimeProvider.CreateDeadlineSource(timeout.Value);
        using CancellationTokenSource linked =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await operation(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MongoDBTimeoutException(message, exception);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
        }
    }
}
