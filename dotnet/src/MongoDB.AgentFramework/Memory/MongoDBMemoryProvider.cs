using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework;

/// <summary>
/// Stores scoped conversation messages and supplies semantic Memory through the
/// public Agent Framework context-provider lifecycle.
/// </summary>
public sealed class MongoDBMemoryProvider : AIContextProvider, IAsyncDisposable
{
    // Not system: that is the application's instruction, not something anyone said, and recalled it could steer a later run.
    private static readonly HashSet<string> AllowedRoles =
        new(["user", "assistant"], StringComparer.Ordinal);
    private static readonly IReadOnlyList<string> ProviderStateKeys =
        ["mongodb_memory_pending_batches"];

    /// <summary>Marks the message that carries recalled memories, so it is never stored as a memory itself.</summary>
    internal const string GeneratedTagKey = "_memory_generated";

    private static readonly CreateIndexModel<BsonDocument>[] IndexDefinitions =
    [
        // _id last: a list returns a user's memories in that order.
        new(
            Builders<BsonDocument>.IndexKeys.Ascending("application_id").Ascending("user_id").Ascending("_id"),
            new CreateIndexOptions<BsonDocument> { Name = "memory_scope" }),
        new(
            Builders<BsonDocument>.IndexKeys.Ascending("expires_at"),
            new CreateIndexOptions<BsonDocument>
            {
                Name = "memory_expiration_ttl",
                ExpireAfter = TimeSpan.Zero,
                PartialFilterExpression = new BsonDocument("expires_at", new BsonDocument("$type", "date")),
            }),
    ];

    private const int RetryStateVersion = 1;
    private const int ProblemNone = 0;
    private const int ProblemMissing = 1;
    private const int ProblemNotQueryable = 2;
    private const int ProblemFailed = 3;

    // The last index problem DiagnoseEmptySearch warned about (ProblemNone once the index was seen healthy).
    private int _diagnosedProblem;

    /// <summary>
    /// Test-only seam for the clock that bounds readiness waits; defaults to <see cref="TimeProvider.System"/> and
    /// is never part of the public construction surface.
    /// </summary>
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    private readonly IMongoCollection<BsonDocument> _collection;
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embeddingGenerator;
    private readonly MongoDBMemoryProviderOptions _options;
    private readonly int _vectorDimensions;
    private readonly MongoDBVectorSearchIndexDefinition _indexDefinition;
    private readonly OwnedResource<IMongoClient>? _client;
    private readonly ILogger<MongoDBMemoryProvider> _logger;
    private readonly object _retryLock = new();
    private readonly RetryState _directRetryState = new();
    private readonly AbandonedSaves _abandonedDirectSaves = new();
    private readonly HashSet<string> _activeRetryAttempts = [];

    /// <summary>Defines immutable storage and retrieval scopes for an invocation.</summary>
    public sealed class State
    {
        /// <summary>Creates state. A run searches the scope it stores under, unless another is given.</summary>
        public State(
            MongoDBMemoryScope storageScope,
            MongoDBMemoryScope? searchScope = null)
        {
            StorageScope = storageScope ?? throw new ArgumentNullException(nameof(storageScope));
            storageScope.RequireStorable();
            SearchScope = searchScope ?? storageScope;
        }

        /// <summary>Gets the persistence authorization scope.</summary>
        public MongoDBMemoryScope StorageScope { get; }

        /// <summary>Gets the retrieval authorization scope.</summary>
        public MongoDBMemoryScope SearchScope { get; }
    }

    /// <summary>Creates a provider over an injected database, which remains caller-owned.</summary>
    public MongoDBMemoryProvider(
        IMongoDatabase database,
        string collectionName,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        int vectorDimensions,
        MongoDBMemoryProviderOptions options,
        ILogger<MongoDBMemoryProvider>? logger = null)
        : this(
            (database ?? throw new ArgumentNullException(nameof(database)))
                .GetCollection<BsonDocument>(
                    MongoDBMemoryProviderOptions.RequireText(
                        collectionName,
                        nameof(collectionName))),
            embeddingGenerator,
            vectorDimensions,
            options,
            logger)
    {
    }

    /// <summary>Creates a provider over an injected collection, which remains caller-owned.</summary>
    public MongoDBMemoryProvider(
        IMongoCollection<BsonDocument> collection,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        int vectorDimensions,
        MongoDBMemoryProviderOptions options,
        ILogger<MongoDBMemoryProvider>? logger = null)
        : this(
            collection,
            new ValidatedOptions<PreparedConfiguration>(PrepareOptions(options, vectorDimensions)),
            embeddingGenerator,
            vectorDimensions,
            logger)
    {
    }

    /// <summary>
    /// An already-validated Memory configuration snapshot: the trimmed/validated options and the index definition
    /// derived from them, produced exactly once by <see cref="PrepareOptions"/>. Constructing
    /// <see cref="MongoDBVectorSearchIndexDefinition"/> independently (and more strictly) validates
    /// <see cref="MongoDBMemoryProviderOptions.IndexName"/> against <see cref="Internal.IndexName"/>'s allowlist,
    /// so this must happen inside <see cref="PrepareOptions"/> -- entirely before the connection-string family
    /// below creates an owned client -- rather than in the "core" constructor. Otherwise a bad index/field name
    /// would only throw after the owned client already existed, and since no <see cref="MongoDBMemoryProvider"/>
    /// instance would ever exist to dispose it, that client would leak.
    /// </summary>
    private readonly record struct PreparedConfiguration(
        MongoDBMemoryProviderOptions Options,
        MongoDBVectorSearchIndexDefinition IndexDefinition);

