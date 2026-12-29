using Microsoft.Agents.AI;
using MongoDB.AgentFramework.Internal;

namespace MongoDB.AgentFramework;

/// <summary>Configuration for MongoDB RAG direct search, with mode-specific defaults and validation.</summary>
public sealed class MongoDBRetrieverOptions
{
    /// <summary>The maximum accepted final result count.</summary>
    internal const int MaxResultsLimit = 1000;

    /// <summary>The maximum accepted ANN candidate count.</summary>
    internal const int MaxNumCandidates = AnnCandidates.Max;

    /// <summary>The maximum number of full-text search field paths.</summary>
    internal const int MaxSearchTextFieldNames = 20;

    /// <summary>The maximum number of metadata field paths.</summary>
    internal const int MaxMetadataFieldNames = 50;

    /// <summary>The maximum number of filter field paths.</summary>
    internal const int MaxFilterFieldNames = 50;

    /// <summary>
    /// The maximum number of documents MongoDB's native <c>$rerank</c> stage accepts per query
    /// (<c>numDocsToRerank</c>), per the documented Atlas Native Reranking limit.
    /// </summary>
    internal const int MaxRerankCandidates = 1000;

    /// <summary>
    /// The Voyage AI reranking model used when <see cref="EnableReranking"/> is set and
    /// <see cref="RerankModel"/> is left unset. <c>rerank-2.5</c> is a generalist reranker available on every
    /// Atlas Native Reranking tier; unlike <c>rerank-3</c>/<c>rerank-3-lite</c> it does not require a dedicated
    /// (M10+) cluster, so it is the safest default.
    /// </summary>
    internal const string DefaultRerankModel = "rerank-2.5";

    /// <summary>Gets or sets the collection that is searched. Required.</summary>
    public string? CollectionName { get; set; }

    /// <summary>Gets or sets the retrieval strategy.</summary>
    public MongoDBSearchMode SearchMode { get; set; } = MongoDBSearchMode.VectorAnn;

    /// <summary>Gets or sets the Vector Search index name used by vector and hybrid modes.</summary>
    public string VectorIndexName { get; set; } = "agent_framework_rag_vector";

    /// <summary>Gets or sets the Search index name used by full-text and hybrid modes.</summary>
    public string SearchIndexName { get; set; } = "agent_framework_rag_search";

    /// <summary>Gets or sets the embedding field path used by vector and hybrid modes.</summary>
    public string VectorFieldName { get; set; } = "embedding";

    /// <summary>
    /// Gets or sets the model that MongoDB embeds chunks with, such as <c>voyage-4</c>. The default,
    /// <see langword="null"/>, uses the embedding generator you give the retriever.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With a model, index setup creates an index that embeds <see cref="ChunkTextFieldName"/> itself, which MongoDB calls
    /// automated embedding. A search sends its text instead of a vector, no vector is stored, and no embedding generator
    /// is needed. <see cref="VectorFieldName"/> is not used. The index has the model's own number of dimensions
    /// unless <see cref="VectorDimensions"/> is set.
    /// </para>
    /// <para>
    /// <b>MongoDB sends the text of every chunk and every search to Voyage AI's models, and bills for it.</b> Creating the
    /// index embeds everything that is in the collection, and setup waits for that: a large collection needs a longer
    /// <see cref="MongoDBIndexSetupOptions.Timeout"/>. Of a longer text only the first 32,000 tokens are embedded, and a
    /// longer search fails.
    /// </para>
    /// <para>
    /// A collection that has vectors of your own needs another <see cref="VectorIndexName"/>: an existing index is never
    /// changed. The other way around, what was stored with a model has no vector, and a generator's index does not find it.
    /// </para>
    /// </remarks>
    public string? AutoEmbedModel { get; set; }

    /// <summary>
    /// Gets or sets how many dimensions the embeddings have. The default, <see langword="null"/>, takes the number that the
    /// embedding generator reports; set it when the generator reports none.
    /// </summary>
    public int? VectorDimensions { get; set; }

