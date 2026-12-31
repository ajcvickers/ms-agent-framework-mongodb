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
/// <see cref="SearchAsync(string, CancellationToken)"/> seam, and stores chunks with <see cref="AddChunksAsync"/>, which
/// <see cref="DeleteSourceAsync"/> deletes by source. A collection is shared by everyone who searches it unless
/// it is filtered: by <see cref="MongoDBRetrieverOptions.TenantFieldName"/>,
/// <see cref="MongoDBRetrieverOptions.MandatoryFilter"/>, <see cref="MongoDBRetrieverOptions.FilterFactory"/> or the
/// filter of one search. Filters are translated into every active retrieval branch, independently for each of
/// <see cref="MongoDBSearchMode.HybridRrf"/>'s two input branches.
/// </summary>
public sealed class MongoDBRetriever : IMongoDBIndexSetup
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

    // Few enough for the request limits of the usual embedding services.
    private const int EmbeddingBatchSize = 100;

    // Few enough to be sent within the deadline, which each batch has.
    private const int WriteBatchSize = 1000;

    private const int MaxStoreAttempts = 3;

    private static readonly IReadOnlyDictionary<string, BsonValue> EmptyMetadata = new Dictionary<string, BsonValue>();

    private const int ProblemNone = 0;
    private const int ProblemMissing = 1;
    private const int ProblemNotQueryable = 2;
    private const int ProblemFailed = 3;

    // The last problem DiagnoseEmptySearch warned about per index kind (ProblemNone once the index was seen healthy).
    private int _diagnosedVectorProblem;
    private int _diagnosedSearchProblem;

    private readonly IMongoCollection<BsonDocument> _collection;
    private readonly IEmbeddingGenerator<string, Embedding<float>>? _embeddingGenerator;
    private readonly MongoDBRetrieverOptions _options;
    // Null when there is no vector index, or it leaves the number to the model it embeds with.
    private readonly int? _vectorDimensions;
    private readonly string[] _filterFieldPaths;
    private readonly ILogger<MongoDBRetriever> _logger;
    private readonly ILoggerFactory? _loggerFactory;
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
    /// Test-only seam controlling the clock behind this provider's deadlines and its
    /// bounded Search-index, Hybrid and rerank capability caches; defaults to <see cref="TimeProvider.System"/>
    /// and is never part of the public construction surface.
    /// </summary>
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>
    /// Creates the provider. The caller keeps the database and the embedding generator: nothing here is disposed.
    /// </summary>
    /// <param name="database">The database that has the collection.</param>
    /// <param name="embeddingGenerator">
    /// Embeds chunks and what is searched for. It can be <see langword="null"/> for <see cref="MongoDBSearchMode.FullText"/>
    /// and with <see cref="MongoDBRetrieverOptions.AutoEmbedModel"/>, which do not use it.
    /// </param>
    /// <param name="options">What to search, and how.</param>
    /// <param name="loggerFactory">Creates the logger.</param>
    public MongoDBRetriever(
        IMongoDatabase database,
        IEmbeddingGenerator<string, Embedding<float>>? embeddingGenerator,
        MongoDBRetrieverOptions options,
        ILoggerFactory? loggerFactory = null)
        : this(
            OptionChecks.GetCollection(
                database, (options ?? throw new ArgumentNullException(nameof(options))).CollectionName),
            embeddingGenerator,
            options,
            loggerFactory?.CreateLogger<MongoDBRetriever>())
    {
        _loggerFactory = loggerFactory;
    }

    /// <summary>For tests, which wrap the collection. It ignores <see cref="MongoDBRetrieverOptions.CollectionName"/>.</summary>
    internal MongoDBRetriever(
        IMongoCollection<BsonDocument> collection,
        IEmbeddingGenerator<string, Embedding<float>>? embeddingGenerator,
        MongoDBRetrieverOptions options,
        ILogger<MongoDBRetriever>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Copy();
        _collection = collection ?? throw new ArgumentNullException(nameof(collection));
        if (_options.AutoEmbedModel is not null)
        {
            _vectorDimensions = _options.VectorDimensions;
        }
        else if (_options.SearchMode != MongoDBSearchMode.FullText)
        {
            _embeddingGenerator = embeddingGenerator ?? throw new ArgumentNullException(
                nameof(embeddingGenerator),
                $"{_options.SearchMode} needs an embedding generator, unless AutoEmbedModel is set. FullText does not.");
            _vectorDimensions = EmbeddingValidator.ResolveDimensions(_options.VectorDimensions, embeddingGenerator);
        }

        _logger = logger ?? NullLogger<MongoDBRetriever>.Instance;
        _filterFieldPaths =
        [
            .. RAGFilterFieldReferences.Enumerate(_options.MandatoryFilter)
                .Select(static reference => reference.FieldPath)
                .Concat(_options.TenantFieldName is { } tenant ? [tenant] : [])
                .Concat(_options.FilterFieldNames ?? [])
                .Distinct(StringComparer.Ordinal),
        ];
    }

    /// <summary>
    /// The Vector Search index definition Hybrid's vector branch and <see cref="ValidateHybridSearchCapabilityAsync"/>
    /// validate against -- similarity is intentionally not compared (see <see cref="MongoDBVectorSearchIndexDefinition.Similarity"/>'s
    /// remarks) because <c>$rankFusion</c> combines rank order across branches rather than raw similarity scores.
    /// Not valid to evaluate for a <see cref="MongoDBSearchMode.FullText"/>-only constructed provider (<see cref="_vectorDimensions"/>
    /// is null in that case); every caller must call <see cref="RequireHybridCapabilityMode"/> first, which
    /// rejects that construction mode before this is ever evaluated.
    /// </summary>
    private MongoDBVectorSearchIndexDefinition VectorIndexDefinition =>
        new(
            _options.VectorIndexName,
            SearchedVectorField,
            _vectorDimensions,
            _options.Similarity?.ToIndexValue(),
            _filterFieldPaths,
            _options.AutoEmbedModel);

    /// <summary>What <c>$vectorSearch</c> searches: the vectors, or the text of an index that embeds it itself.</summary>
    private string SearchedVectorField =>
        _options.AutoEmbedModel is null ? _options.VectorFieldName : _options.ChunkTextFieldName;

    /// <summary>
    /// The Search index definition <see cref="ValidateSearchIndexAsync"/> and Hybrid's text branch/
    /// <see cref="ValidateHybridSearchCapabilityAsync"/> validate against.
    /// </summary>
    private MongoDBSearchIndexDefinition SearchIndexDefinition =>
        new(_options.SearchIndexName, _options.SearchTextFieldNames!, _options.MandatoryFilter)
        {
            Analyzer = _options.SearchAnalyzer,
            TenantFieldName = _options.TenantFieldName,
            FilterFieldNames = _options.FilterFieldNames ?? [],
        };

    /// <summary>
    /// Creates what is missing of the search indexes the configured <see cref="MongoDBRetrieverOptions.SearchMode"/>
    /// queries, and the collection if that is missing too: the Vector Search index, the Search index or both, with the
    /// fields of <see cref="MongoDBRetrieverOptions.MandatoryFilter"/>,
    /// <see cref="MongoDBRetrieverOptions.TenantFieldName"/> and <see cref="MongoDBRetrieverOptions.FilterFieldNames"/>
    /// indexed for filtering. By default it waits
    /// until they answer queries. An index that exists is never changed.
    /// </summary>
    /// <inheritdoc cref="IMongoDBIndexSetup.EnsureIndexesAsync" />
    public Task EnsureIndexesAsync(
        MongoDBIndexSetupOptions? options = null,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Rag,
            MongoDBTelemetryOperation.EnsureIndex,
            mode: null,
            () => SearchIndexSetup.EnsureAsync(
                _collection,
                RequiredIndexes,
                options ?? new MongoDBIndexSetupOptions(),
                MapCreateException,
                MapListException,
                TimeProvider,
                cancellationToken),
            static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    /// <summary>
    /// Checks, without changing anything, that the indexes the configured search mode queries exist, match the options
    /// and answer queries, that the server accepts <c>$rankFusion</c>, and that it is new enough for <c>$rerank</c>,
    /// where the options use them. Whether Native Reranking is switched on is only found by searching.
    /// Call it when the application starts: a search against a missing index finds nothing and says nothing.
    /// </summary>
    /// <inheritdoc cref="IMongoDBIndexSetup.ValidateIndexesAsync" />
    public async Task ValidateIndexesAsync(CancellationToken cancellationToken = default)
    {
        await MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Rag,
            MongoDBTelemetryOperation.ValidateIndex,
            mode: null,
            () => SearchIndexSetup.ValidateAsync(_collection, RequiredIndexes, MapListException, cancellationToken),
            static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken).ConfigureAwait(false);
        if (_options.SearchMode == MongoDBSearchMode.HybridRrf)
        {
            await ValidateHybridSearchCapabilityAsync(refresh: true, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            await MongoDBTelemetry.TrackAsync(
                _logger,
                MongoDBTelemetryFeature.Rag,
                MongoDBTelemetryOperation.ValidateIndex,
                MongoDBTelemetryMode.HybridRrf,
                () => RequireRankFusionAsync(cancellationToken),
                static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
                cancellationToken).ConfigureAwait(false);
        }

        if (_options.EnableReranking)
        {
            await ValidateRerankCapabilityAsync(refresh: true, cancellationToken).ConfigureAwait(false);
        }
    }

    private IReadOnlyList<RequiredSearchIndex> RequiredIndexes
    {
        get
        {
            var required = new List<RequiredSearchIndex>(2);
            if (_options.SearchMode != MongoDBSearchMode.FullText)
            {
                MongoDBVectorSearchIndexDefinition vector = VectorIndexDefinition;
                required.Add(new(
                    vector.IndexName,
                    "Vector Search",
                    SearchIndexType.VectorSearch,
                    VectorSearchIndexEquivalence.BuildDefinition(vector),
                    VectorSearchIndexEquivalence.CheckIndexType,
                    (index, requireReady) => VectorSearchIndexEquivalence.Validate(index, vector, requireReady)));
            }

            if (_options.SearchMode is MongoDBSearchMode.FullText or MongoDBSearchMode.HybridRrf)
            {
                MongoDBSearchIndexDefinition search = SearchIndexDefinition;
                required.Add(new(
                    search.IndexName,
                    "Search",
                    SearchIndexType.Search,
                    SearchIndexEquivalence.BuildDefinition(search),
                    SearchIndexEquivalence.CheckIndexType,
                    (index, requireReady) => SearchIndexEquivalence.Validate(index, search, requireReady)));
            }

            return required;
        }
    }

    private Exception MapCreateException(MongoException exception) =>
        MongoDBSearchIndexes.IsUnauthorized(exception)
            ? new MongoDBIndexPrivilegeException("Not authorized to create Search/Vector Search indexes.", exception)
            : VectorSearchIndexEquivalence.UnsupportedModel(exception, _options.AutoEmbedModel) ??
              DriverFailure.Persistence("MongoDB RAG index creation failed.", exception);

    private Exception MapListException(MongoException exception) =>
        MongoDBSearchIndexes.IsUnauthorized(exception)
            ? new MongoDBIndexPrivilegeException("Not authorized to inspect Search/Vector Search indexes.", exception)
            : new MongoDBCapabilityException(
                "Unable to inspect Search/Vector Search indexes; the deployment type or driver/server version may " +
                "not support $listSearchIndexes.",
                exception);

    /// <summary>
    /// Validates the <see cref="MongoDBSearchMode.FullText"/> Search index (rag.md's capability matrix, 291-314)
    /// without ever mutating MongoDB: existence, index type, configured field mappings where the definition is
    /// available, and (when <paramref name="requireReady"/>) readiness/queryability. <see cref="SearchAsync(string, CancellationToken)"/>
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
    /// The configured <see cref="MongoDBRetrieverOptions.SearchMode"/> does not use a Search index, or the
    /// deployment/driver could not be inspected (for example, <c>$listSearchIndexes</c> is unsupported).
    /// </exception>
    /// <exception cref="MongoDBIndexMissingException">The configured Search index does not exist.</exception>
    /// <exception cref="MongoDBIndexMismatchException">
    /// The index is not a Search index, or does not map a configured text field to a text-compatible type.
    /// </exception>
    /// <exception cref="MongoDBIndexNotReadyException">
    /// <paramref name="requireReady"/> is <c>true</c> and the index is not queryable.
    /// </exception>
    internal Task ValidateSearchIndexAsync(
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
    /// <see cref="MongoDBRetrieverOptions.MandatoryFilter"/> references any fields -- that every referenced
    /// field is indexed compatibly with the operator it is used with in both branches. Unlike
    /// <see cref="ValidateSearchIndexAsync"/>, <see cref="SearchAsync(string, CancellationToken)"/> calls this
    /// method before every Hybrid aggregation (never silently downgrading a missing/incapable deployment into a
    /// generic retrieval failure), but a successful result is cached for a bounded interval (see
    /// <see cref="HybridCapabilityValidationCacheDuration"/>) so a query does not pay for the extra round trips on
    /// every call; pass <paramref name="refresh"/><c>: true</c> to force a fresh check regardless of the cache.
    /// The check before a search looks only at what a search needs: that both indexes exist, are queryable and index the
    /// fields of the mandatory filter.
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
    /// The configured <see cref="MongoDBRetrieverOptions.SearchMode"/> is not <see cref="MongoDBSearchMode.HybridRrf"/>,
    /// the connected server reports a major version below 8, or the deployment/driver could not be inspected.
    /// </exception>
    /// <exception cref="MongoDBIndexMissingException">The configured Vector Search or Search index does not exist.</exception>
    /// <exception cref="MongoDBIndexMismatchException">
    /// Either index does not match its required Hybrid definition (wrong type, dimension, or field mapping), or a
    /// <see cref="MongoDBRetrieverOptions.MandatoryFilter"/> field is not indexed compatibly with its operator
    /// in either branch.
    /// </exception>
    /// <exception cref="MongoDBIndexNotReadyException">
    /// <paramref name="requireReady"/> is <c>true</c> and either index is not queryable.
    /// </exception>
    internal Task ValidateHybridSearchCapabilityAsync(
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

        // Before a search, only that the indexes answer and index the fields the mandatory filter uses: what else differs
        // from the options is for ValidateIndexesAsync to say. A search's result counts for searches alone, and a full
        // check that found both indexes ready counts for any.
        bool searching = readiness == IndexReadiness.Queryable;
        if (!refresh &&
            _hybridCapabilityValidation is { } cached &&
            (cached.Readiness == readiness || cached.Readiness == IndexReadiness.Ready) &&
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
            vectorIndex, VectorIndexDefinition, requireReady: readiness == IndexReadiness.Ready, filterFieldsOnly: searching);
        RequireQueryable(vectorIndex, "Vector Search", _options.VectorIndexName);

        BsonDocument searchIndex = await MongoDBSearchIndexes.FindAsync(
            _collection.SearchIndexes,
            _options.SearchIndexName,
            MapSearchInspectionException,
            cancellationToken).ConfigureAwait(false) ??
            throw new MongoDBIndexMissingException(
                $"Search index '{_options.SearchIndexName}' does not exist; create it explicitly.");
        SearchIndexEquivalence.Validate(
            searchIndex, SearchIndexDefinition, requireReady: readiness == IndexReadiness.Ready, filterFieldsOnly: searching);
        RequireQueryable(searchIndex, "Search", _options.SearchIndexName);

        _hybridCapabilityValidation = new(TimeProvider.GetUtcNow(), readiness);

        void RequireQueryable(BsonDocument index, string kind, string name)
        {
            if (readiness == IndexReadiness.Queryable && !index.GetValue("queryable", false).ToBoolean())
            {
                throw new MongoDBIndexNotReadyException($"{kind} index '{name}' is not queryable.");
            }
        }
    }

    // A server can be new enough and still refuse the stage (Atlas Local 8.0.40 has it switched off), so ask it.
    private async Task RequireRankFusionAsync(CancellationToken cancellationToken)
    {
        var onlyOne = new BsonDocument("$limit", 1);
        BsonDocument[] stages =
        [
            new("$rankFusion", new BsonDocument("input", new BsonDocument("pipelines", new BsonDocument(
                "probe", new BsonArray { new BsonDocument("$sort", new BsonDocument("_id", 1)), onlyOne })))),
            onlyOne,
        ];
        try
        {
            using IAsyncCursor<BsonDocument> cursor = await _collection
                .AggregateAsync<BsonDocument>(stages, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (MongoCommandException exception) when (IsUnsupportedRankFusionError(exception))
        {
            throw new MongoDBCapabilityException(
                "The connected MongoDB deployment rejects the $rankFusion aggregation stage that HybridRrf needs; " +
                "MongoDB 8.0 can have it switched off.",
                exception);
        }
        catch (MongoException exception)
        {
            throw DriverFailure.Retrieval("Unable to check that the server accepts $rankFusion.", exception);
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
    /// <see cref="MongoDBRetrieverOptions.EnableReranking"/> is not set, the connected server reports a major
    /// version below 9, or the deployment could not be inspected.
    /// </exception>
    internal Task ValidateRerankCapabilityAsync(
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
                $"{nameof(MongoDBRetrieverOptions.EnableReranking)}; reranking is not enabled on this " +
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
            $"native reranking ($rerank with the '{_options.RerankModel ?? MongoDBRetrieverOptions.DefaultRerankModel}' model)",
            cancellationToken).ConfigureAwait(false);
        _rerankCapabilityValidatedAt = TimeProvider.GetUtcNow();
    }

    /// <summary>
    /// Searches with the configured retrieval strategy, within <see cref="MongoDBRetrieverOptions.MandatoryFilter"/>,
    /// the tenant of the current run's session when <see cref="MongoDBRetrieverOptions.TenantFieldName"/> is set, and
    /// what <see cref="MongoDBRetrieverOptions.FilterFactory"/> returns. Results below
    /// <see cref="MongoDBRetrieverOptions.MinScore"/> are left out.
    /// </summary>
    /// <param name="query">
    /// The natural-language query. Embedded through the caller-provided generator, or by MongoDB with
    /// <see cref="MongoDBRetrieverOptions.AutoEmbedModel"/>, for
    /// <see cref="MongoDBSearchMode.VectorAnn"/>/<see cref="MongoDBSearchMode.VectorEnn"/>/
    /// <see cref="MongoDBSearchMode.HybridRrf"/>; used as-is as the <c>$search</c> text query for
    /// <see cref="MongoDBSearchMode.FullText"/> (and, in addition to embedding, for <see cref="MongoDBSearchMode.HybridRrf"/>'s
    /// text input), which never invokes an embedding generator on its own.
    /// </param>
    /// <param name="cancellationToken">A token used to cancel the search.</param>
    /// <exception cref="ArgumentException"><paramref name="query"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">
    /// <see cref="MongoDBRetrieverOptions.TenantFieldName"/> is set and there is no tenant to search for: no session, a
    /// session without an identity or tenant, or one that was restored and
    /// <see cref="MongoDBRetrieverOptions.TrustStoredIdentity"/> is not set.
    /// </exception>
    /// <exception cref="MongoDBCapabilityException">
    /// The configured <see cref="MongoDBRetrieverOptions.SearchMode"/> is not implemented; for
    /// <see cref="MongoDBSearchMode.HybridRrf"/>, also the capability-matrix failures described on
    /// <see cref="ValidateHybridSearchCapabilityAsync"/>, or a recognized server response indicating
    /// <c>$rankFusion</c> is unsupported/disabled by the connected deployment.
    /// </exception>
    /// <exception cref="MongoDBIndexException">
    /// An index of <see cref="MongoDBSearchMode.HybridRrf"/> is missing, is not queryable, or does not match its required
    /// definition, including any configured <see cref="MongoDBRetrieverOptions.MandatoryFilter"/> field.
    /// </exception>
    /// <exception cref="MongoDBUnavailableException">
    /// The deployment could not be reached, or <see cref="MongoDBRetrieverOptions.RetrievalTimeout"/> elapsed.
    /// </exception>
    /// <exception cref="MongoDBAgentFrameworkException">
    /// Embedding generation failed or returned invalid vectors, a retrieved document could not be mapped to a result, or
    /// the retrieval pipeline failed.
    /// </exception>
#pragma warning disable RS0026 // The two overloads differ in their required parameters, so a call always means one of them.
    public Task<IReadOnlyList<MongoDBSearchResult>> SearchAsync(
        string query,
        CancellationToken cancellationToken = default) =>
        MongoDBRunReport.ReportRetrievalAsync(
            _collection,
            _options.SearchMode,
            query,
            SearchTrackedAsync(query, session: null, filter: null, cancellationToken));

    /// <summary>
    /// Searches as <see cref="SearchAsync(string, CancellationToken)"/> does, for a session of your choosing and with a
    /// filter for this search alone.
    /// </summary>
    /// <param name="query">What to search for.</param>
    /// <param name="session">
    /// Whose tenant <see cref="MongoDBRetrieverOptions.TenantFieldName"/> limits the search to, and what
    /// <see cref="MongoDBRetrieverOptions.FilterFactory"/> is given. <see langword="null"/> means the session of the current
    /// run, when there is one.
    /// </param>
    /// <param name="filter">
    /// Narrows this search further: it is added to the mandatory filter, the tenant and the factory's filter, never instead
    /// of them. Its fields must be in <see cref="MongoDBRetrieverOptions.FilterFieldNames"/>. <see langword="null"/> adds
    /// nothing.
    /// </param>
    /// <param name="cancellationToken">A token used to cancel the search.</param>
    /// <inheritdoc cref="SearchAsync(string, CancellationToken)" path="/exception" />
    public Task<IReadOnlyList<MongoDBSearchResult>> SearchAsync(
        string query,
        AgentSession? session,
        MongoDBSearchFilter? filter,
        CancellationToken cancellationToken = default) =>
        MongoDBRunReport.ReportRetrievalAsync(
            _collection,
            _options.SearchMode,
            query,
            SearchTrackedAsync(query, session, filter, cancellationToken));
#pragma warning restore RS0026

    /// <summary>
    /// Embeds chunks and stores them, in the fields that the options name. A chunk with an id that is stored replaces it,
    /// whole. A <see cref="MongoDBSearchMode.FullText"/> retriever writes no vector, so vector searches do not find what it
    /// adds. With <see cref="MongoDBRetrieverOptions.AutoEmbedModel"/> MongoDB embeds the chunks after they are stored. An
    /// id names one chunk in the collection, whichever tenant has it. With an
    /// <see cref="MongoDBRetrieverOptions.IdFieldName"/> other than <c>_id</c> that holds only if it has a unique index.
    /// Splitting documents into chunks is the application's part. All chunks are embedded before any is written, so a
    /// failing embedding model leaves the collection as it was; a failing write can leave some chunks written, and adding
    /// them again is safe. A search index follows a write after a moment.
    /// </summary>
    /// <param name="chunks">The chunks, each with its own id.</param>
    /// <param name="tenantId">
    /// The tenant the chunks belong to: required when <see cref="MongoDBRetrieverOptions.TenantFieldName"/> is set, and
    /// otherwise <see langword="null"/>. Take it from a source you trust.
    /// </param>
    /// <param name="cancellationToken">A token used to cancel the call.</param>
    /// <exception cref="ArgumentException">
    /// A chunk lacks an id, source id or text, two have one id, a chunk's metadata would overwrite a field that the
    /// retriever writes, or <see cref="MongoDBRetrieverOptions.MandatoryFilter"/> would not find the chunk.
    /// </exception>
    /// <exception cref="MongoDBUnavailableException">
    /// The deployment could not be reached, or <see cref="MongoDBRetrieverOptions.PersistenceTimeout"/> elapsed.
    /// </exception>
    /// <exception cref="MongoDBAgentFrameworkException">
    /// Embedding generation failed, or the write did: among other things, when a chunk's id is taken by a chunk outside
    /// this retriever's tenant or <see cref="MongoDBRetrieverOptions.MandatoryFilter"/>.
    /// </exception>
    public Task AddChunksAsync(
        IEnumerable<MongoDBChunk> chunks,
        string? tenantId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        string? tenant = WriteTenant(tenantId);
        MongoDBChunk[] all = [.. chunks];
        BsonDocument[] documents = ToDocuments(all, tenant);
        return all.Length == 0
            ? Task.CompletedTask
            : MongoDBTelemetry.TrackAsync(
                _logger,
                MongoDBTelemetryFeature.Rag,
                MongoDBTelemetryOperation.Persist,
                mode: null,
                async () =>
                {
                    await EmbedAsync(all, documents, cancellationToken).ConfigureAwait(false);
                    WriteModel<BsonDocument>[] writes = Upserts(all, documents, tenant);
                    for (int start = 0; start < writes.Length; start += WriteBatchSize)
                    {
                        WriteModel<BsonDocument>[] batch = [.. writes.Skip(start).Take(WriteBatchSize)];
                        await WriteAsync(token => StoreAsync(batch, token), cancellationToken).ConfigureAwait(false);
                    }
                },
                () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, all.Length, null),
                cancellationToken);
    }

    /// <summary>
    /// Replaces everything stored of a source with these chunks: stores them as <see cref="AddChunksAsync"/> does, and
    /// deletes the source's other chunks. For a document that changed, and safe to run again for one that did not. All
    /// chunks are embedded before anything is written, and the writes are one transaction, so a failure leaves the source as
    /// it was, and of two calls at once for a stored source one wins whole. A search index follows a moment later. A
    /// transaction has to end within the server's limit, a minute by default. In it one stored chunk briefly has a field
    /// <c>_replacing</c>, which only a change stream shows, and which a strict schema validator has to allow.
    /// </summary>
    /// <param name="sourceId">The source to replace. Every chunk has it as its <see cref="MongoDBChunk.SourceId"/>.</param>
    /// <param name="chunks">All of the source's chunks, at least one. <see cref="DeleteSourceAsync"/> deletes a source.</param>
    /// <param name="tenantId">
    /// The tenant the source belongs to: required when <see cref="MongoDBRetrieverOptions.TenantFieldName"/> is set, and
    /// otherwise <see langword="null"/>. Take it from a source you trust.
    /// </param>
    /// <param name="cancellationToken">A token used to cancel the call.</param>
    /// <exception cref="ArgumentException">
    /// There are no chunks, one has another source id, or <see cref="AddChunksAsync"/> would refuse one.
    /// </exception>
    /// <exception cref="MongoDBCapabilityException">The deployment has no transactions: it is a standalone server.</exception>
    /// <inheritdoc cref="AddChunksAsync" path="/exception[not(@cref='T:System.ArgumentException')]" />
    public Task ReplaceSourceAsync(
        string sourceId,
        IEnumerable<MongoDBChunk> chunks,
        string? tenantId = null,
        CancellationToken cancellationToken = default)
    {
        string source = OptionChecks.RequireArgument(sourceId, nameof(sourceId));
        ArgumentNullException.ThrowIfNull(chunks);
        string? tenant = WriteTenant(tenantId);
        MongoDBChunk[] all = [.. chunks];
        BsonDocument[] documents = ToDocuments(all, tenant);
        if (all.Length == 0)
        {
            // More likely a document that could not be read than one that is empty.
            throw new ArgumentException(
                $"There are no chunks to replace the source with. Use {nameof(DeleteSourceAsync)} to delete it.", nameof(chunks));
        }

        if (all.FirstOrDefault(chunk => chunk.SourceId != source) is { } other)
        {
            throw new ArgumentException(
                $"The chunk '{other.Id}' has the source id '{other.SourceId}', not '{source}'.", nameof(chunks));
        }

        return MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Rag,
            MongoDBTelemetryOperation.Persist,
            mode: null,
            async () =>
            {
                await EmbedAsync(all, documents, cancellationToken).ConfigureAwait(false);
                await WriteAsync(token => ReplaceAsync(source, all, documents, tenant, token), cancellationToken)
                    .ConfigureAwait(false);
            },
            () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, all.Length, null),
            cancellationToken);
    }

    /// <summary>
    /// Deletes a source's chunks: those this retriever can reach, within its tenant and
    /// <see cref="MongoDBRetrieverOptions.MandatoryFilter"/>.
    /// </summary>
    /// <param name="sourceId">The <see cref="MongoDBChunk.SourceId"/> of the chunks.</param>
    /// <param name="tenantId">
    /// The tenant whose chunks to delete: required when <see cref="MongoDBRetrieverOptions.TenantFieldName"/> is set, and
    /// otherwise <see langword="null"/>.
    /// </param>
    /// <param name="cancellationToken">A token used to cancel the call.</param>
    /// <returns>How many chunks were deleted.</returns>
    /// <exception cref="MongoDBUnavailableException">
    /// The deployment could not be reached, or <see cref="MongoDBRetrieverOptions.PersistenceTimeout"/> elapsed.
    /// </exception>
    /// <exception cref="MongoDBAgentFrameworkException">The delete failed.</exception>
    public Task<long> DeleteSourceAsync(
        string sourceId,
        string? tenantId = null,
        CancellationToken cancellationToken = default)
    {
        string source = OptionChecks.RequireArgument(sourceId, nameof(sourceId));
        BsonDocument filter = Reachable(
            MongoDBSearchFilter.Equal(_options.SourceIdFieldName, source), WriteTenant(tenantId));
        return MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Rag,
            MongoDBTelemetryOperation.Delete,
            mode: null,
            () => WithPersistenceDeadlineAsync(token => DeleteAsync(filter, token), cancellationToken),
            static deleted => new MongoDBTelemetryResult(
                deleted > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                (int)Math.Min(deleted, int.MaxValue),
                null),
            cancellationToken);
    }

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
    /// Where the framework logs the number of results of every search (at <c>Information</c>) and a failed search before a model call, with the whole exception, which can name the server. For
    /// any failure but cancellation the agent then answers without passages. Without one it is the factory this retriever was
    /// created with. A failed tool call is not logged here: it is
    /// reported to the model, and after a few in a row the framework throws it out of the run.
    /// </param>
    /// <returns>A provider that uses this instance for as long as the agent runs; it does not dispose it.</returns>
    /// <remarks>
    /// Of a text longer than 4,000 characters only the end is searched for. <see cref="SearchAsync(string, CancellationToken)"/>
    /// itself takes any length.
    /// Only <c>http</c> and <c>https</c> source URLs are passed on, percent-encoded. The complete <see cref="MongoDBSearchResult"/> is each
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
        options.ContextFormatter ??= results => MongoDBRetrieverPassages.Format(results, contextPrompt, citationsPrompt);

        return new TextSearchProvider(
            // A message without text, such as an image, leaves nothing to search for.
            async (query, cancellationToken) => string.IsNullOrWhiteSpace(query)
                ? []
                : (await SearchAsync(EndOf(query), cancellationToken).ConfigureAwait(false))
                    .Select(MongoDBRetrieverPassages.ToSearchResult),
            options,
            loggerFactory ?? _loggerFactory);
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
    /// Computes the telemetry mode/candidate-bucket for the configured <see cref="MongoDBRetrieverOptions.SearchMode"/>
    /// before tracking, then wraps <see cref="SearchCoreAsync"/> as the single <c>retrieve</c> operation --
    /// including its internal <see cref="ValidateHybridSearchCapabilityAsync"/> pre-check for Hybrid, which
    /// records its own distinct <c>validate_index</c> operation rather than being folded into this one.
    /// </summary>
    private Task<IReadOnlyList<MongoDBSearchResult>> SearchTrackedAsync(
        string query,
        AgentSession? session,
        MongoDBSearchFilter? filter,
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
                token => SearchOrReportOutageAsync(query, session, filter, token),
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
    /// run before a Hybrid or reranking search report a <see cref="MongoDBUnavailableException"/>.
    /// </summary>
    private async Task<IReadOnlyList<MongoDBSearchResult>> SearchOrReportOutageAsync(
        string query,
        AgentSession? session,
        MongoDBSearchFilter? filter,
        CancellationToken cancellationToken)
    {
        try
        {
            return await SearchCoreAsync(query, session, filter, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is TimeoutException or MongoDBUnavailableException)
        {
            throw DriverFailure.Retrieval(
                "MongoDB RAG retrieval failed.",
                exception is MongoDBUnavailableException { InnerException: { } cause } ? cause : exception);
        }
    }

    private async Task<IReadOnlyList<MongoDBSearchResult>> SearchCoreAsync(
        string query,
        AgentSession? session,
        MongoDBSearchFilter? requested,
        CancellationToken cancellationToken)
    {
        string validQuery = WholeCharacters.Repair(OptionChecks.RequireArgument(query, nameof(query)));
        RequireSupportedMode();
        // Before anything is sent: a search that has no tenant to limit itself to must not happen.
        IReadOnlyList<MongoDBSearchFilter> filters = FiltersFor(session, requested);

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
            MongoDBSearchMode.FullText => BuildFullTextSearchStages(validQuery, filters),
            MongoDBSearchMode.HybridRrf =>
                await BuildHybridSearchStagesAsync(validQuery, filters, cancellationToken).ConfigureAwait(false),
            _ => await BuildVectorSearchStagesAsync(validQuery, filters, cancellationToken).ConfigureAwait(false),
        };

        // The vector is by far the largest part of a chunk and of no use to the reader, so it stays on the server.
        if (!ResultReads(_options.VectorFieldName))
        {
            stages = [.. stages, new BsonDocument("$unset", _options.VectorFieldName)];
        }

        // The filters are applied to what a text search found as well, and the collection's own collation may take two tenants
        // for one. Only then, because with another collation than the collection's MongoDB 8.0 looks each result up by a scan.
        Collation? exactly = filters.Count > 0 &&
            (_options.SearchMode is MongoDBSearchMode.FullText or MongoDBSearchMode.HybridRrf)
                ? Collation.Simple
                : null;
        List<MongoDBSearchResult> results;
        int unreadable = 0;
        MongoDBMappingException? firstUnreadable = null;
        try
        {
            using IAsyncCursor<BsonDocument> cursor = await _collection
                .AggregateAsync<BsonDocument>(stages, new AggregateOptions { Collation = exactly }, cancellationToken)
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
                "required). Call ValidateIndexesAsync for a full capability diagnosis.",
                exception);
        }
        catch (MongoCommandException exception)
            when (_options.EnableReranking && IsUnsupportedRerankError(exception))
        {
            throw new MongoDBCapabilityException(
                "The connected MongoDB deployment rejected the $rerank aggregation stage; native reranking " +
                "requires MongoDB Atlas on MongoDB 9.0+ with Native Reranking enabled in Project Settings, and " +
                "is unavailable on self-managed or Atlas Local deployments. Call ValidateIndexesAsync " +
                "for a full capability diagnosis.",
                exception);
        }
        catch (MongoException exception)
        {
            throw DriverFailure.Retrieval("MongoDB RAG retrieval failed.", exception);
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

        // After the diagnosis: an index that found something is not the problem when the minimum leaves nothing of it.
        if (_options.MinScore is { } minimum)
        {
            results.RemoveAll(result => result.Score < minimum);
        }

        return results;
    }

    // Everything a search is filtered by. All of them have to hold, so none can widen what another leaves.
    private List<MongoDBSearchFilter> FiltersFor(AgentSession? session, MongoDBSearchFilter? requested)
    {
        session ??= AIAgent.CurrentRunContext?.Session;
        var filters = new List<MongoDBSearchFilter>(4);
        if (_options.MandatoryFilter is { } mandatory)
        {
            filters.Add(mandatory);
        }

        if (_options.TenantFieldName is { } tenantField)
        {
            filters.Add(MongoDBSearchFilter.Equal(tenantField, TenantOf(session)));
        }

        if (_options.FilterFactory?.Invoke(session) is { } made)
        {
            filters.Add(Declared(made));
        }

        if (requested is not null)
        {
            filters.Add(Declared(requested));
        }

        return filters;
    }

    // Full-text search would answer a filter over a field it has not indexed with nothing, which looks like an answer.
    private MongoDBSearchFilter Declared(MongoDBSearchFilter filter)
    {
        foreach (FilterFieldReference reference in RAGFilterFieldReferences.Enumerate(filter))
        {
            if (!_filterFieldPaths.Contains(reference.FieldPath, StringComparer.Ordinal))
            {
                throw new MongoDBConfigurationException(
                    $"A filter uses the field '{reference.FieldPath}', which this retriever does not index for filtering: " +
                    $"add it to {nameof(MongoDBRetrieverOptions.FilterFieldNames)}.");
            }
        }

        return filter;
    }

    private string TenantOf(AgentSession? session)
    {
        if (session is null)
        {
            throw new InvalidOperationException(
                $"MongoDB RAG limits every search to a tenant ({nameof(MongoDBRetrieverOptions.TenantFieldName)}), and " +
                "there is no session to take it from: search inside an agent run, or pass a session to SearchAsync.");
        }

        return session.RequireMongoDBIdentity("RAG", _options.TrustStoredIdentity).TenantId ??
            throw new InvalidOperationException(
                $"MongoDB RAG limits every search to a tenant ({nameof(MongoDBRetrieverOptions.TenantFieldName)}), and " +
                "the session's identity has none: give SetMongoDBIdentity an identity with a tenantId.");
    }

    /// <summary>
    /// Opt-in (<see cref="MongoDBRetrieverOptions.DiagnoseEmptySearch"/>) read-only look at the index or indexes the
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
            exception is MongoException or MongoDBAgentFrameworkException or TimeoutException)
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
        exception.ErrorMessage is { } message && message.Contains("rankfusion", StringComparison.OrdinalIgnoreCase) ||
        // The codes are used for any stage the server does not know, so one that names $rerank is not about $rankFusion.
        exception.Code is 40324 or 115 && !IsUnsupportedRerankMessage(exception);

    private static bool IsUnsupportedRerankMessage(MongoCommandException exception) =>
        exception.ErrorMessage?.Contains("rerank", StringComparison.OrdinalIgnoreCase) == true;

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
        exception.Code is 40324 or 115 || IsUnsupportedRerankMessage(exception);

    // The text itself when the index embeds it.
    private async Task<QueryVector> QueryVectorAsync(string query, CancellationToken cancellationToken) =>
        _options.AutoEmbedModel is null
            ? new((await EmbedAsync([query], cancellationToken).ConfigureAwait(false))[0])
            : new(query);

    private async Task<BsonDocument[]> BuildVectorSearchStagesAsync(
        string query,
        IReadOnlyList<MongoDBSearchFilter> filters,
        CancellationToken cancellationToken)
    {
        QueryVector vector = await QueryVectorAsync(query, cancellationToken).ConfigureAwait(false);
        bool exact = _options.SearchMode == MongoDBSearchMode.VectorEnn;
        RAGPipelineBuilder.RerankSpec? rerankSpec = CreateRerankSpec(query);
        int? numCandidates = exact
            ? null
            : _options.NumCandidates ?? AnnCandidates.Default(rerankSpec?.CandidateCount ?? _options.MaxResults);
        BsonDocument? filter = RAGFilterTranslator.TranslateVectorFilters(filters);
        if (rerankSpec is { } rerank)
        {
            // The rerank candidate count, not MaxResults, becomes $vectorSearch.limit so the reranker re-sorts a real
            // candidate pool; numCandidates (already >= MaxResults by validation) must also cover the wider limit,
            // which $vectorSearch requires.
            return RAGPipelineBuilder.BuildVectorSearchPipeline(
                _options.VectorIndexName,
                SearchedVectorField,
                vector,
                _options.MaxResults,
                exact,
                Math.Max(numCandidates ?? 0, rerank.CandidateCount),
                filter,
                rerank);
        }

        return RAGPipelineBuilder.BuildVectorSearchPipeline(
            _options.VectorIndexName,
            SearchedVectorField,
            vector,
            _options.MaxResults,
            exact,
            numCandidates,
            filter);
    }

    private BsonDocument[] BuildFullTextSearchStages(string query, IReadOnlyList<MongoDBSearchFilter> filters)
    {
        BsonArray? filter = RAGFilterTranslator.TranslateSearchFilters(filters);
        BsonDocument? guard = RAGFilterTranslator.TranslateVectorFilters(filters);
        if (CreateRerankSpec(query) is { } rerank)
        {
            return RAGPipelineBuilder.BuildFullTextSearchPipeline(
                _options.SearchIndexName,
                _options.SearchTextFieldNames!,
                query,
                _options.MaxResults,
                filter,
                rerank,
                guard);
        }

        return RAGPipelineBuilder.BuildFullTextSearchPipeline(
            _options.SearchIndexName,
            _options.SearchTextFieldNames!,
            query,
            _options.MaxResults,
            filter,
            guard);
    }

    /// <summary>
    /// Builds the <see cref="MongoDBSearchMode.HybridRrf"/> pipeline: the vector input always runs ANN (never ENN)
    /// per rag.md's hybrid pipeline rules, and each input's filters are translated and placed
    /// independently, matching the ordinary ANN/FullText translation used by their own single-mode pipelines.
    /// </summary>
    private async Task<BsonDocument[]> BuildHybridSearchStagesAsync(
        string query,
        IReadOnlyList<MongoDBSearchFilter> filters,
        CancellationToken cancellationToken)
    {
        QueryVector vector = await QueryVectorAsync(query, cancellationToken).ConfigureAwait(false);
        int vectorCandidateLimit = _options.EffectiveVectorCandidateLimit();
        int vectorNumCandidates = _options.NumCandidates ?? AnnCandidates.Default(vectorCandidateLimit);
        int textCandidateLimit = _options.EffectiveTextCandidateLimit();
        BsonDocument? vectorFilter = RAGFilterTranslator.TranslateVectorFilters(filters);
        BsonArray? searchFilter = RAGFilterTranslator.TranslateSearchFilters(filters);
        BsonDocument? guard = RAGFilterTranslator.TranslateVectorFilters(filters);
        if (CreateRerankSpec(query) is { } rerank)
        {
            return RAGPipelineBuilder.BuildHybridRankFusionPipeline(
                _options.VectorIndexName,
                SearchedVectorField,
                vector,
                vectorNumCandidates,
                vectorCandidateLimit,
                vectorFilter,
                _options.SearchIndexName,
                _options.SearchTextFieldNames!,
                query,
                textCandidateLimit,
                searchFilter,
                _options.VectorWeight,
                _options.TextWeight,
                _options.IncludeScoreDetails,
                _options.MaxResults,
                rerank,
                guard);
        }

        return RAGPipelineBuilder.BuildHybridRankFusionPipeline(
            _options.VectorIndexName,
            SearchedVectorField,
            vector,
            vectorNumCandidates,
            vectorCandidateLimit,
            vectorFilter,
            _options.SearchIndexName,
            _options.SearchTextFieldNames!,
            query,
            textCandidateLimit,
            searchFilter,
            _options.VectorWeight,
            _options.TextWeight,
            _options.IncludeScoreDetails,
            _options.MaxResults,
            guard);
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
                _options.RerankModel ?? MongoDBRetrieverOptions.DefaultRerankModel,
                _options.MaxResults)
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

    // The tenant a write or delete is for. There is no session to take it from, so the caller says.
    private string? WriteTenant(string? tenantId)
    {
        if (_options.TenantFieldName is null)
        {
            return tenantId is null
                ? null
                : throw new ArgumentException(
                    $"tenantId is only used when {nameof(MongoDBRetrieverOptions.TenantFieldName)} is set.",
                    nameof(tenantId));
        }

        // Trimmed as a session's identity is, so that both name the same tenant.
        return MongoDBSessionIdentity.OptionalText(tenantId, nameof(tenantId)) ?? throw new ArgumentException(
            $"tenantId is required when {nameof(MongoDBRetrieverOptions.TenantFieldName)} is set.", nameof(tenantId));
    }

    // Writes and deletes stay within what searches can read: the tenant and the mandatory filter.
    private BsonDocument Reachable(MongoDBSearchFilter match, string? tenant)
    {
        var filters = new List<MongoDBSearchFilter>(3) { match };
        if (tenant is not null)
        {
            filters.Add(MongoDBSearchFilter.Equal(_options.TenantFieldName!, tenant));
        }

        if (_options.MandatoryFilter is { } mandatory)
        {
            filters.Add(mandatory);
        }

        return RAGFilterTranslator.TranslateVectorFilters(filters)!;
    }

    private BsonDocument[] ToDocuments(MongoDBChunk[] chunks, string? tenant)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var documents = new BsonDocument[chunks.Length];
        for (int index = 0; index < chunks.Length; index++)
        {
            documents[index] = ToDocument(chunks[index], tenant);
            if (!ids.Add(chunks[index].Id))
            {
                throw new ArgumentException($"Two chunks have the id '{chunks[index].Id}'.", nameof(chunks));
            }
        }

        return documents;
    }

    // Everything of a chunk but its vector, which gets its place here so that metadata cannot take it.
    private BsonDocument ToDocument(MongoDBChunk? chunk, string? tenant)
    {
        const string parameter = "chunks";
        if (chunk is null)
        {
            throw new ArgumentException("chunks must not contain a null chunk.", parameter);
        }

        var document = new BsonDocument();
        Set(document, _options.IdFieldName, OptionChecks.RequireArgument(chunk.Id, nameof(MongoDBChunk.Id)));
        Set(
            document,
            _options.ChunkTextFieldName,
            WholeCharacters.Repair(OptionChecks.RequireArgument(chunk.Text, nameof(MongoDBChunk.Text))));
        if (_embeddingGenerator is not null)
        {
            Set(document, _options.VectorFieldName, BsonNull.Value);
        }

        Set(
            document,
            _options.SourceIdFieldName,
            OptionChecks.RequireArgument(chunk.SourceId, nameof(MongoDBChunk.SourceId)));
        SetSource(document, _options.SourceNameFieldName, chunk.SourceName, nameof(MongoDBChunk.SourceName));
        SetSource(document, _options.SourceUrlFieldName, chunk.SourceUrl, nameof(MongoDBChunk.SourceUrl));
        if (tenant is not null)
        {
            Set(document, _options.TenantFieldName!, tenant);
        }

        foreach ((string path, BsonValue value) in chunk.Metadata ?? EmptyMetadata)
        {
            Set(document, FieldPath.ValidateArgument(path, parameter), value ?? BsonNull.Value);
        }

        if (_options.MandatoryFilter is { } mandatory && !RAGFilterMatcher.Matches(document, mandatory))
        {
            throw new ArgumentException(
                $"The chunk '{chunk.Id}' is not one that {nameof(MongoDBRetrieverOptions.MandatoryFilter)} would find: " +
                "give it the metadata that the filter asks for.",
                parameter);
        }

        return document;

        static void SetSource(BsonDocument document, string? fieldPath, string? value, string property)
        {
            if (value is not null)
            {
                Set(
                    document,
                    fieldPath ?? throw new ArgumentException(
                        $"A chunk has a {property}, and the retriever has no field for it.", parameter),
                    value);
            }
        }

        static void Set(BsonDocument document, string path, BsonValue value)
        {
            string[] segments = path.Split('.');
            BsonDocument current = document;
            for (int index = 0; index < segments.Length - 1; index++)
            {
                if (!current.TryGetValue(segments[index], out BsonValue? next))
                {
                    next = new BsonDocument();
                    current.Add(segments[index], next);
                }

                current = next as BsonDocument ?? throw Overwrites(path);
            }

            if (current.Contains(segments[^1]))
            {
                throw Overwrites(path);
            }

            current.Add(segments[^1], value);
        }

        static ArgumentException Overwrites(string path) =>
            new($"The field '{path}' of a chunk would overwrite another field of it.", parameter);
    }

    private async Task StoreAsync(WriteModel<BsonDocument>[] writes, CancellationToken cancellationToken)
    {
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    BulkWriteResult<BsonDocument> result = await _collection
                        .BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false }, cancellationToken)
                        .ConfigureAwait(false);
                    RequireStored(result);
                    return;
                }
                catch (MongoBulkWriteException<BsonDocument> exception) when (
                    attempt < MaxStoreAttempts &&
                    exception.WriteConcernError is null &&
                    exception.WriteErrors.Count > 0 &&
                    exception.WriteErrors.All(static error => error.Category == ServerErrorCategory.DuplicateKey))
                {
                    // Two calls that add the same new chunk at once can both try to insert it, and the server refuses one. The
                    // chunk is there now, so that one replaces it. An id that is really taken is refused every time.
                    writes = [.. exception.WriteErrors.Select(error => writes[error.Index])];
                }
            }
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw NotStored(exception);
        }
    }

    private async Task ReplaceAsync(
        string source,
        MongoDBChunk[] chunks,
        BsonDocument[] documents,
        string? tenant,
        CancellationToken cancellationToken)
    {
        WriteModel<BsonDocument>[] writes = Upserts(chunks, documents, tenant);
        FilterDefinition<BsonDocument> stored = Reachable(MongoDBSearchFilter.Equal(_options.SourceIdFieldName, source), tenant);
        FilterDefinition<BsonDocument> stale =
            stored & Builders<BsonDocument>.Filter.Nin(_options.IdFieldName, chunks.Select(static chunk => chunk.Id));
        IClientSessionHandle? session = null;
        try
        {
            session = await _collection.Database.Client
                .StartSessionAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            await session.WithTransactionAsync(
                async (transaction, token) =>
                {
                    try
                    {
                        // Two calls for one source have to meet at a chunk that both change, so that the server makes one of
                        // them start again after the other. What follows need not change any: replacing a chunk by itself
                        // writes nothing. No query sees the mark, because this chunk is then replaced or deleted. It is the
                        // same chunk for everybody who sees the same ones. Two steps, because before MongoDB 7.1 a sharded
                        // collection takes a findAndModify only with its shard key, but an update also with an _id.
                        BsonDocument? first = await _collection
                            .Find(transaction, stored, new FindOptions { Collation = Collation.Simple })
                            .Sort(Builders<BsonDocument>.Sort.Ascending("_id"))
                            .Project<BsonDocument>(Builders<BsonDocument>.Projection.Include("_id"))
                            .FirstOrDefaultAsync(token).ConfigureAwait(false);
                        if (first is not null)
                        {
                            await _collection.UpdateOneAsync(
                                transaction,
                                stored & Builders<BsonDocument>.Filter.Eq("_id", first["_id"]),
                                Builders<BsonDocument>.Update.Set("_replacing", ObjectId.GenerateNewId()),
                                new UpdateOptions { Collation = Collation.Simple },
                                token).ConfigureAwait(false);
                        }

                        DeleteResult deleted = await _collection.DeleteManyAsync(
                            transaction, stale, new DeleteOptions { Collation = Collation.Simple }, token).ConfigureAwait(false);
                        if (!deleted.IsAcknowledged)
                        {
                            throw new MongoDBPersistenceException("MongoDB RAG delete was not acknowledged.");
                        }

                        RequireStored(await _collection.BulkWriteAsync(transaction, writes, cancellationToken: token)
                            .ConfigureAwait(false));

                        // The driver commits with this token, and a cancelled one would leave the transaction open.
                        token.ThrowIfCancellationRequested();
                        return true;
                    }
                    catch (Exception) when (token.IsCancellationRequested)
                    {
                        await MongoDBTransactionSupport.AbortWithOwnDeadlineAsync(transaction).ConfigureAwait(false);
                        throw;
                    }
                },
                // With local, each shard would show the source as of another moment: this call could see the other's change to
                // the marked chunk, so that they do not conflict, and miss a chunk that the other added on another shard.
                new TransactionOptions(
                    readConcern: ReadConcern.Snapshot,
                    readPreference: ReadPreference.Primary,
                    writeConcern: WriteConcern.WMajority),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (session is not null)
        {
            MongoDBTransactionSupport.EndServerTransaction(session, _collection.Database.Client);
            throw;
        }
        catch (Exception exception) when (MongoDBTransactionSupport.IsUnsupported(exception))
        {
            throw new MongoDBCapabilityException(
                "Replacing a source needs a deployment that supports multi-document transactions: a replica set (a single " +
                "node is enough) or a sharded cluster. Nothing was written.",
                exception);
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw NotStored(exception);
        }
        finally
        {
            session?.Dispose();
        }
    }

    private WriteModel<BsonDocument>[] Upserts(MongoDBChunk[] chunks, BsonDocument[] documents, string? tenant) =>
    [
        .. documents.Select((document, index) => new ReplaceOneModel<BsonDocument>(
            Reachable(MongoDBSearchFilter.Equal(_options.IdFieldName, chunks[index].Id), tenant), document)
        {
            Collation = Collation.Simple,
            IsUpsert = true,
        }),
    ];

    private static void RequireStored(BulkWriteResult<BsonDocument> result)
    {
        if (!result.IsAcknowledged)
        {
            throw new MongoDBPersistenceException("MongoDB RAG chunks were not acknowledged as stored.");
        }
    }

    private static Exception NotStored(Exception exception)
    {
        bool taken = exception is MongoBulkWriteException bulk &&
            bulk.WriteErrors.Any(static error => error.Category == ServerErrorCategory.DuplicateKey);
        return DriverFailure.Persistence(
            taken
                ? "MongoDB RAG could not store the chunks: an id is taken by a chunk outside this retriever's tenant " +
                    "or mandatory filter."
                : "MongoDB RAG could not store the chunks.",
            exception);
    }

    // All of them before any write: a model that fails part way through leaves the collection as it was.
    private async Task EmbedAsync(MongoDBChunk[] chunks, BsonDocument[] documents, CancellationToken cancellationToken)
    {
        if (_embeddingGenerator is null)
        {
            return;
        }

        string[] path = _options.VectorFieldName.Split('.');
        for (int start = 0; start < chunks.Length; start += EmbeddingBatchSize)
        {
            // A deadline for each batch: how long all of them take depends on how many there are.
            IEnumerable<string> texts =
                chunks.Skip(start).Take(EmbeddingBatchSize).Select(static chunk => WholeCharacters.Repair(chunk.Text));
            float[][] vectors = await WithPersistenceDeadlineAsync(token => EmbedAsync(texts, token), cancellationToken)
                .ConfigureAwait(false);
            for (int index = 0; index < vectors.Length; index++)
            {
                BsonDocument parent = path.Take(path.Length - 1)
                    .Aggregate(documents[start + index], static (current, segment) => current[segment].AsBsonDocument);
                parent[path[^1]] = new BsonArray(vectors[index]);
            }
        }
    }

    private async Task<long> DeleteAsync(BsonDocument filter, CancellationToken cancellationToken)
    {
        try
        {
            // Exactly: a collection's own collation may take two tenants, or two sources, for one.
            DeleteResult result = await _collection
                .DeleteManyAsync(filter, new DeleteOptions { Collation = Collation.Simple }, cancellationToken)
                .ConfigureAwait(false);
            return result.IsAcknowledged
                ? result.DeletedCount
                : throw new MongoDBPersistenceException("MongoDB RAG delete was not acknowledged.");
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw DriverFailure.Persistence("MongoDB RAG could not delete the source's chunks.", exception);
        }
    }

    private async Task<float[][]> EmbedAsync(
        IEnumerable<string> values,
        CancellationToken cancellationToken)
    {
        if (_embeddingGenerator is null)
        {
            // The constructor requires one for every mode that searches vectors.
            throw new MongoDBConfigurationException("An embedding generator is required for this search mode.");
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
                _vectorDimensions!.Value);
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

    // Whether an option asks a result to be read from the field or from inside it.
    private bool ResultReads(string field) =>
        new[]
        {
            _options.IdFieldName, _options.ChunkTextFieldName, _options.SourceNameFieldName, _options.SourceUrlFieldName,
        }
        .Concat(_options.MetadataFieldNames ?? [])
        .Any(read => read == field || read?.StartsWith(field + ".", StringComparison.Ordinal) == true);

    private (string Id, string Text) ReadChunk(BsonDocument document)
    {
        string id = MapId(FieldPath.Resolve(document, _options.IdFieldName));
        BsonValue text = FieldPath.Resolve(document, _options.ChunkTextFieldName);
        return text.IsString
            ? (id, text.AsString)
            : throw new MongoDBMappingException($"Field '{_options.ChunkTextFieldName}' must be a string.");
    }

    private MongoDBSearchResult MapResult(BsonDocument document, string id, string text)
    {
        double score = MapScore(document);
        // Strip the internal reserved aliases from the fetched document itself (not a copy) before it becomes the public
        // RawDocument; MongoDBSearchResult deep-clones its input. Each result the driver's cursor yields is a fresh document,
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

        return new MongoDBSearchResult(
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

    private Task WriteAsync(Func<CancellationToken, Task> write, CancellationToken cancellationToken) =>
        WithPersistenceDeadlineAsync(
            async token =>
            {
                await write(token).ConfigureAwait(false);
                return true;
            },
            cancellationToken);

    private Task<T> WithPersistenceDeadlineAsync<T>(
        Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken) =>
        WithDeadlineAsync(
            operation, _options.PersistenceTimeout, "MongoDB RAG persistence deadline exceeded.", cancellationToken);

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
}