    /// <summary>
    /// Core constructor accepting an already-validated, independent configuration snapshot (produced exactly once
    /// by <see cref="PrepareOptions"/>), so this never re-copies, re-validates, or re-derives caller-supplied
    /// options (or <paramref name="vectorDimensions"/>) a second time. This matters for the
    /// connection-string-owned-client family below: if that validation/derivation ran again after the owned client
    /// already existed and it ever threw, the client would leak, since no <see cref="MongoDBMemoryProvider"/>
    /// instance would ever exist to dispose it.
    /// </summary>
    private MongoDBMemoryProvider(
        IMongoCollection<BsonDocument> collection,
        ValidatedOptions<PreparedConfiguration> prepared,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        int vectorDimensions,
        ILogger<MongoDBMemoryProvider>? logger)
        : base(
            prepared.Value.Options.SearchInputMessageFilter,
            prepared.Value.Options.StorageInputRequestMessageFilter,
            prepared.Value.Options.StorageInputResponseMessageFilter)
    {
        _options = prepared.Value.Options;
        _indexDefinition = prepared.Value.IndexDefinition;
        _collection = collection ?? throw new ArgumentNullException(nameof(collection));
        _embeddingGenerator = embeddingGenerator ??
            throw new ArgumentNullException(nameof(embeddingGenerator));
        _vectorDimensions = vectorDimensions;
        _logger = logger ?? NullLogger<MongoDBMemoryProvider>.Instance;
    }

    /// <summary>Creates a provider over an injected client, which remains caller-owned.</summary>
    public MongoDBMemoryProvider(
        IMongoClient client,
        string databaseName,
        string collectionName,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        int vectorDimensions,
        MongoDBMemoryProviderOptions options,
        ILogger<MongoDBMemoryProvider>? logger = null)
        : this(
            (client ?? throw new ArgumentNullException(nameof(client))).GetDatabase(
                MongoDBMemoryProviderOptions.RequireText(databaseName, nameof(databaseName))),
            collectionName,
            embeddingGenerator,
            vectorDimensions,
            options,
            logger)
    {
    }