    /// <summary>
    /// Gets or sets how the Vector Search index compares vectors. When set, setup creates the index with it and
    /// validation requires it. Unset, setup creates a cosine index, or with <see cref="AutoEmbedModel"/> leaves it to the
    /// server, and validation accepts any.
    /// </summary>
    public MongoDBVectorSimilarity? Similarity { get; set; }

    /// <summary>
    /// Gets or sets the Atlas Search analyzer of the text fields, such as <c>lucene.english</c>, which finds other forms
    /// of a word. When set, setup creates the Search index with it and validation requires it. Unset, setup leaves the
    /// server's standard analyzer and validation accepts any.
    /// </summary>
    public string? SearchAnalyzer { get; set; }

    /// <summary>
    /// Gets or sets the text field paths queried by full-text and hybrid modes. The default, <see langword="null"/>, queries
    /// <see cref="ChunkTextFieldName"/>.
    /// </summary>
    public IReadOnlyList<string>? SearchTextFieldNames { get; set; }

    /// <summary>Gets or sets the document identifier field path.</summary>
    public string IdFieldName { get; set; } = "_id";

    /// <summary>Gets or sets the chunk text field path mapped to <see cref="MongoDBSearchResult.Text"/>.</summary>
    public string ChunkTextFieldName { get; set; } = "text";

    /// <summary>
    /// Gets or sets the field path of the id of the document a chunk is part of, which
    /// <see cref="MongoDBRetriever.AddChunksAsync"/> writes and <see cref="MongoDBRetriever.DeleteSourceAsync"/> deletes by.
    /// </summary>
    public string SourceIdFieldName { get; set; } = "source.id";

    /// <summary>Gets or sets the optional source title/name field path.</summary>
    public string? SourceNameFieldName { get; set; } = "source.name";

    /// <summary>Gets or sets the optional source URL field path.</summary>
    public string? SourceUrlFieldName { get; set; } = "source.url";

    /// <summary>Gets or sets optional metadata field paths mapped into <see cref="MongoDBSearchResult.Metadata"/>.</summary>
    public IReadOnlyList<string>? MetadataFieldNames { get; set; }

    /// <summary>Gets or sets the final result limit, from 1 through 1,000.</summary>
    public int MaxResults { get; set; } = 5;

    /// <summary>
    /// Gets or sets ANN candidates for <see cref="MongoDBSearchMode.VectorAnn"/> and the vector input of
    /// <see cref="MongoDBSearchMode.HybridRrf"/>. The default, <see langword="null"/>, considers 20 for each document the
    /// vector search itself returns, and at least 100. Must be null for <see cref="MongoDBSearchMode.VectorEnn"/> and
    /// <see cref="MongoDBSearchMode.FullText"/>.
    /// </summary>
    public int? NumCandidates { get; set; }

    /// <summary>Gets or sets the hybrid vector-input fusion weight. Defaults to 1.0.</summary>
    public double VectorWeight { get; set; } = 1.0;

    /// <summary>Gets or sets the hybrid text-input fusion weight. Defaults to 1.0.</summary>
    public double TextWeight { get; set; } = 1.0;

    /// <summary>
    /// Gets or sets the <see cref="MongoDBSearchMode.HybridRrf"/> vector-input candidate limit: the
    /// <c>$vectorSearch</c> stage's own <c>limit</c> inside the rank-fusion vector pipeline, bounding candidates
    /// handed to <c>$rankFusion</c> and distinct from the final <see cref="MaxResults"/>. Defaults to 10 for each final
    /// result, and at least 100. Must be null for every mode other than
    /// <see cref="MongoDBSearchMode.HybridRrf"/>.
    /// </summary>
    public int? VectorCandidateLimit { get; set; }

    /// <summary>
    /// Gets or sets the <see cref="MongoDBSearchMode.HybridRrf"/> text-input candidate limit: the <c>$limit</c>
    /// stage after <c>$search</c> inside the rank-fusion text pipeline, bounding candidates handed to
    /// <c>$rankFusion</c> and distinct from the final <see cref="MaxResults"/>. Defaults to the same number as
    /// <see cref="VectorCandidateLimit"/>. Must be null for every mode other than
    /// <see cref="MongoDBSearchMode.HybridRrf"/>.
    /// </summary>
    public int? TextCandidateLimit { get; set; }

