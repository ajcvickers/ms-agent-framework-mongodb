using System.Globalization;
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
/// <remarks>
/// Every stored memory has a <c>schema_version</c>. A search leaves out one of another version, but it can be listed and
/// deleted.
/// </remarks>
public sealed class MongoDBMemoryProvider : MessageAIContextProvider, IMongoDBIndexSetup
{
    /// <summary>The version of the stored memories. One without a version is from before there was one, and is the same.</summary>
    internal const int SchemaVersion = 1;

    // Not system: that is the application's instruction, not something anyone said, and recalled it could steer a later run.
    private static readonly HashSet<string> AllowedRoles =
        new(["user", "assistant"], StringComparer.Ordinal);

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
    private readonly FirstUseIndexCheck _indexCheck = FirstUseIndexCheck.None;
    // Null when the index embeds the text itself.
    private readonly IEmbeddingGenerator<string, Embedding<float>>? _embeddingGenerator;
    private readonly MongoDBMemoryProviderOptions _options;
    private readonly MongoDBVectorSearchIndexDefinition _indexDefinition;
    private readonly ILogger<MongoDBMemoryProvider> _logger;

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
            SearchScope.RequireNamed();
        }

        /// <summary>Gets the persistence authorization scope.</summary>
        public MongoDBMemoryScope StorageScope { get; }

        /// <summary>Gets the retrieval authorization scope.</summary>
        public MongoDBMemoryScope SearchScope { get; }
    }

    /// <summary>Creates the provider. The caller keeps the database and the embedding generator: nothing here is disposed.</summary>
    /// <param name="database">The database that has the collection.</param>
    /// <param name="embeddingGenerator">
    /// Embeds the memories and what is searched for. It can be <see langword="null"/> when
    /// <see cref="MongoDBMemoryProviderOptions.AutoEmbedModel"/> is set, which does not use it.
    /// </param>
    /// <param name="options">Whose memories to use, and how.</param>
    /// <param name="loggerFactory">Creates the logger.</param>
    public MongoDBMemoryProvider(
        IMongoDatabase database,
        IEmbeddingGenerator<string, Embedding<float>>? embeddingGenerator,
        MongoDBMemoryProviderOptions options,
        ILoggerFactory? loggerFactory = null)
        : this(
            OptionChecks.GetCollection(
                database, (options ?? throw new ArgumentNullException(nameof(options))).CollectionName),
            embeddingGenerator,
            options,
            loggerFactory?.CreateLogger<MongoDBMemoryProvider>())
    {
        _indexCheck = new FirstUseIndexCheck(_collection, () => IndexDefinitions, "Memory");
    }

    /// <summary>For tests, which wrap the collection. It ignores <see cref="MongoDBMemoryProviderOptions.CollectionName"/>.</summary>
    internal MongoDBMemoryProvider(
        IMongoCollection<BsonDocument> collection,
        IEmbeddingGenerator<string, Embedding<float>>? embeddingGenerator,
        MongoDBMemoryProviderOptions options,
        ILogger<MongoDBMemoryProvider>? logger = null)
        : base(
            (options ?? throw new ArgumentNullException(nameof(options))).SearchInputMessageFilter,
            KeepingProviderMessagesOut(options.StorageInputRequestMessageFilter),
            // The framework's own default passes every reply.
            options.StorageInputResponseMessageFilter ?? (static _ => []))
    {
        _options = options.Copy();
        _collection = collection ?? throw new ArgumentNullException(nameof(collection));
        int? dimensions = _options.VectorDimensions;
        if (_options.AutoEmbedModel is null)
        {
            _embeddingGenerator = embeddingGenerator ?? throw new ArgumentNullException(
                nameof(embeddingGenerator), "Memory needs an embedding generator, unless AutoEmbedModel is set.");
            dimensions = EmbeddingValidator.ResolveDimensions(dimensions, embeddingGenerator);
        }

        _indexDefinition = new MongoDBVectorSearchIndexDefinition(
            _options.VectorIndexName,
            _options.AutoEmbedModel is null ? _options.VectorFieldName : "content",
            dimensions,
            _options.Similarity.ToIndexValue(),
            ["tenant_id", "application_id", "agent_id", "user_id", "session_id"],
            _options.AutoEmbedModel);
        _logger = logger ?? NullLogger<MongoDBMemoryProvider>.Instance;
    }

    // What context providers added never reaches the application's filter: one that builds new messages would drop the
    // marks that say where they came from, and they would be remembered.
    private static Func<IEnumerable<ChatMessage>, IEnumerable<ChatMessage>>? KeepingProviderMessagesOut(
        Func<IEnumerable<ChatMessage>, IEnumerable<ChatMessage>>? filter) =>
        filter is null ? null : messages => filter(messages.Where(static message => !IsProviderAttributed(message)));

    /// <inheritdoc />
    public override IReadOnlyList<string> StateKeys => [];

    /// <summary>
    /// Batch-embeds and stores eligible messages under an explicit scope. With
    /// <see cref="MongoDBMemoryProviderOptions.AutoEmbedModel"/> MongoDB embeds them after they are stored.
    /// </summary>
    /// <remarks>
    /// A message is stored once in a scope: by its <see cref="ChatMessage.MessageId"/>, or without one by its role, author
    /// and text. Storing it again changes nothing but <c>expires_at</c>, which moves to a full
    /// <see cref="MongoDBMemoryProviderOptions.Retention"/> from now, and never back.
    /// </remarks>
    /// <returns>How many messages were new.</returns>
    public Task<int> StoreAsync(
        IEnumerable<ChatMessage> messages,
        MongoDBMemoryScope scope,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.Persist,
            mode: null,
            () => WithDeadlineAsync(
                token => StoreInnerAsync(messages, scope, token),
                _options.PersistenceTimeout,
                "MongoDB Memory persistence deadline exceeded.",
                cancellationToken),
            static count => new MongoDBTelemetryResult(
                count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                count,
                CandidateBucket: null),
            cancellationToken);

    private async Task<int> StoreInnerAsync(
        IEnumerable<ChatMessage> messages,
        MongoDBMemoryScope scope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(scope);
        scope.RequireStorable();
        IReadOnlyDictionary<string, string> scopeFields = scope.ToFields();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var memories = new List<(string Id, ChatMessage Message)>();
        int tooLong = 0;
        foreach (ChatMessage message in messages.Where(IsEligible))
        {
            if (message.Text.Length > _options.MaxMessageLength)
            {
                tooLong++;
                continue;
            }

            string id = MemoryId(scopeFields, message);
            if (ids.Add(id))
            {
                memories.Add((id, message));
            }
        }

        if (tooLong > 0)
        {
            _logger.LogWarning(
                "MongoDB Memory did not remember {Count} message(s) longer than MaxMessageLength ({Length} characters).",
                tooLong,
                _options.MaxMessageLength);
        }

        if (memories.Count == 0)
        {
            return 0;
        }

        await _indexCheck.RequireAsync(write: true, cancellationToken).ConfigureAwait(false);
        float[][]? vectors = _embeddingGenerator is null
            ? null
            : await EmbedAsync(
                _embeddingGenerator,
                memories.Select(static memory => WholeCharacters.Repair(memory.Message.Text)),
                cancellationToken).ConfigureAwait(false);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTime? expiresAt = _options.Retention is { } retention ? now.Add(retention).UtcDateTime : null;
        var documents = new BsonDocument[memories.Count];
        for (int index = 0; index < memories.Count; index++)
        {
            (string id, ChatMessage message) = memories[index];
            var document = new BsonDocument
            {
                { "_id", id },
                { "schema_version", SchemaVersion },
                { "role", message.Role.Value },
                { "content", WholeCharacters.Repair(message.Text) },
                { "created_at", now.UtcDateTime },
            };
            AddScope(document, scopeFields);
            if (vectors is not null)
            {
                SetFieldPath(document, _options.VectorFieldName, new BsonArray(vectors[index]));
            }

            if (!string.IsNullOrWhiteSpace(message.MessageId))
            {
                document.Add("message_id", WholeCharacters.Repair(message.MessageId!));
            }

            if (!string.IsNullOrWhiteSpace(message.AuthorName))
            {
                document.Add("author_name", WholeCharacters.Repair(message.AuthorName!));
            }

            if (expiresAt is { } expires)
            {
                document.Add("expires_at", expires);
            }

            // The driver would refuse such a document with a FormatException, possibly after sending part of the batch.
            int size = BsonDocumentLimits.Measure(document);
            if (size > BsonDocumentLimits.MaxDocumentBytes)
            {
                throw BsonDocumentLimits.Oversized("A Memory message", size);
            }

            documents[index] = document;
        }

        try
        {
            try
            {
                await _collection.InsertManyAsync(
                    documents,
                    new InsertManyOptions { IsOrdered = false },
                    cancellationToken).ConfigureAwait(false);
                return documents.Length;
            }
            catch (MongoBulkWriteException<BsonDocument> exception)
                when (exception.WriteErrors.Count > 0 &&
                      exception.WriteErrors.All(static error => error.Code == 11000) &&
                      exception.WriteConcernError is null)
            {
                if (expiresAt is { } expires)
                {
                    await KeepUntilAsync(
                        exception.WriteErrors.Select(error => documents[error.Index]["_id"]),
                        expires,
                        cancellationToken).ConfigureAwait(false);
                }

                return documents.Length - exception.WriteErrors.Count;
            }
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw DriverFailure.Persistence("MongoDB Memory persistence failed.", exception);
        }
    }

    /// <summary>Makes stored memories expire no earlier than this. One without a date is kept for good, and stays so.</summary>
    private Task KeepUntilAsync(IEnumerable<BsonValue> ids, DateTime expiresAt, CancellationToken cancellationToken) =>
        _collection.UpdateManyAsync(
            Builders<BsonDocument>.Filter.In("_id", ids) &
                Builders<BsonDocument>.Filter.Type("expires_at", BsonType.DateTime),
            Builders<BsonDocument>.Update.Max("expires_at", expiresAt),
            cancellationToken: cancellationToken);

    /// <summary>Searches Memory with mandatory scope filters inside <c>$vectorSearch</c>.</summary>
    public Task<IReadOnlyList<MongoDBMemorySearchResult>> SearchAsync(
        string query,
        MongoDBMemoryScope scope,
        int? maxResults = null,
        bool? exact = null,
        CancellationToken cancellationToken = default) =>
        MongoDBRunReport.ReportMemoryAsync(
            query, SearchCoreAsync(query, scope, excludedSessionId: null, maxResults, exact, cancellationToken));

    private Task<IReadOnlyList<MongoDBMemorySearchResult>> SearchCoreAsync(
        string query,
        MongoDBMemoryScope scope,
        string? excludedSessionId,
        int? maxResults,
        bool? exact,
        CancellationToken cancellationToken)
    {
        query = WholeCharacters.Repair(OptionChecks.RequireArgument(query, nameof(query)));
        ArgumentNullException.ThrowIfNull(scope);
        scope.RequireNamed();
        int limit = maxResults ?? _options.MaxResults;
        if (limit is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(maxResults), "maxResults must be between 1 and 100.");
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
        await _indexCheck.RequireAsync(write: false, cancellationToken).ConfigureAwait(false);
        BsonElement searchedFor = _embeddingGenerator is null
            ? new("query", new BsonDocument("text", query))
            : new("queryVector", new BsonArray(
                (await EmbedAsync(_embeddingGenerator, [query], cancellationToken).ConfigureAwait(false))[0]));
        BsonDocument filter = ScopeDocument(scope);
        if (excludedSessionId is not null)
        {
            // Also matches a memory without a session, which belongs to no conversation.
            filter.Add("session_id", new BsonDocument("$ne", excludedSessionId));
        }

        var vectorSearch = new BsonDocument
        {
            { "index", _options.VectorIndexName },
            { "path", _indexDefinition.VectorFieldName },
            searchedFor,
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
                { "_id", 1 }, { "schema_version", 1 }, { "role", 1 }, { "message_id", 1 },
                { "author_name", 1 }, { "session_id", 1 }, { "content", 1 }, { "created_at", 1 },
                { "score", new BsonDocument("$meta", "vectorSearchScore") },
            }),
        ];
        List<MongoDBMemorySearchResult> results;
        int unreadable = 0;
        BsonDocument? otherVersion = null;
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
                    if (!HasSupportedVersion(document))
                    {
                        otherVersion = document;
                        unreadable++;
                    }
                    else if (IsReadable(document))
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
            throw DriverFailure.Retrieval(
                "MongoDB Memory retrieval failed.",
                exception);
        }

        if (unreadable > 0)
        {
            if (results.Count == 0)
            {
                throw otherVersion is not null
                    ? StoredVersion.Unsupported(
                        otherVersion, SchemaVersion, "A stored memory", "Delete it with DeleteByIdAsync or ClearAsync.")
                    : new MongoDBMappingException("Memory result requires a supported role and text content.");
            }

            _logger.LogWarning(
                "MongoDB Memory left out {Count} memories it cannot read: their role is not user or assistant, they have no text, " +
                "or another version of the package stored them.",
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

    /// <summary>
    /// Deletes one memory, only inside the mandatory authorization scope. Returns <see langword="false"/> when the scope
    /// reaches no memory with that id.
    /// </summary>
    public async Task<bool> DeleteByIdAsync(
        string memoryId,
        MongoDBMemoryScope scope,
        CancellationToken cancellationToken = default) =>
        await DeleteAsync(
            Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("_id",
                    OptionChecks.RequireArgument(memoryId, nameof(memoryId))),
                ScopeFilter(scope)),
            cancellationToken).ConfigureAwait(false) > 0;

    /// <summary>
    /// Deletes what the scope reaches. A scope with a session clears that session alone. Without one it must name a user
    /// and an application or agent. A scope without an agent leaves the memories that single agents keep: to delete
    /// everything about a user, set <see cref="MongoDBMemoryScope.AnyAgent"/>.
    /// </summary>
    /// <param name="scope">Whose memories to delete.</param>
    /// <param name="createdFrom">Deletes only memories stored at this moment or later.</param>
    /// <param name="createdBefore">
    /// Deletes only memories stored before this moment. A run that is storing while this call is made can still add its
    /// memories.
    /// </param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public Task<long> ClearAsync(
        MongoDBMemoryScope scope,
        DateTimeOffset? createdFrom = null,
        DateTimeOffset? createdBefore = null,
        CancellationToken cancellationToken = default)
    {
        RequireNarrow(scope);
        if (createdFrom >= createdBefore)
        {
            throw new ArgumentException("createdFrom must be earlier than createdBefore.", nameof(createdFrom));
        }

        FilterDefinition<BsonDocument> filter = ScopeFilter(scope);
        if (createdFrom is { } from)
        {
            filter &= Builders<BsonDocument>.Filter.Gte("created_at", Millisecond(from));
        }

        if (createdBefore is { } before)
        {
            filter &= Builders<BsonDocument>.Filter.Lt("created_at", Millisecond(before));
        }

        return DeleteAsync(filter, cancellationToken);
    }

    /// <summary>
    /// Deletes the memories that were stored from the messages with these ids, to forget what a user removed from a
    /// conversation. A message stored without an id is not found. The scope must be as narrow as for
    /// <see cref="ClearAsync"/>: message ids need not be unique across users. Returns how many memories were deleted.
    /// </summary>
    public Task<long> DeleteByMessageIdAsync(
        IEnumerable<string> messageIds,
        MongoDBMemoryScope scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        RequireNarrow(scope);
        string[] ids = messageIds
            .Select(static id => WholeCharacters.Repair(OptionChecks.RequireArgument(id, nameof(messageIds))))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return ids.Length == 0
            ? Task.FromResult(0L)
            : DeleteAsync(
                ScopeFilter(scope) & Builders<BsonDocument>.Filter.In("message_id", ids),
                cancellationToken);
    }

    /// <summary>A delete of many memories has to name a conversation, or a user of an application or agent.</summary>
    private static void RequireNarrow(MongoDBMemoryScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        scope.RequireNamed();
        if (scope.SessionId is null && (scope.UserId is null || (scope.ApplicationId is null && scope.AgentId is null)))
        {
            throw new ArgumentException(
                "Deleting more than one memory requires a scope with a SessionId, or with a UserId and an ApplicationId or AgentId.",
                nameof(scope));
        }
    }

    // Memories are dated to the millisecond, so a bound rounded up to one divides them just as the bound itself would.
    private static BsonDateTime Millisecond(DateTimeOffset bound)
    {
        long ticks = bound.UtcTicks - BsonConstants.UnixEpoch.Ticks;
        long milliseconds = ticks / TimeSpan.TicksPerMillisecond;
        return new BsonDateTime(ticks % TimeSpan.TicksPerMillisecond > 0 ? milliseconds + 1 : milliseconds);
    }

    /// <summary>Lists the memories the scope reaches, a page at a time.</summary>
    public Task<MongoDBMemoryPage> ListAsync(
        MongoDBMemoryScope scope,
        int limit = 50,
        string? continuationToken = null,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "limit must be between 1 and 100.");
        }

        return MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.List,
            mode: null,
            () => WithDeadlineAsync(
                token => ListInnerAsync(scope, limit, continuationToken, token),
                // Not the search's, which is short because an agent's turn waits for it.
                _options.PersistenceTimeout,
                "MongoDB Memory list deadline exceeded.",
                cancellationToken),
            static page => new MongoDBTelemetryResult(
                page.Items.Count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                page.Items.Count,
                CandidateBucket: null),
            cancellationToken);
    }

    private async Task<MongoDBMemoryPage> ListInnerAsync(
        MongoDBMemoryScope scope,
        int limit,
        string? continuationToken,
        CancellationToken cancellationToken)
    {
        FilterDefinition<BsonDocument> filter = ScopeFilter(scope);
        if (continuationToken is not null)
        {
            filter &= Builders<BsonDocument>.Filter.Gt(
                "_id",
                OptionChecks.RequireArgument(continuationToken, nameof(continuationToken)));
        }

        await _indexCheck.RequireAsync(write: false, cancellationToken).ConfigureAwait(false);
        try
        {
            List<BsonDocument> documents = await _collection
                // The collection's own collation could match another user of the same name in other capitals.
                .Find(filter, new FindOptions { Collation = Collation.Simple })
                .Project(Builders<BsonDocument>.Projection
                    .Include("_id").Include("role").Include("content").Include("message_id").Include("created_at")
                    .Include("tenant_id").Include("application_id").Include("agent_id").Include("user_id")
                    .Include("session_id").Include("expires_at"))
                .Sort(Builders<BsonDocument>.Sort.Ascending("_id"))
                .Limit(limit + 1)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            bool hasMore = documents.Count > limit;
            List<MongoDBMemoryEntry> items = documents.Take(limit).Select(MapEntry).ToList();
            return new() { Items = items, ContinuationToken = hasMore ? items[^1].MemoryId : null };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw DriverFailure.Retrieval(
                "MongoDB Memory metadata listing failed.",
                exception);
        }
    }

    /// <summary>
    /// Creates what is missing of the three indexes Memory needs, and the collection if that is missing too: one that
    /// lists and clears find a user's memories through, the TTL index that deletes memories once
    /// <see cref="MongoDBMemoryProviderOptions.Retention"/> has passed, and the Vector Search index that recall uses. By
    /// default it waits until the Vector Search index answers queries. An index that exists is never changed.
    /// </summary>
    /// <inheritdoc cref="IMongoDBIndexSetup.EnsureIndexesAsync" />
    public Task EnsureIndexesAsync(
        MongoDBIndexSetupOptions? options = null,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.EnsureIndex,
            mode: null,
            async () =>
            {
                await RegularIndexes.EnsureAsync(_collection, IndexDefinitions, "Memory", cancellationToken)
                    .ConfigureAwait(false);
                _indexCheck.MarkPresent();
                await EnsureVectorIndexAsync(options ?? new MongoDBIndexSetupOptions(), pollInterval: null, cancellationToken)
                    .ConfigureAwait(false);
            },
            static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    /// <inheritdoc />
    public Task ValidateIndexesAsync(CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.ValidateIndex,
            mode: null,
            async () =>
            {
                await RegularIndexes.ValidateAsync(_collection, IndexDefinitions, "Memory", cancellationToken)
                    .ConfigureAwait(false);
                await SearchIndexSetup
                    .ValidateAsync(_collection, [VectorIndex], MapInspectionException, cancellationToken)
                    .ConfigureAwait(false);
            },
            static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    private RequiredSearchIndex VectorIndex =>
        new(
            _options.VectorIndexName,
            "Vector Search",
            SearchIndexType.VectorSearch,
            VectorSearchIndexEquivalence.BuildDefinition(_indexDefinition),
            VectorSearchIndexEquivalence.CheckIndexType,
            ValidateIndex);

    private Task EnsureVectorIndexAsync(
        MongoDBIndexSetupOptions options,
        TimeSpan? pollInterval,
        CancellationToken cancellationToken) =>
        SearchIndexSetup.EnsureAsync(
            _collection,
            [VectorIndex],
            options,
            MapCreateException,
            MapInspectionException,
            TimeProvider,
            cancellationToken,
            pollInterval);

    /// <summary>Creates the missing Vector Search index alone, for tests of its wait.</summary>
    internal Task<string> EnsureVectorSearchIndexAsync(
        bool waitUntilReady = false,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.Memory,
            MongoDBTelemetryOperation.EnsureIndex,
            mode: null,
            async () =>
            {
                var options = new MongoDBIndexSetupOptions
                {
                    WaitUntilReady = waitUntilReady,
                    Timeout = timeout ?? TimeSpan.FromSeconds(60),
                };
                await EnsureVectorIndexAsync(options, pollInterval ?? TimeSpan.FromSeconds(1), cancellationToken)
                    .ConfigureAwait(false);
                return _options.VectorIndexName;
            },
            static _ => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    /// <summary>Validates the Vector Search index alone, without mutating MongoDB.</summary>
    internal Task ValidateVectorSearchIndexAsync(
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

    // By default a run searches everything its user said, in any conversation, and stores under the current one.
    private State GetState(AgentSession? session)
    {
        if (_options.StateFactory is { } stateFactory)
        {
            return stateFactory(session) ?? throw new InvalidOperationException("The StateFactory of the Memory options returned no state.");
        }

        MongoDBSessionIdentity identity = session.RequireMongoDBIdentity("Memory", _options.TrustStoredIdentity);
        if (identity.UserId is null)
        {
            throw new InvalidOperationException(
                "MongoDB Memory cannot tell whose memories to use: the session's identity has no userId. Pass one to " +
                "MongoDBSessionIdentity, or set MongoDBMemoryProviderOptions.StateFactory to use memories that belong to " +
                "no single user.");
        }

        var user = new MongoDBMemoryScope
        {
            ApplicationId = _options.ApplicationId,
            AgentId = _options.AgentId,
            UserId = identity.UserId,
            TenantId = identity.TenantId,
        };
        return new State(user.WithSession(identity.SessionId), user);
    }

    /// <inheritdoc />
    protected override async ValueTask<IEnumerable<ChatMessage>> ProvideMessagesAsync(
        MessageAIContextProvider.InvokingContext context,
        CancellationToken cancellationToken)
    {
        State state = GetState(context.Session);
        string query = string.Join(
            " ",
            context.RequestMessages
                .Select(static message => message.Text)
                .Where(static text => !string.IsNullOrWhiteSpace(text)));
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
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
                // More than are wanted, because the same words from several conversations count once.
                maxResults: Math.Min(100, _options.MaxResults * 4),
                exact: null,
                cancellationToken).ConfigureAwait(false);
            if (_options.MinScore is { } minScore)
            {
                results = [.. results.Where(result => result.Score >= minScore)];
            }

            var seen = new HashSet<(string, string)>();
            results =
            [
                .. results.Where(result => seen.Add((result.Message.Role.Value, result.Message.Text)))
                    .Take(_options.MaxResults),
            ];
            MongoDBRunReport.AddMemoryRecall(query, results);
            return results.Count == 0 ? [] : [MapContextMessage(results)];
        }
        catch (Exception exception) when (IsMemoryFailure(exception))
        {
            _logger.LogWarning("MongoDB Memory adapter retrieval failed: {Reason}.", FailureReason.Describe(exception));
            return [];
        }
    }

    /// <summary>What the agent can go on without: a failure of the database, the model or a stored document, never cancellation.</summary>
    private static bool IsMemoryFailure(Exception exception) =>
        exception is MongoDBRetrievalException or MongoDBPersistenceException or MongoDBEmbeddingException
            or MongoDBUnavailableException or MongoDBMappingException;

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
        IEnumerable<ChatMessage> request = _options.StorageInputRequestMessageFilter is null
            ? WhatTheUserJustSaid(context.RequestMessages)
            : context.RequestMessages;
        IEnumerable<ChatMessage> messages = request.Concat(context.ResponseMessages ?? []);
        try
        {
            await StoreAsync(messages, state.StorageScope, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!_options.PersistenceFailFast && IsMemoryFailure(exception))
        {
            _logger.LogWarning("MongoDB Memory adapter persistence failed: {Reason}.", FailureReason.Describe(exception));
        }
    }

    /// <summary>
    /// The user's messages after the last reply before them. A caller that keeps the conversation itself sends all of it with
    /// every run: the replies in it are not the user's words, and an earlier message was stored by the run it was new in, and
    /// may have been deleted since.
    /// </summary>
    private List<ChatMessage> WhatTheUserJustSaid(IEnumerable<ChatMessage> request)
    {
        var said = new List<ChatMessage>();
        int named = 0;
        bool spoke = false;
        foreach (ChatMessage message in request.Reverse())
        {
            if (message.Role == ChatRole.User)
            {
                // A workflow hands one agent's reply to the next as a message of the user. Only the name tells them apart.
                if (string.IsNullOrWhiteSpace(message.AuthorName))
                {
                    said.Add(message);

                    // The answer to an approval request comes in the middle of a turn.
                    spoke |= !message.Contents.Any(static content => content is ToolApprovalResponseContent);
                }
                else if (spoke)
                {
                    // The agents of a workflow reply after the user's words, so this is a reply to an earlier turn.
                    break;
                }
                else
                {
                    named++;
                }
            }
            else if (message.Role == ChatRole.Assistant &&
                said.Count + named > 0 &&
                // In a workflow the tool calls of the agent whose named reply was just passed belong to the user's turn too.
                // Without such a reply, or before the user's words, a call may be all there is of the reply to an earlier turn.
                !(named > 0 && !spoke && message.Contents.Any(
                    static content => content is FunctionCallContent or ToolApprovalRequestContent)))
            {
                break;
            }
        }

        if (named > 0)
        {
            _logger.LogInformation(
                "MongoDB Memory did not remember {Count} message(s) of the user's role that names an author, as another " +
                "agent's reply in a workflow does. Set StorageInputRequestMessageFilter to choose what is remembered.",
                named);
        }

        said.Reverse();
        return said;
    }

    private async Task<float[][]> EmbedAsync(
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        IEnumerable<string> values,
        CancellationToken cancellationToken)
    {
        string[] inputs = values.ToArray();
        try
        {
            GeneratedEmbeddings<Embedding<float>> generated =
                await embeddingGenerator.GenerateAsync(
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
                if (vector.Length != _indexDefinition.VectorDimensions ||
                    vector.Any(static value => !float.IsFinite(value)))
                {
                    throw new MongoDBEmbeddingException(
                        $"Each embedding must contain {_indexDefinition.VectorDimensions} finite values.");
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
            () => WithDeadlineAsync(
                token => DeleteInnerAsync(filter, token),
                _options.PersistenceTimeout,
                "MongoDB Memory persistence deadline exceeded.",
                cancellationToken),
            static count => new MongoDBTelemetryResult(
                count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                (int)Math.Min(count, int.MaxValue),
                CandidateBucket: null),
            cancellationToken);

    private async Task<long> DeleteInnerAsync(
        FilterDefinition<BsonDocument> filter,
        CancellationToken cancellationToken)
    {
        await _indexCheck.RequireAsync(write: true, cancellationToken).ConfigureAwait(false);
        try
        {
            DeleteResult result = await _collection
                .DeleteManyAsync(filter, new DeleteOptions { Collation = Collation.Simple }, cancellationToken)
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
            throw DriverFailure.Persistence(
                "MongoDB Memory deletion failed.",
                exception);
        }
    }

    private async Task<BsonDocument> RequireIndexAsync(CancellationToken cancellationToken)
    {
        BsonDocument? index = await FindIndexAsync(cancellationToken).ConfigureAwait(false);
        return index ?? throw new MongoDBIndexMissingException(
            $"Vector Search index '{_options.VectorIndexName}' does not exist; create it explicitly.");
    }

    private Task<BsonDocument?> FindIndexAsync(CancellationToken cancellationToken) =>
        MongoDBSearchIndexes.FindAsync(
            _collection.SearchIndexes,
            _options.VectorIndexName,
            MapInspectionException,
            cancellationToken);

    private void ValidateIndex(BsonDocument index, bool requireReady) =>
        VectorSearchIndexEquivalence.Validate(index, _indexDefinition, requireReady);

    private Exception MapInspectionException(MongoException exception) =>
        MongoDBSearchIndexes.IsUnauthorized(exception)
            ? new MongoDBIndexPrivilegeException(
                $"Not authorized to inspect Vector Search index '{_options.VectorIndexName}'.", exception)
            : DriverFailure.Retrieval("MongoDB Memory index inspection failed.", exception);

    private Exception MapCreateException(MongoException exception) =>
        MongoDBSearchIndexes.IsUnauthorized(exception)
            ? new MongoDBIndexPrivilegeException(
                $"Not authorized to create Vector Search index '{_options.VectorIndexName}'.", exception)
            : VectorSearchIndexEquivalence.UnsupportedModel(exception, _options.AutoEmbedModel) ??
              DriverFailure.Persistence("MongoDB Memory index creation failed.", exception);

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

    private static bool HasSupportedVersion(BsonDocument document) =>
        !document.Contains("schema_version") || StoredVersion.IsSupported(document, SchemaVersion);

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
        return new()
        {
            MemoryId = id,
            Message = message,
            Score = document.GetValue("score", 0.0).ToDouble(),
            SessionId = sessionId,
        };
    }

    private static MongoDBMemoryEntry MapEntry(BsonDocument document) =>
        new()
        {
            MemoryId = document["_id"].ToString() ?? string.Empty,
            // Another writer can put anything in the collection, and listing is how such a document is found and deleted.
            Role = OptionalString(document, "role") ?? string.Empty,
            Text = OptionalString(document, "content") ?? string.Empty,
            MessageId = OptionalString(document, "message_id"),
            CreatedAt = document.TryGetValue("created_at", out BsonValue? created) && created.IsValidDateTime
                ? new DateTimeOffset(created.ToUniversalTime())
                : default,
            ApplicationId = OptionalString(document, "application_id"),
            AgentId = OptionalString(document, "agent_id"),
            UserId = OptionalString(document, "user_id"),
            SessionId = OptionalString(document, "session_id"),
            TenantId = OptionalString(document, "tenant_id"),
            ExpiresAt = document.TryGetValue("expires_at", out BsonValue? expires) && expires.IsValidDateTime
                ? new DateTimeOffset(expires.ToUniversalTime())
                : null,
        };

    private static string? OptionalString(BsonDocument document, string name) =>
        document.TryGetValue(name, out BsonValue? value) && value.IsString
            ? value.AsString
            : null;

    /// <summary>
    /// The names and values of the fields that identify a memory: its scope, then the message id, or without one the role,
    /// the author and the text.
    /// </summary>
    private static string MemoryId(IReadOnlyDictionary<string, string> scope, ChatMessage message)
    {
        var values = new List<string> { "memory" };
        foreach ((string name, string value) in scope.OrderBy(static field => field.Key, StringComparer.Ordinal))
        {
            values.AddRange([name, value]);
        }

        if (!string.IsNullOrWhiteSpace(message.MessageId))
        {
            values.AddRange(["message_id", message.MessageId!]);
        }
        else
        {
            values.AddRange(["role", message.Role.Value]);
            if (!string.IsNullOrWhiteSpace(message.AuthorName))
            {
                values.AddRange(["author_name", message.AuthorName!]);
            }

            values.AddRange(["content", message.Text]);
        }

        return StoredId.Create([.. values]);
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
}