    /// <summary>Creates a provider-owned client from a connection string.</summary>
    public MongoDBMemoryProvider(
        string connectionString,
        string databaseName,
        string collectionName,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        int vectorDimensions,
        MongoDBMemoryProviderOptions options,
        ILogger<MongoDBMemoryProvider>? logger = null)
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
    internal MongoDBMemoryProvider(
        string connectionString,
        string databaseName,
        string collectionName,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        int vectorDimensions,
        MongoDBMemoryProviderOptions options,
        ILogger<MongoDBMemoryProvider>? logger,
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

    private MongoDBMemoryProvider(
        (OwnedResource<IMongoClient> Client,
         IMongoCollection<BsonDocument> Collection,
         PreparedConfiguration Prepared) connected,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        int vectorDimensions,
        ILogger<MongoDBMemoryProvider>? logger)
        : this(
            connected.Collection,
            new ValidatedOptions<PreparedConfiguration>(connected.Prepared),
            embeddingGenerator,
            vectorDimensions,
            logger)
    {
        _client = connected.Client;
    }

    /// <summary>
    /// Validates every constructor argument that does not require a MongoDB client -- including
    /// <paramref name="options"/>, <paramref name="vectorDimensions"/>, and the derived index definition (all via
    /// <see cref="PrepareOptions"/>), plus <paramref name="embeddingGenerator"/> -- entirely before creating an owned
    /// client, and disposes that client if the subsequent database/collection resolution step fails. Mirrors <see cref="MongoDBRAGProvider"/>'s and
    /// <see cref="MongoDBMemoryIndexManager"/>'s equivalent construction-exception-safety design.
    /// </summary>
    private static (OwnedResource<IMongoClient> Client,
        IMongoCollection<BsonDocument> Collection,
        PreparedConfiguration Prepared) Connect(
        string connectionString,
        string databaseName,
        string collectionName,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        int vectorDimensions,
        MongoDBMemoryProviderOptions options,
        Func<string, IMongoClient>? clientFactory)
    {
        PreparedConfiguration prepared = PrepareOptions(options, vectorDimensions);
        ArgumentNullException.ThrowIfNull(embeddingGenerator);
        string validDatabaseName = MongoDBMemoryProviderOptions.RequireText(databaseName, nameof(databaseName));
        string validCollectionName =
            MongoDBMemoryProviderOptions.RequireText(collectionName, nameof(collectionName));

        OwnedResource<IMongoClient> client =
            MongoClientFactory.FromConnectionString(connectionString, clientFactory);
        try
        {
            IMongoCollection<BsonDocument> collection = client.Value
                .GetDatabase(validDatabaseName)
                .GetCollection<BsonDocument>(validCollectionName);
            return (client, collection, prepared);
        }
        catch
        {
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    /// <summary>
    /// Validates <paramref name="vectorDimensions"/>, produces a single independent, validated options snapshot
    /// via <see cref="MongoDBMemoryProviderOptions.Copy"/>, and derives the index definition from that snapshot --
    /// all in one place, called exactly once per construction path (whether or not an owned client is created), so
    /// a caller-supplied <see cref="MongoDBMemoryProviderOptions"/> is never copied/validated twice and the index
    /// definition (whose construction independently validates <see cref="MongoDBMemoryProviderOptions.IndexName"/>,
    /// <see cref="MongoDBMemoryProviderOptions.VectorFieldName"/>, and
    /// <see cref="MongoDBMemoryProviderOptions.Similarity"/>) is never derived after an owned client already
    /// exists.
    /// </summary>
    private static PreparedConfiguration PrepareOptions(
        MongoDBMemoryProviderOptions options,
        int vectorDimensions)
    {
        ArgumentNullException.ThrowIfNull(options);
        MongoDBMemoryProviderOptions validated = options.Copy();
        if (vectorDimensions <= 0)
        {
            throw new MongoDBConfigurationException(
                "vectorDimensions must be a positive integer.");
        }

        var indexDefinition = new MongoDBVectorSearchIndexDefinition(
            validated.IndexName,
            validated.VectorFieldName,
            vectorDimensions,
            validated.Similarity,
            ["tenant_id", "application_id", "agent_id", "user_id", "session_id"]);

        return new PreparedConfiguration(validated, indexDefinition);
    }

    /// <summary>Gets whether the provider owns its MongoDB client.</summary>
    public bool OwnsClient => _client?.OwnsValue is true;

    /// <inheritdoc />
    public override IReadOnlyList<string> StateKeys => ProviderStateKeys;

    /// <summary>Batch-embeds and stores eligible messages under an explicit scope.</summary>
    public Task<int> StoreAsync(
        IEnumerable<ChatMessage> messages,
        MongoDBMemoryScope scope,
        CancellationToken cancellationToken = default) =>
        StoreCoreAsync(messages, scope, sessionState: null, cancellationToken);

    private Task<int> StoreFrameworkAsync(
        IEnumerable<ChatMessage> messages,
        MongoDBMemoryScope scope,
        AgentSessionStateBag? sessionState,
        CancellationToken cancellationToken) =>
        StoreCoreAsync(messages, scope, sessionState, cancellationToken);

    private Task<int> StoreCoreAsync(
        IEnumerable<ChatMessage> messages,
        MongoDBMemoryScope scope,
        AgentSessionStateBag? sessionState,
        CancellationToken cancellationToken) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.Persist,
            mode: null,
            () => WithDeadlineAsync(
                token => StoreCoreInnerAsync(messages, scope, sessionState, token),
                _options.PersistenceTimeout,
                "MongoDB Memory persistence deadline exceeded.",
                cancellationToken),
            static count => new MongoDBTelemetryResult(
                count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                count,
                CandidateBucket: null),
            cancellationToken);

    private async Task<int> StoreCoreInnerAsync(
        IEnumerable<ChatMessage> messages,
        MongoDBMemoryScope scope,
        AgentSessionStateBag? sessionState,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(scope);
        scope.RequireStorable();
        ChatMessage[] eligible = messages.Where(IsEligible).ToArray();
        if (eligible.Length == 0)
        {
            return 0;
        }

        float[][] vectors = await EmbedAsync(
            eligible.Select(static message => message.Text!),
            cancellationToken).ConfigureAwait(false);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        IReadOnlyDictionary<string, string> scopeFields = scope.ToFields();
        string fingerprint = BatchFingerprint(eligible, scopeFields);
        string?[] fallbackKeys = eligible
            .Select((message, index) =>
                string.IsNullOrWhiteSpace(message.MessageId) ? FallbackKey(message, scopeFields, index) : null)
            .ToArray();
        RetryAttempt? retryAttempt = fallbackKeys.Any(static key => key is not null)
            ? BeginRetryAttempt(fingerprint, fallbackKeys.OfType<string>(), sessionState)
            : null;
        var documents = new BsonDocument[eligible.Length];
        for (int index = 0; index < eligible.Length; index++)
        {
            ChatMessage message = eligible[index];
            string id = fallbackKeys[index] is { } key
                ? retryAttempt!.Ids[key]
                : Hash($"{StableScope(scopeFields)}|message={message.MessageId}");
            var document = new BsonDocument
            {
                { "_id", id },
                { "role", message.Role.Value },
                { "content", message.Text },
                { "created_at", now.UtcDateTime },
            };
            AddScope(document, scopeFields);
            SetFieldPath(document, _options.VectorFieldName, new BsonArray(vectors[index]));
            if (!string.IsNullOrWhiteSpace(message.MessageId))
            {
                document.Add("message_id", message.MessageId);
            }

            if (!string.IsNullOrWhiteSpace(message.AuthorName))
            {
                document.Add("author_name", message.AuthorName);
            }

            if (_options.Retention is { } retention)
            {
                document.Add("expires_at", now.Add(retention).UtcDateTime);
            }

            documents[index] = document;
        }

        if (retryAttempt is not null)
        {
            PersistRetryAttempt(retryAttempt, sessionState);
        }

        try
        {
            // The driver would refuse such a document with a FormatException, possibly after sending part of the batch.
            foreach (BsonDocument document in documents)
            {
                int size = BsonDocumentLimits.Measure(document);
                if (size > BsonDocumentLimits.MaxDocumentBytes)
                {
                    throw BsonDocumentLimits.Oversized("A Memory message", size);
                }
            }

            await _collection.InsertManyAsync(
                documents,
                new InsertManyOptions { IsOrdered = false },
                cancellationToken).ConfigureAwait(false);
            FinishRetryAttempt(retryAttempt, sessionState, succeeded: true);
            return documents.Length;
        }
        catch (MongoBulkWriteException<BsonDocument> exception)
            when (exception.WriteErrors.Count > 0 &&
                  exception.WriteErrors.All(static error => error.Code == 11000) &&
                  exception.WriteConcernError is null)
        {
            FinishRetryAttempt(retryAttempt, sessionState, succeeded: true);
            return documents.Length - exception.WriteErrors.Count;
        }
        catch (Exception exception)
        {
            // Whatever ended the attempt, the next one must reuse its ids: the write may have reached the server.
            FinishRetryAttempt(retryAttempt, sessionState, succeeded: false);
            if (exception is MongoException or TimeoutException)
            {
                throw new MongoDBPersistenceException("MongoDB Memory persistence failed.", exception);
            }

            throw;
        }
    }

    /// <summary>Searches Memory with mandatory scope filters inside <c>$vectorSearch</c>.</summary>
    public Task<IReadOnlyList<MongoDBMemorySearchResult>> SearchAsync(
        string query,
        MongoDBMemoryScope scope,
        int? maxResults = null,
        bool? exact = null,
        CancellationToken cancellationToken = default) =>
        SearchCoreAsync(query, scope, excludedSessionId: null, maxResults, exact, cancellationToken);

    private Task<IReadOnlyList<MongoDBMemorySearchResult>> SearchCoreAsync(
        string query,
        MongoDBMemoryScope scope,
        string? excludedSessionId,
        int? maxResults,
        bool? exact,
        CancellationToken cancellationToken)
    {
        MongoDBMemoryProviderOptions.RequireText(query, nameof(query));
        ArgumentNullException.ThrowIfNull(scope);
        int limit = maxResults ?? _options.MaxResults;
        if (limit is < 1 or > 100)
        {
            throw new MongoDBConfigurationException("maxResults must be between 1 and 100.");
        }

        bool useExact = exact ?? _options.Exact;
        string mode = useExact ? MongoDBTelemetryMode.Enn : MongoDBTelemetryMode.Ann;
        string? candidateBucket = useExact
            ? null
            : MongoDBCandidateBucket.Bucket(NumCandidates(limit));

        return MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.Retrieve,
            mode,
            () => WithDeadlineAsync(
                token => SearchCoreInnerAsync(query, scope, excludedSessionId, limit, useExact, token),
                _options.RetrievalTimeout,
                "MongoDB Memory retrieval deadline exceeded.",
                cancellationToken),
            results => new MongoDBTelemetryResult(
                results.Count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                results.Count,
                candidateBucket),
            cancellationToken);
    }

    private int NumCandidates(int limit) => Math.Max(_options.NumCandidates ?? AnnCandidates.Default(limit), limit);

    private async Task<IReadOnlyList<MongoDBMemorySearchResult>> SearchCoreInnerAsync(
        string query,
        MongoDBMemoryScope scope,
        string? excludedSessionId,
        int limit,
        bool useExact,
        CancellationToken cancellationToken)
    {
        float[] vector = (await EmbedAsync([query], cancellationToken).ConfigureAwait(false))[0];
        BsonDocument filter = ScopeDocument(scope);
        if (excludedSessionId is not null)
        {
            // Also matches a memory without a session, which belongs to no conversation.
            filter.Add("session_id", new BsonDocument("$ne", excludedSessionId));
        }

        var vectorSearch = new BsonDocument
        {
            { "index", _options.IndexName },
            { "path", _options.VectorFieldName },
            { "queryVector", new BsonArray(vector) },
            { "limit", limit },
            { "filter", filter },
        };
        if (useExact)
        {
            vectorSearch.Add("exact", true);
        }
        else
        {
            vectorSearch.Add("numCandidates", NumCandidates(limit));
        }

        BsonDocument[] stages =
        [
            new("$vectorSearch", vectorSearch),
            // This package stores none, but another writer may have. The index has no role field to filter on.
            // An expired memory may still be there: the TTL index is late, or the application never created it.
            new("$match", new BsonDocument
            {
                { "role", new BsonDocument("$ne", "system") },
                {
                    "expires_at",
                    new BsonDocument("$not", new BsonDocument("$lte", TimeProvider.GetUtcNow().UtcDateTime))
                },
            }),
            new("$project", new BsonDocument
            {
                { "_id", 1 }, { "role", 1 }, { "message_id", 1 },
                { "author_name", 1 }, { "session_id", 1 }, { "content", 1 }, { "created_at", 1 },
                { "score", new BsonDocument("$meta", "vectorSearchScore") },
            }),
        ];
        List<MongoDBMemorySearchResult> results;
        int unreadable = 0;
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
                    if (IsReadable(document))
                    {
                        results.Add(MapSearchResult(document));
                    }
                    else
                    {
                        unreadable++;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw new MongoDBRetrievalException(
                "MongoDB Memory retrieval failed.",
                exception);
        }

        if (unreadable > 0)
        {
            if (results.Count == 0)
            {
                throw new MongoDBMappingException("Memory result requires a supported role and text content.");
            }

            _logger.LogWarning(
                "MongoDB Memory left out {Count} memories it cannot read: their role is not user or assistant, or they have no text.",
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
                // A hit proves the index is queryable: forget any earlier problem so a later regression warns again.
                Volatile.Write(ref _diagnosedProblem, ProblemNone);
            }
        }

        return results;
    }

    /// <summary>
    /// Opt-in (<see cref="MongoDBMemoryProviderOptions.DiagnoseEmptySearch"/>) read-only look at the Vector Search
    /// index after a search found nothing: Atlas answers a search against a missing or unbuilt index with an empty
    /// result, not an error. It warns once per distinct problem (and again after the index was seen healthy in
    /// between), never names the index in the log, and never changes the search outcome: every inspection failure is
    /// swallowed at debug level. Cancellation, including the retrieval deadline, still propagates.
    /// </summary>
    private async Task DiagnoseEmptySearchAsync(CancellationToken cancellationToken)
    {
        int problem;
        try
        {
            BsonDocument? index = await FindIndexAsync(cancellationToken).ConfigureAwait(false);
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
                "MongoDB Memory could not inspect the vector search index after an empty search: {Reason}.",
                reason);
            return;
        }

        int previous = Interlocked.Exchange(ref _diagnosedProblem, problem);
        if (problem == previous)
        {
            return;
        }

        switch (problem)
        {
            case ProblemMissing:
                _logger.LogWarning(
                    "The configured MongoDB Memory vector search index was not found; searches return no results until it exists.");
                break;
            case ProblemNotQueryable:
                _logger.LogWarning(
                    "The configured MongoDB Memory vector search index is not yet queryable; searches return no results until it is.");
                break;
            case ProblemFailed:
                _logger.LogWarning(
                    "The configured MongoDB Memory vector search index is in a failed state; searches may return no results until it is rebuilt.");
                break;
        }
    }