    /// <summary>
    /// Gets or sets whether a native <c>$rerank</c> stage is appended after the retrieval stage, reordering the
    /// retrieved candidates with a Voyage AI reranking model so the most relevant chunks come first. Reranking
    /// makes <see cref="MongoDBSearchResult.Score"/> the rerank relevance score and surfaces it again, alongside the
    /// preserved retrieval score, in <see cref="MongoDBSearchResult.ScoreDetails"/>. Defaults to
    /// <see langword="false"/>. Requires MongoDB Atlas on MongoDB 9.0+ with Native Reranking enabled in Project
    /// Settings; it is not available on self-managed or Atlas Local deployments, and is supported for every
    /// search mode except <see cref="MongoDBSearchMode.VectorEnn"/>, whose exact-scan contract cannot over-fetch
    /// the candidates a reranker needs.
    /// </summary>
    public bool EnableReranking { get; set; }

    /// <summary>
    /// Gets or sets the Voyage AI reranking model name passed to <c>$rerank</c> (for example
    /// <c>"rerank-2.5"</c>, <c>"rerank-3"</c>, or a lite variant). Defaults to <see cref="DefaultRerankModel"/>
    /// when reranking is enabled; must be null or whitespace-free when reranking is disabled, and must not be
    /// empty when reranking is enabled. <c>rerank-3</c> and <c>rerank-3-lite</c> additionally require a dedicated
    /// (M10+) Atlas cluster.
    /// </summary>
    public string? RerankModel { get; set; }

    /// <summary>
    /// Gets or sets how many of the best retrieved candidates <c>$rerank</c> reorders (<c>numDocsToRerank</c>), of which the
    /// <see cref="MaxResults"/> best are returned. The default is ten for each result wanted, at least 50 and at most
    /// 1,000, and no more than a <see cref="NumCandidates"/> that you set. Between <see cref="MaxResults"/> and 1,000. Must
    /// be null when <see cref="EnableReranking"/> is <see langword="false"/>.
    /// </summary>
    public int? RerankCandidateCount { get; set; }

    /// <summary>
    /// Gets or sets whether <see cref="MongoDBSearchMode.HybridRrf"/> requests <c>$rankFusion</c>'s
    /// <c>scoreDetails</c> diagnostic metadata. Defaults to <see langword="false"/>, since MongoDB does not
    /// guarantee <c>scoreDetails</c>' internal shape (rag.md: "not a compatibility guarantee"). Must be
    /// <see langword="false"/> for every mode other than <see cref="MongoDBSearchMode.HybridRrf"/>. When
    /// <see cref="EnableReranking"/> is set, <c>$rankFusion</c>'s raw <c>scoreDetails</c> metadata keyword is
    /// unavailable after <c>$rerank</c>, so the captured details document instead carries the preserved retrieval
    /// and rerank scores regardless of this setting.
    /// </summary>
    public bool IncludeScoreDetails { get; set; }

    /// <summary>
    /// Gets or sets a filter that every search has, in every retrieval branch. It is for what is always true of this
    /// retriever; for what depends on the request, see <see cref="TenantFieldName"/> and <see cref="FilterFactory"/>. It
    /// must never be derived from raw BSON or model output.
    /// </summary>
    public MongoDBSearchFilter? MandatoryFilter { get; set; }

    /// <summary>
    /// Gets or sets a filter that depends on the session, asked for on every search. It is given the session of the run
    /// that searches, or the one passed to <see cref="MongoDBRetriever.SearchAsync(string, AgentSession?, MongoDBSearchFilter?, CancellationToken)"/>,
    /// or <see langword="null"/> outside a run; return <see langword="null"/> for no filter. What it returns is added to
    /// <see cref="MandatoryFilter"/> and the tenant, never instead of them. The fields it uses must be in
    /// <see cref="FilterFieldNames"/>. A session's state is stored data: decide who may see what from a source you trust,
    /// and never let the model choose.
    /// </summary>
    public Func<AgentSession?, MongoDBSearchFilter?>? FilterFactory { get; set; }

    /// <summary>
    /// Gets or sets the field paths that a filter of <see cref="FilterFactory"/> or of a single search can use. Index setup
    /// indexes them for filtering, for values of any kind, and validation requires them. The fields of
    /// <see cref="MandatoryFilter"/> and <see cref="TenantFieldName"/> need not be named again. A search whose filter uses
    /// any other field fails with a <see cref="MongoDBConfigurationException"/>.
    /// </summary>
    public IReadOnlyList<string>? FilterFieldNames { get; set; }

    /// <summary>
    /// Gets or sets the field that holds the tenant of a chunk. When set, every search is limited to the tenant of the
    /// identity of its session (see <see cref="MongoDBAgentSessionExtensions.SetMongoDBIdentity"/>), and a search without
    /// one fails. A search before a model call that fails leaves the model without passages; the failure is in the log that
    /// <see cref="MongoDBRetriever.CreateTextSearchProvider"/> was given.
    /// </summary>
    public string? TenantFieldName { get; set; }

    /// <summary>
    /// Gets or sets whether <see cref="TenantFieldName"/> accepts the tenant of a session that was restored, which came with
    /// the stored state rather than from your application. Set it only where nothing but your application can write that
    /// state. <see cref="MongoDBAgentSessionStore"/> sets the identity on every load, so its sessions need no trust.
    /// </summary>
    public bool TrustStoredIdentity { get; set; }

    /// <summary>
    /// Gets or sets the lowest <see cref="MongoDBSearchResult.Score"/> a result can have; lower ones are left out. There is no
    /// default, because what a score means depends on the search mode, the embedding model and the data: measure yours.
    /// With reranking it is the rerank score. It cannot be used with <see cref="MongoDBSearchMode.HybridRrf"/> without
    /// reranking, whose scores only say how results rank.
    /// </summary>
    public double? MinScore { get; set; }

    /// <summary>
    /// Gets or sets the deadline of a whole search, five seconds by default: it runs inside an agent's turn. Set it to
    /// <see langword="null"/> for none.
    /// </summary>
    public TimeSpan? RetrievalTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets or sets the deadline of each step of a write, one minute by default: embedding a batch of 100 chunks, storing a
    /// batch of 1,000, or replacing or deleting what is stored of a source. Adding many chunks can therefore take longer
    /// altogether. Set it to <see langword="null"/> for none. A write that passes it may still have been made; it is safe to
    /// run it again.
    /// </summary>
    public TimeSpan? PersistenceTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Gets or sets whether a search that returns no results also inspects the index or indexes the configured
    /// <see cref="SearchMode"/> queries (the Vector Search index for the vector modes, the Search index for FullText,
    /// both for HybridRrf), once each, and logs a warning for an index that is missing, not yet queryable (the listing's
    /// queryable flag is false), or failed. The empty result is still returned. The inspection is a read-only index
    /// listing: it needs the privilege to list search indexes and adds one <c>listSearchIndexes</c> call per inspected
    /// index to every search that returns nothing, inside <see cref="RetrievalTimeout"/> (a failed inspection is logged at
    /// debug level and never changes the search outcome). It does not check an index's type or definition: a READY,
    /// queryable index of the wrong type or definition is not reported (use the provider's validation methods for that).
    /// For <see cref="MongoDBSearchMode.HybridRrf"/> the capability pre-check already reports a missing or not-ready index
    /// as an exception, so the diagnosis covers an index that regresses within that check's cache window.
    /// It is on by default; <see langword="false"/> makes no extra call.
    /// </summary>
    public bool DiagnoseEmptySearch { get; set; } = true;