    /// <summary>Deletes one ID only inside the mandatory authorization scope.</summary>
    public Task<long> DeleteByIdAsync(
        string memoryId,
        MongoDBMemoryScope scope,
        CancellationToken cancellationToken = default) =>
        DeleteAsync(
            Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("_id",
                    MongoDBMemoryProviderOptions.RequireText(memoryId, nameof(memoryId))),
                ScopeFilter(scope)),
            cancellationToken);

    /// <summary>Clears one session inside the mandatory authorization scope.</summary>
    public Task<long> ClearSessionAsync(
        string sessionId,
        MongoDBMemoryScope scope,
        CancellationToken cancellationToken = default) =>
        DeleteAsync(
            ScopeFilter(scope.WithSession(
                MongoDBMemoryProviderOptions.RequireText(sessionId, nameof(sessionId)))),
            cancellationToken);

    /// <summary>
    /// Clears a user while retaining its application or agent authorization boundary. A scope without an agent leaves the
    /// memories that single agents keep: to delete everything about the user, set <see cref="MongoDBMemoryScope.AnyAgent"/>.
    /// </summary>
    public Task<long> ClearUserAsync(
        MongoDBMemoryScope scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.UserId is null || (scope.ApplicationId is null && scope.AgentId is null))
        {
            throw new MongoDBConfigurationException(
                "ClearUserAsync requires userId and applicationId or agentId.");
        }

        return DeleteAsync(ScopeFilter(scope.WithSession(null)), cancellationToken);
    }

    /// <summary>Lists bounded, content-free metadata using keyset pagination.</summary>
    public Task<MongoDBMemoryMetadataPage> ListAsync(
        MongoDBMemoryScope scope,
        int pageSize = 50,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        if (pageSize is < 1 or > 100)
        {
            throw new MongoDBConfigurationException("pageSize must be between 1 and 100.");
        }

        return MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.List,
            mode: null,
            () => ListInnerAsync(scope, pageSize, cursor, cancellationToken),
            static page => new MongoDBTelemetryResult(
                page.Items.Count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                page.Items.Count,
                CandidateBucket: null),
            cancellationToken);
    }

    private async Task<MongoDBMemoryMetadataPage> ListInnerAsync(
        MongoDBMemoryScope scope,
        int pageSize,
        string? cursor,
        CancellationToken cancellationToken)
    {
        FilterDefinition<BsonDocument> filter = ScopeFilter(scope);
        if (cursor is not null)
        {
            filter &= Builders<BsonDocument>.Filter.Gt(
                "_id",
                MongoDBMemoryProviderOptions.RequireText(cursor, nameof(cursor)));
        }

        try
        {
            List<BsonDocument> documents = await _collection.Find(filter)
                .Project(Builders<BsonDocument>.Projection
                    .Include("_id").Include("role").Include("created_at")
                    .Include("tenant_id").Include("application_id").Include("agent_id").Include("user_id")
                    .Include("session_id").Include("expires_at"))
                .Sort(Builders<BsonDocument>.Sort.Ascending("_id"))
                .Limit(pageSize + 1)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            bool hasMore = documents.Count > pageSize;
            List<MongoDBMemoryMetadata> items = documents.Take(pageSize).Select(MapMetadata).ToList();
            return new(items, hasMore ? items[^1].MemoryId : null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw new MongoDBRetrievalException(
                "MongoDB Memory metadata listing failed.",
                exception);
        }
    }

    /// <summary>
    /// Explicitly provisions the ordinary indexes, and the collection if that is missing: one that lists and clears find
    /// a user's memories through, and the TTL index that deletes memories once
    /// <see cref="MongoDBMemoryProviderOptions.Retention"/> has passed. Without it nothing expires. The Vector Search
    /// index is separate: <see cref="EnsureVectorSearchIndexAsync"/>.
    /// </summary>
    public Task<IReadOnlyList<string>> EnsureIndexesAsync(CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.EnsureIndex,
            mode: null,
            () => RegularIndexes.EnsureAsync(_collection, IndexDefinitions, "Memory", cancellationToken),
            static _ => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    /// <summary>Validates the ordinary indexes without mutating MongoDB.</summary>
    public Task ValidateIndexesAsync(CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.ValidateIndex,
            mode: null,
            () => RegularIndexes.ValidateAsync(_collection, IndexDefinitions, "Memory", cancellationToken),
            static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    /// <summary>
    /// Creates the missing Vector Search index, and the collection if that is missing too, validates the index, and
    /// optionally waits.
    /// </summary>
    public Task<string> EnsureVectorSearchIndexAsync(
        bool waitUntilReady = false,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.EnsureIndex,
            mode: null,
            () => EnsureVectorSearchIndexInnerAsync(waitUntilReady, timeout, pollInterval, cancellationToken),
            static _ => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    private async Task<string> EnsureVectorSearchIndexInnerAsync(
        bool waitUntilReady,
        TimeSpan? timeout,
        TimeSpan? pollInterval,
        CancellationToken cancellationToken)
    {
        BsonDocument? index = await FindIndexAsync(cancellationToken).ConfigureAwait(false);
        bool created = index is null;
        if (index is null)
        {
            await MongoDBSearchIndexes.CreateAsync(
                _collection,
                new CreateSearchIndexModel(
                    _options.IndexName,
                    SearchIndexType.VectorSearch,
                    VectorSearchIndexEquivalence.BuildDefinition(_indexDefinition)),
                MapCreateException,
                cancellationToken).ConfigureAwait(false);
        }

        if (!waitUntilReady)
        {
            index = await FindIndexAsync(cancellationToken).ConfigureAwait(false);
            if (index is not null)
            {
                ValidateIndex(index, requireReady: false);
            }

            return _options.IndexName;
        }

        TimeSpan deadline = timeout ?? TimeSpan.FromSeconds(60);
        TimeSpan delay = pollInterval ?? TimeSpan.FromSeconds(1);

        // Delegates to the shared BoundedExponentialPolling primitive (rather than this method's own previous
        // hand-rolled loop) so this legacy path gets the same per-attempt cancellation-linked deadline as every
        // other index-readiness wait in this package: a hung MongoDB call inside ValidateVectorSearchIndexAsync
        // can no longer keep this loop alive past the deadline, even if that call never itself observes
        // cancellation promptly. initialInterval and maxInterval are both set to the caller's single
        // pollInterval, preserving this method's original fixed (non-doubling) polling cadence exactly.
        return await BoundedExponentialPolling.RunAsync(
            async token =>
            {
                await ValidateVectorSearchIndexAsync(true, token).ConfigureAwait(false);
                return _options.IndexName;
            },
            exception => exception is MongoDBIndexNotReadyException ||
                (created && exception is MongoDBIndexMissingException),
            exception => new MongoDBTimeoutException(
                $"Vector Search index '{_options.IndexName}' was not ready before timeout.",
                exception),
            deadline,
            delay,
            delay,
            TimeProvider,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Validates the Vector Search index without mutating MongoDB.</summary>
    public Task ValidateVectorSearchIndexAsync(
        bool requireReady = true,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.ValidateIndex,
            mode: null,
            () => ValidateVectorSearchIndexInnerAsync(requireReady, cancellationToken),
            static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    private async Task ValidateVectorSearchIndexInnerAsync(
        bool requireReady,
        CancellationToken cancellationToken)
    {
        BsonDocument index = await RequireIndexAsync(cancellationToken).ConfigureAwait(false);
        ValidateIndex(index, requireReady);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
        }
    }

    // By default a run searches everything its user said, in any conversation, and stores under the current one.
    private State GetState(AgentSession? session)
    {
        if (_options.StateFactory is { } stateFactory)
        {
            return stateFactory(session);
        }

        MongoDBSessionIdentity identity = session.RequireMongoDBIdentity("Memory");
        if (identity.UserId is null)
        {
            throw new MongoDBConfigurationException(
                "MongoDB Memory cannot tell whose memories to use: the session's identity has no userId. Pass one to " +
                "MongoDBSessionIdentity, or set MongoDBMemoryProviderOptions.StateFactory to use memories that belong to " +
                "no single user.");
        }

        var user = new MongoDBMemoryScope(
            _options.ApplicationId, _options.AgentId, identity.UserId, tenantId: identity.TenantId);
        return new State(user.WithSession(identity.SessionId), user);
    }

    /// <inheritdoc />
    protected override async ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context,
        CancellationToken cancellationToken)
    {
        State state = GetState(context.Session);
        string query = string.Join(
            " ",
            (context.AIContext.Messages ?? [])
                .Select(static message => message.Text)
                .Where(static text => !string.IsNullOrWhiteSpace(text)));
        if (string.IsNullOrWhiteSpace(query))
        {
            return new AIContext();
        }

        // Chat history already replays the current conversation. A search scope that names a session is searched as given.
        string? excludedSessionId = _options.IncludeCurrentSession || state.SearchScope.SessionId is not null
            ? null
            : state.StorageScope.SessionId;
        try
        {
            IReadOnlyList<MongoDBMemorySearchResult> results = await SearchCoreAsync(
                query,
                state.SearchScope,
                excludedSessionId,
                maxResults: null,
                exact: null,
                cancellationToken).ConfigureAwait(false);
            if (_options.MinScore is { } minScore)
            {
                results = [.. results.Where(result => result.Score >= minScore)];
            }

            return results.Count == 0
                ? new AIContext()
                : new AIContext { Messages = [MapContextMessage(results)] };
        }
        catch (Exception exception) when (IsMemoryFailure(exception))
        {
            _logger.LogWarning("MongoDB Memory adapter retrieval failed: {Reason}.", FailureReason.Describe(exception));
            return new AIContext();
        }
    }

    /// <summary>What the agent can go on without: a failure of the database, the model or a stored document, never cancellation.</summary>
    private static bool IsMemoryFailure(Exception exception) =>
        exception is MongoDBRetrievalException or MongoDBPersistenceException or MongoDBEmbeddingException
            or MongoDBTimeoutException or MongoDBMappingException;

    /// <summary>
    /// One labelled user message for all recalled memories. The framework puts it after the caller's input, so a recalled
    /// answer that kept its assistant role would be the last thing the model reads, and a recalled system message would be
    /// an instruction.
    /// </summary>
    private ChatMessage MapContextMessage(IReadOnlyList<MongoDBMemorySearchResult> results) =>
        new(ChatRole.User, [new TextContent(_options.ContextPrompt), .. results.Select(MapContextContent)])
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { [GeneratedTagKey] = true },
        };

    private static AIContent MapContextContent(MongoDBMemorySearchResult result)
    {
        ChatMessage message = result.Message;
        var text = new StringBuilder("\n- ");
        if (message.CreatedAt is { } createdAt)
        {
            text.Append('[').Append(createdAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append("] ");
        }

        text.Append(message.Role.Value);
        if (message.AuthorName is { } author)
        {
            text.Append(" (").Append(IndentLines(author)).Append(')');
        }

        text.Append(": ").Append(IndentLines(message.Text));

        var properties = new AdditionalPropertiesDictionary
        {
            ["_memory_id"] = result.MemoryId,
            ["_memory_score"] = result.Score,
        };
        if (result.SessionId is not null)
        {
            properties["_memory_session_id"] = result.SessionId;
        }

        if (message.MessageId is not null)
        {
            properties["_memory_source_message_id"] = message.MessageId;
        }

        return new TextContent(text.ToString()) { AdditionalProperties = properties };
    }

    /// <summary>Indents every line after the first, so stored text cannot pass for another entry of the list.</summary>
    private static string IndentLines(string text) =>
        string.Join("\n  ", text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None));

    /// <inheritdoc />
    protected override async ValueTask StoreAIContextAsync(
        InvokedContext context,
        CancellationToken cancellationToken)
    {
        State state = GetState(context.Session);
        IEnumerable<ChatMessage> messages =
            context.RequestMessages.Concat(context.ResponseMessages ?? []);
        try
        {
            await StoreFrameworkAsync(
                messages,
                state.StorageScope,
                context.Session?.StateBag,
                cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (!_options.PersistenceFailFast && IsMemoryFailure(exception))
        {
            _logger.LogWarning("MongoDB Memory adapter persistence failed: {Reason}.", FailureReason.Describe(exception));
        }
    }

    private async Task<float[][]> EmbedAsync(
        IEnumerable<string> values,
        CancellationToken cancellationToken)
    {
        string[] inputs = values.ToArray();
        try
        {
            GeneratedEmbeddings<Embedding<float>> generated =
                await _embeddingGenerator.GenerateAsync(
                    inputs,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            Embedding<float>[] embeddings = generated.ToArray();
            if (embeddings.Length != inputs.Length)
            {
                throw new MongoDBEmbeddingException(
                    $"Embedding count {embeddings.Length} does not match input count {inputs.Length}.");
            }

            return embeddings.Select(embedding =>
            {
                float[] vector = embedding.Vector.ToArray();
                if (vector.Length != _vectorDimensions ||
                    vector.Any(static value => !float.IsFinite(value)))
                {
                    throw new MongoDBEmbeddingException(
                        $"Each embedding must contain {_vectorDimensions} finite values.");
                }

                return vector;
            }).ToArray();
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

    private Task<long> DeleteAsync(
        FilterDefinition<BsonDocument> filter,
        CancellationToken cancellationToken) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.Delete,
            mode: null,
            () => DeleteInnerAsync(filter, cancellationToken),
            static count => new MongoDBTelemetryResult(
                count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                (int)Math.Min(count, int.MaxValue),
                CandidateBucket: null),
            cancellationToken);

    private async Task<long> DeleteInnerAsync(
        FilterDefinition<BsonDocument> filter,
        CancellationToken cancellationToken)
    {
        try
        {
            DeleteResult result = await _collection.DeleteManyAsync(filter, cancellationToken)
                .ConfigureAwait(false);
            if (!result.IsAcknowledged)
            {
                throw new MongoDBPersistenceException(
                    "MongoDB Memory deletion was not acknowledged.");
            }

            return result.DeletedCount;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw new MongoDBPersistenceException(
                "MongoDB Memory deletion failed.",
                exception);
        }
    }

    private async Task<BsonDocument> RequireIndexAsync(CancellationToken cancellationToken)
    {
        BsonDocument? index = await FindIndexAsync(cancellationToken).ConfigureAwait(false);
        return index ?? throw new MongoDBIndexMissingException(
            $"Vector Search index '{_options.IndexName}' does not exist; create it explicitly.");
    }

    private Task<BsonDocument?> FindIndexAsync(CancellationToken cancellationToken) =>
        MongoDBSearchIndexes.FindAsync(
            _collection.SearchIndexes,
            _options.IndexName,
            MapInspectionException,
            cancellationToken);

    private void ValidateIndex(BsonDocument index, bool requireReady) =>
        VectorSearchIndexEquivalence.Validate(index, _indexDefinition, requireReady);

    private Exception MapInspectionException(MongoException exception) =>
        MongoDBSearchIndexes.IsUnauthorized(exception)
            ? new MongoDBIndexPrivilegeException(
                $"Not authorized to inspect Vector Search index '{_options.IndexName}'.", exception)
            : new MongoDBRetrievalException("MongoDB Memory index inspection failed.", exception);

    private Exception MapCreateException(MongoException exception) =>
        MongoDBSearchIndexes.IsUnauthorized(exception)
            ? new MongoDBIndexPrivilegeException(
                $"Not authorized to create Vector Search index '{_options.IndexName}'.", exception)
            : new MongoDBPersistenceException("MongoDB Memory index creation failed.", exception);

    private static bool IsEligible(ChatMessage message) =>
        message is not null &&
        AllowedRoles.Contains(message.Role.Value) &&
        !string.IsNullOrWhiteSpace(message.Text) &&
        !IsProviderAttributed(message);

    private static bool IsProviderAttributed(ChatMessage message) =>
        message.AdditionalProperties?.ContainsKey("_memory_id") is true ||
        message.AdditionalProperties?.ContainsKey(GeneratedTagKey) is true ||
        message.AdditionalProperties?.ContainsKey("source_id") is true ||
        message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.AIContextProvider;

    private static BsonDocument ScopeDocument(MongoDBMemoryScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return scope.ToFilter();
    }

    private static FilterDefinition<BsonDocument> ScopeFilter(MongoDBMemoryScope scope) =>
        new BsonDocumentFilterDefinition<BsonDocument>(ScopeDocument(scope));

    private static void AddScope(
        BsonDocument document,
        IReadOnlyDictionary<string, string> fields)
    {
        foreach ((string name, string value) in fields)
        {
            document.Add(name, value);
        }
    }

    private static void SetFieldPath(
        BsonDocument document,
        string path,
        BsonValue value)
    {
        string[] segments = path.Split('.');
        BsonDocument current = document;
        for (int index = 0; index < segments.Length - 1; index++)
        {
            var nested = new BsonDocument();
            current.Add(segments[index], nested);
            current = nested;
        }

        current.Add(segments[^1], value);
    }

    /// <summary>Whether this package could have stored the document. Another writer can put anything in the collection.</summary>
    private static bool IsReadable(BsonDocument document) =>
        OptionalString(document, "role") is { } role && AllowedRoles.Contains(role) &&
        !string.IsNullOrWhiteSpace(OptionalString(document, "content"));

    private static MongoDBMemorySearchResult MapSearchResult(BsonDocument document)
    {
        string role = document["role"].AsString;
        string content = document["content"].AsString;
        string id = document.GetValue("_id", "").ToString() ?? string.Empty;
        string? sessionId = OptionalString(document, "session_id");
        var message = new ChatMessage(new ChatRole(role), content)
        {
            MessageId = OptionalString(document, "message_id"),
            AuthorName = OptionalString(document, "author_name"),
            CreatedAt = document.TryGetValue("created_at", out BsonValue? createdAt) && createdAt.IsValidDateTime
                ? new DateTimeOffset(createdAt.ToUniversalTime())
                : null,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["_memory_id"] = id,
                ["_memory_session_id"] = sessionId,
            },
        };
        return new(
            id,
            message,
            document.GetValue("score", 0.0).ToDouble(),
            sessionId);
    }

    private static MongoDBMemoryMetadata MapMetadata(BsonDocument document) =>
        new(
            document["_id"].ToString() ?? string.Empty,
            document["role"].AsString,
            new DateTimeOffset(document["created_at"].ToUniversalTime()),
            OptionalString(document, "application_id"),
            OptionalString(document, "agent_id"),
            OptionalString(document, "user_id"),
            OptionalString(document, "session_id"),
            OptionalString(document, "tenant_id"),
            document.TryGetValue("expires_at", out BsonValue? expires) && expires.IsValidDateTime
                ? new DateTimeOffset(expires.ToUniversalTime())
                : null);

    private static string? OptionalString(BsonDocument document, string name) =>
        document.TryGetValue(name, out BsonValue? value) && value.IsString
            ? value.AsString
            : null;

    private static string BatchFingerprint(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyDictionary<string, string> scope)
    {
        var builder = new StringBuilder();
        foreach ((string key, string value) in scope.OrderBy(static pair => pair.Key))
        {
            builder.Append(key).Append('=').Append(value).Append('\n');
        }

        for (int index = 0; index < messages.Count; index++)
        {
            ChatMessage message = messages[index];
            builder.Append(index).Append('|').Append(message.Role.Value).Append('|')
                .Append(message.MessageId).Append('|').Append(message.Text).Append('\n');
        }

        return Hash(builder.ToString());
    }

    /// <summary>Identifies a message without an id within its batch, to find the id an earlier attempt gave it.</summary>
    private static string FallbackKey(ChatMessage message, IReadOnlyDictionary<string, string> scope, int ordinal) =>
        Hash(string.Create(
            CultureInfo.InvariantCulture,
            $"{StableScope(scope)}|{message.Role.Value}|{message.Text}|{ordinal}"));

    private static string StableScope(IReadOnlyDictionary<string, string> scope) =>
        string.Join(
            "|",
            scope.OrderBy(static pair => pair.Key)
                .Select(static pair => $"{pair.Key}={pair.Value}"));

    private RetryAttempt BeginRetryAttempt(
        string fingerprint,
        IEnumerable<string> fallbackKeys,
        AgentSessionStateBag? sessionState)
    {
        lock (_retryLock)
        {
            RetryState state = LoadRetryState(sessionState);
            NormalizeRetryState(state);
            if (!state.Batches!.TryGetValue(fingerprint, out RetryBatch? batch))
            {
                batch = new();
                state.Batches.Add(fingerprint, batch);
            }

            Dictionary<string, string> ids = batch.Failed!.Count == 0
                ? []
                : batch.Failed[0];
            if (batch.Failed.Count > 0)
            {
                batch.Failed.RemoveAt(0);
            }

            // Chosen before the attempt is visible: other calls on this provider read every attempt's ids under this lock.
            foreach (string key in fallbackKeys)
            {
                if (!ids.ContainsKey(key))
                {
                    ids.Add(key, Guid.NewGuid().ToString());
                }
            }

            string attemptId = Guid.NewGuid().ToString();
            batch.InFlight!.Add(attemptId, ids);
            _activeRetryAttempts.Add(attemptId);
            return new(fingerprint, attemptId, ids, state);
        }
    }

    private void PersistRetryAttempt(
        RetryAttempt attempt,
        AgentSessionStateBag? sessionState)
    {
        lock (_retryLock)
        {
            ValidateIdMap(attempt.Ids, "in-flight attempt");
            SaveRetryState(sessionState, attempt.State);
        }
    }

    private void FinishRetryAttempt(
        RetryAttempt? attempt,
        AgentSessionStateBag? sessionState,
        bool succeeded)
    {
        if (attempt is null)
        {
            return;
        }

        lock (_retryLock)
        {
            RetryState state = LoadRetryState(sessionState);
            NormalizeRetryState(state);
            _activeRetryAttempts.Remove(attempt.AttemptId);
            if (!state.Batches!.TryGetValue(attempt.Fingerprint, out RetryBatch? batch))
            {
                return;
            }

            batch.InFlight!.Remove(attempt.AttemptId);
            if (!succeeded)
            {
                batch.Failed!.Add(attempt.Ids);
            }

            if (batch.Failed!.Count == 0 && batch.InFlight.Count == 0)
            {
                state.Batches.Remove(attempt.Fingerprint);
            }

            if (sessionState is null)
            {
                LimitAbandonedDirectSaves(state, attempt.Fingerprint, batch);
            }

            SaveRetryState(sessionState, state);
        }
    }

    private void LimitAbandonedDirectSaves(RetryState state, string fingerprint, RetryBatch batch)
    {
        if (batch.Failed!.Count == 0)
        {
            _abandonedDirectSaves.Remove(fingerprint);
        }
        else if (_abandonedDirectSaves.Add(fingerprint) is { } oldest &&
            state.Batches!.TryGetValue(oldest, out RetryBatch? forgotten))
        {
            forgotten.Failed!.Clear();
            if (forgotten.InFlight!.Count == 0)
            {
                state.Batches.Remove(oldest);
            }
        }
    }

    private RetryState LoadRetryState(AgentSessionStateBag? sessionState)
    {
        if (sessionState is null)
        {
            return _directRetryState;
        }

        try
        {
            if (!sessionState.TryGetValue(
                    ProviderStateKeys[0],
                    out RetryState? state))
            {
                return new();
            }

            ValidateRetryState(state);
            return state!;
        }
        catch (MongoDBConfigurationException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is JsonException or InvalidOperationException or NotSupportedException)
        {
            throw InvalidRetryState(
                "the stored value cannot be deserialized",
                exception);
        }
    }

    private void NormalizeRetryState(RetryState state)
    {
        ValidateRetryState(state);
        foreach (RetryBatch batch in state.Batches!.Values)
        {
            foreach ((string attemptId, Dictionary<string, string> ids) in
                     batch.InFlight!.ToArray())
            {
                if (!_activeRetryAttempts.Contains(attemptId))
                {
                    batch.Failed!.Add(ids);
                    batch.InFlight!.Remove(attemptId);
                }
            }
        }
    }

    private static void ValidateRetryState(RetryState? state)
    {
        if (state is null || state.Version != RetryStateVersion || state.Batches is null)
        {
            throw InvalidRetryState(
                "the version is unsupported or required fields are missing");
        }

        foreach ((string fingerprint, RetryBatch? batch) in state.Batches)
        {
            if (string.IsNullOrWhiteSpace(fingerprint) ||
                batch?.Failed is null ||
                batch.InFlight is null)
            {
                throw InvalidRetryState("a batch has an invalid shape");
            }

            foreach (Dictionary<string, string>? ids in batch.Failed)
            {
                ValidateIdMap(ids, "failed attempt");
            }

            foreach ((string attemptId, Dictionary<string, string>? ids) in batch.InFlight)
            {
                if (string.IsNullOrWhiteSpace(attemptId))
                {
                    throw InvalidRetryState("an in-flight attempt ID is empty");
                }

                ValidateIdMap(ids, "in-flight attempt");
            }
        }
    }

    private static void ValidateIdMap(
        Dictionary<string, string>? ids,
        string location)
    {
        if (ids is null ||
            ids.Count == 0 ||
            ids.Any(static pair =>
                string.IsNullOrWhiteSpace(pair.Key) ||
                string.IsNullOrWhiteSpace(pair.Value)))
        {
            throw InvalidRetryState($"{location} contains invalid fallback IDs");
        }
    }

    private static void SaveRetryState(
        AgentSessionStateBag? sessionState,
        RetryState state)
    {
        if (sessionState is null)
        {
            return;
        }

        if (state.Batches!.Count == 0)
        {
            sessionState.TryRemoveValue(ProviderStateKeys[0]);
        }
        else
        {
            sessionState.SetValue(ProviderStateKeys[0], state);
        }
    }

    private static MongoDBConfigurationException InvalidRetryState(
        string detail,
        Exception? innerException = null)
    {
        const string guidance =
            "MongoDB Memory provider session retry state is invalid and cannot be migrated. " +
            "Migration guidance: clear 'mongodb_memory_pending_batches' or restore a supported state version.";
        return innerException is null
            ? new MongoDBConfigurationException($"{guidance} Detail: {detail}.")
            : new MongoDBConfigurationException(
                $"{guidance} Detail: {detail}.",
                innerException);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))
            .ToLowerInvariant();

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

    private sealed record RetryAttempt(
        string Fingerprint,
        string AttemptId,
        Dictionary<string, string> Ids,
        RetryState State);

    private sealed class RetryState
    {
        public int Version { get; set; } = RetryStateVersion;

        public Dictionary<string, RetryBatch>? Batches { get; set; } = [];
    }

    private sealed class RetryBatch
    {
        public List<Dictionary<string, string>>? Failed { get; set; } = [];

        public Dictionary<string, Dictionary<string, string>>? InFlight { get; set; } = [];
    }
}