    /// <summary>Validates all options without contacting MongoDB.</summary>
    internal void Validate()
    {
        Internal.FieldPath.Validate(IdFieldName, nameof(IdFieldName));
        Internal.FieldPath.Validate(ChunkTextFieldName, nameof(ChunkTextFieldName));
        Internal.FieldPath.Validate(SourceIdFieldName, nameof(SourceIdFieldName));
        if (SourceNameFieldName is not null)
        {
            Internal.FieldPath.Validate(SourceNameFieldName, nameof(SourceNameFieldName));
        }

        if (SourceUrlFieldName is not null)
        {
            Internal.FieldPath.Validate(SourceUrlFieldName, nameof(SourceUrlFieldName));
        }

        ValidateMetadataFieldNames();

        _ = Similarity?.ToIndexValue();
        if (SearchAnalyzer is not null)
        {
            OptionChecks.RequireText(SearchAnalyzer, nameof(SearchAnalyzer));
        }

        if (MaxResults is < 1 or > MaxResultsLimit)
        {
            throw new MongoDBConfigurationException($"MaxResults must be between 1 and {MaxResultsLimit}.");
        }

        ValidateRerankConfiguration();
        ValidateFilterFieldNames();
        ValidateMinScore();

        // Only validate the vector/search configuration a mode actually reads, per the search-mode option contract
        // in docs/spec/features/rag.md: vector-only modes must not require search index/field configuration, and
        // FullText must not require vector index/field configuration. Hybrid RRF is the only mode that reads both.
        switch (SearchMode)
        {
            case MongoDBSearchMode.VectorAnn:
                ValidateVectorConfiguration();
                ValidateNumCandidates();
                RequireHybridOnlyOptionsUnset();
                break;
            case MongoDBSearchMode.VectorEnn:
                ValidateVectorConfiguration();
                if (NumCandidates is not null)
                {
                    throw new MongoDBConfigurationException(
                        "NumCandidates must not be set for VectorEnn (exact) search.");
                }

                RequireHybridOnlyOptionsUnset();
                break;
            case MongoDBSearchMode.FullText:
                ValidateSearchConfiguration();
                if (AutoEmbedModel is not null)
                {
                    throw new MongoDBConfigurationException($"{nameof(AutoEmbedModel)} is not used with FullText search.");
                }

                if (NumCandidates is not null)
                {
                    throw new MongoDBConfigurationException(
                        "NumCandidates is not used with FullText search.");
                }

                RequireHybridOnlyOptionsUnset();
                break;
            case MongoDBSearchMode.HybridRrf:
                ValidateVectorConfiguration();
                ValidateSearchConfiguration();
                ValidateNumCandidates();
                ValidateCandidateLimit(VectorCandidateLimit, nameof(VectorCandidateLimit));
                ValidateCandidateLimit(TextCandidateLimit, nameof(TextCandidateLimit));
                ValidateVectorCandidateRelationship();
                if (VectorWeight <= 0 && TextWeight <= 0)
                {
                    throw new MongoDBConfigurationException(
                        "At least one of VectorWeight or TextWeight must be greater than zero.");
                }

                break;
            default:
                throw new MongoDBConfigurationException($"Unsupported search mode '{SearchMode}'.");
        }

        ValidateWeight(VectorWeight, nameof(VectorWeight));
        ValidateWeight(TextWeight, nameof(TextWeight));

        OptionChecks.RequirePositive(RetrievalTimeout, nameof(RetrievalTimeout));
        OptionChecks.RequirePositive(PersistenceTimeout, nameof(PersistenceTimeout));
    }

    /// <summary>Validates this instance and returns an independent, immutable snapshot copy.</summary>
    internal MongoDBRetrieverOptions Copy()
    {
        Validate();
        return new MongoDBRetrieverOptions
        {
            CollectionName = CollectionName,
            SearchMode = SearchMode,
            VectorIndexName = VectorIndexName,
            SearchIndexName = SearchIndexName,
            VectorFieldName = VectorFieldName,
            AutoEmbedModel = AutoEmbedModel,
            VectorDimensions = VectorDimensions,
            Similarity = Similarity,
            SearchAnalyzer = SearchAnalyzer,
            SearchTextFieldNames = [.. SearchTextFieldNames ?? [ChunkTextFieldName]],
            IdFieldName = IdFieldName,
            ChunkTextFieldName = ChunkTextFieldName,
            SourceIdFieldName = SourceIdFieldName,
            SourceNameFieldName = SourceNameFieldName,
            SourceUrlFieldName = SourceUrlFieldName,
            MetadataFieldNames = MetadataFieldNames is null ? null : [.. MetadataFieldNames],
            MaxResults = MaxResults,
            NumCandidates = NumCandidates,
            VectorWeight = VectorWeight,
            TextWeight = TextWeight,
            VectorCandidateLimit = VectorCandidateLimit,
            TextCandidateLimit = TextCandidateLimit,
            EnableReranking = EnableReranking,
            RerankModel = RerankModel,
            RerankCandidateCount = RerankCandidateCount,
            IncludeScoreDetails = IncludeScoreDetails,
            MandatoryFilter = MandatoryFilter,
            FilterFactory = FilterFactory,
            FilterFieldNames = FilterFieldNames is null ? null : [.. FilterFieldNames],
            TenantFieldName = TenantFieldName,
            TrustStoredIdentity = TrustStoredIdentity,
            MinScore = MinScore,
            RetrievalTimeout = RetrievalTimeout,
            PersistenceTimeout = PersistenceTimeout,
            DiagnoseEmptySearch = DiagnoseEmptySearch,
        };
    }

    private void ValidateVectorConfiguration()
    {
        Internal.IndexName.Validate(VectorIndexName, nameof(VectorIndexName));
        Internal.FieldPath.Validate(VectorFieldName, nameof(VectorFieldName));
        if (AutoEmbedModel is not null)
        {
            OptionChecks.RequireText(AutoEmbedModel, nameof(AutoEmbedModel));
        }

        if (VectorDimensions is { } dimensions)
        {
            EmbeddingValidator.ValidateDimensions(dimensions);
        }
    }

    private void ValidateSearchConfiguration()
    {
        Internal.IndexName.Validate(SearchIndexName, nameof(SearchIndexName));
        ValidateSearchTextFieldNames();
    }

    private void ValidateNumCandidates()
    {
        if (NumCandidates is not { } candidates)
        {
            return;
        }

        if (candidates is < 1 or > MaxNumCandidates)
        {
            throw new MongoDBConfigurationException(
                $"NumCandidates must be between 1 and {MaxNumCandidates}.");
        }

        if (candidates < MaxResults)
        {
            throw new MongoDBConfigurationException("NumCandidates must be at least MaxResults.");
        }
    }

    /// <summary>
    /// Guards <see cref="VectorCandidateLimit"/>/<see cref="TextCandidateLimit"/>/<see cref="IncludeScoreDetails"/>
    /// for every mode other than <see cref="MongoDBSearchMode.HybridRrf"/>: they configure only the
    /// <c>$rankFusion</c> pipeline, so a caller-configured value would be silently unusable in every other mode.
    /// </summary>
    private void RequireHybridOnlyOptionsUnset()
    {
        if (VectorCandidateLimit is not null)
        {
            throw new MongoDBConfigurationException(
                $"{nameof(VectorCandidateLimit)} is only used with {MongoDBSearchMode.HybridRrf}.");
        }

        if (TextCandidateLimit is not null)
        {
            throw new MongoDBConfigurationException(
                $"{nameof(TextCandidateLimit)} is only used with {MongoDBSearchMode.HybridRrf}.");
        }

        if (IncludeScoreDetails)
        {
            throw new MongoDBConfigurationException(
                $"{nameof(IncludeScoreDetails)} is only used with {MongoDBSearchMode.HybridRrf}.");
        }
    }

    private static void ValidateCandidateLimit(int? limit, string name)
    {
        if (limit is not { } value)
        {
            return;
        }

        if (value is < 1 or > MaxNumCandidates)
        {
            throw new MongoDBConfigurationException($"{name} must be between 1 and {MaxNumCandidates}.");
        }
    }

    /// <summary>
    /// Guards the reranking options for every search mode. When reranking is disabled, a caller-configured
    /// <see cref="RerankModel"/>/<see cref="RerankCandidateCount"/> would be silently unusable, so both must be
    /// unset -- the same fail-fast contract <see cref="RequireHybridOnlyOptionsUnset"/> applies to the
    /// Hybrid-only options. <see cref="MongoDBSearchMode.VectorEnn"/> cannot rerank at all: exact search is a
    /// full scan whose contract returns exactly <c>limit</c> results, so the pipeline cannot over-fetch the
    /// candidate pool a reranker needs, and configuring it would silently rerank only a <see cref="MaxResults"/>-sized
    /// window.
    /// </summary>
    private void ValidateRerankConfiguration()
    {
        if (!EnableReranking)
        {
            if (RerankModel is not null)
            {
                throw new MongoDBConfigurationException(
                    $"{nameof(RerankModel)} is only used when {nameof(EnableReranking)} is true.");
            }

            if (RerankCandidateCount is not null)
            {
                throw new MongoDBConfigurationException(
                    $"{nameof(RerankCandidateCount)} is only used when {nameof(EnableReranking)} is true.");
            }

            return;
        }

        if (SearchMode == MongoDBSearchMode.VectorEnn)
        {
            throw new MongoDBConfigurationException(
                $"{nameof(EnableReranking)} is not supported with {MongoDBSearchMode.VectorEnn}: exact search " +
                "cannot over-fetch the candidate pool a reranker needs. Use VectorAnn, FullText, or HybridRrf.");
        }

        if (RerankModel is not null && string.IsNullOrWhiteSpace(RerankModel))
        {
            throw new MongoDBConfigurationException($"{nameof(RerankModel)} must not be empty.");
        }

        if (RerankCandidateCount is { } candidates)
        {
            if (candidates is < 1 or > MaxRerankCandidates)
            {
                throw new MongoDBConfigurationException(
                    $"{nameof(RerankCandidateCount)} must be between 1 and {MaxRerankCandidates}.");
            }

            if (candidates < MaxResults)
            {
                // $rerank never expands the set it is handed, so a smaller candidate count would silently cap
                // the final result count below the configured MaxResults.
                throw new MongoDBConfigurationException(
                    $"{nameof(RerankCandidateCount)} must be at least MaxResults.");
            }
        }
    }

    /// <summary>
    /// <c>$vectorSearch</c> requires its ANN candidate pool (<c>numCandidates</c>) to be at least its own result
    /// <c>limit</c>. For Hybrid, that limit is <see cref="VectorCandidateLimit"/> -- the vector input's own
    /// <c>$vectorSearch.limit</c> fed into <c>$rankFusion</c> -- not the final <see cref="MaxResults"/>, so this checks
    /// the effective (explicit-or-default) values of both in addition to (not instead of)
    /// <see cref="ValidateNumCandidates"/>'s separate <see cref="NumCandidates"/> &gt;= <see cref="MaxResults"/> check.
    /// </summary>
    private void ValidateVectorCandidateRelationship()
    {
        int effectiveVectorCandidateLimit = EffectiveVectorCandidateLimit();
        int effectiveNumCandidates = NumCandidates ?? AnnCandidates.Default(effectiveVectorCandidateLimit);
        if (effectiveNumCandidates < effectiveVectorCandidateLimit)
        {
            throw new MongoDBConfigurationException(
                $"NumCandidates ({effectiveNumCandidates}) must be at least VectorCandidateLimit " +
                $"({effectiveVectorCandidateLimit}).");
        }
    }

    /// <summary>
    /// The default <see cref="VectorCandidateLimit"/> and <see cref="TextCandidateLimit"/>: how many documents each input
    /// hands to fusion.
    /// </summary>
    internal static int DefaultHybridLimit(int topK) =>
        Math.Min(MaxNumCandidates, Math.Max(topK * 10, 100));

    /// <summary>
    /// How many candidates <c>$rerank</c> is given. Reranking only improves on the retrieval order if it sees more than will
    /// be returned, so the default is wider than <see cref="MaxResults"/>, but never wider than the candidates the
    /// application lets a vector search consider.
    /// </summary>
    internal int EffectiveRerankCandidateCount()
    {
        if (RerankCandidateCount is { } configured)
        {
            return configured;
        }

        int wanted = Math.Min(MaxRerankCandidates, Math.Max(MaxResults * 10, 50));
        return NumCandidates is { } candidates ? Math.Max(MaxResults, Math.Min(wanted, candidates)) : wanted;
    }

    /// <summary>How many documents Hybrid's vector input hands to fusion: enough for the reranker, if there is one.</summary>
    internal int EffectiveVectorCandidateLimit()
    {
        if (VectorCandidateLimit is { } configured)
        {
            return configured;
        }

        int reranked = EnableReranking ? EffectiveRerankCandidateCount() : 0;
        return Math.Max(DefaultHybridLimit(MaxResults), Math.Min(reranked, NumCandidates ?? reranked));
    }

    /// <summary>How many documents Hybrid's text input hands to fusion: enough for the reranker, if there is one.</summary>
    internal int EffectiveTextCandidateLimit() =>
        TextCandidateLimit ??
        Math.Max(DefaultHybridLimit(MaxResults), EnableReranking ? EffectiveRerankCandidateCount() : 0);

    private void ValidateSearchTextFieldNames()
    {
        if (SearchTextFieldNames is null)
        {
            return;
        }

        if (SearchTextFieldNames.Count == 0)
        {
            throw new MongoDBConfigurationException(
                "SearchTextFieldNames must contain at least one field path.");
        }

        if (SearchTextFieldNames.Count > MaxSearchTextFieldNames)
        {
            throw new MongoDBConfigurationException(
                $"SearchTextFieldNames must not exceed {MaxSearchTextFieldNames} entries.");
        }

        foreach (string field in SearchTextFieldNames)
        {
            Internal.FieldPath.Validate(field, nameof(SearchTextFieldNames));
        }
    }

    private void ValidateFilterFieldNames()
    {
        if (TenantFieldName is not null)
        {
            Internal.FieldPath.Validate(TenantFieldName, nameof(TenantFieldName));
        }

        if (FilterFieldNames is null)
        {
            return;
        }

        if (FilterFieldNames.Count > MaxFilterFieldNames)
        {
            throw new MongoDBConfigurationException(
                $"{nameof(FilterFieldNames)} must not exceed {MaxFilterFieldNames} entries.");
        }

        foreach (string field in FilterFieldNames)
        {
            Internal.FieldPath.Validate(field, nameof(FilterFieldNames));
        }
    }

    private void ValidateMinScore()
    {
        if (MinScore is not { } minimum)
        {
            return;
        }

        if (!double.IsFinite(minimum))
        {
            throw new MongoDBConfigurationException($"{nameof(MinScore)} must be finite.");
        }

        if (SearchMode == MongoDBSearchMode.HybridRrf && !EnableReranking)
        {
            throw new MongoDBConfigurationException(
                $"{nameof(MinScore)} cannot be used with {MongoDBSearchMode.HybridRrf} without reranking: a fused score " +
                "only says how results rank.");
        }
    }

    private void ValidateMetadataFieldNames()
    {
        if (MetadataFieldNames is null)
        {
            return;
        }

        if (MetadataFieldNames.Count > MaxMetadataFieldNames)
        {
            throw new MongoDBConfigurationException(
                $"MetadataFieldNames must not exceed {MaxMetadataFieldNames} entries.");
        }

        foreach (string field in MetadataFieldNames)
        {
            Internal.FieldPath.Validate(field, nameof(MetadataFieldNames));
        }
    }

    private static void ValidateWeight(double weight, string name)
    {
        if (double.IsNaN(weight) || double.IsInfinity(weight))
        {
            throw new MongoDBConfigurationException($"{name} must be finite.");
        }

        if (weight < 0)
        {
            throw new MongoDBConfigurationException($"{name} must not be negative.");
        }
    }
}
