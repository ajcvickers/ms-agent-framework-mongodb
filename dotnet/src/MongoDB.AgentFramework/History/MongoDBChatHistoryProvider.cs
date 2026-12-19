using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace MongoDB.AgentFramework;

/// <summary>Persists and replays exact ordered Agent Framework chat history.</summary>
public sealed class MongoDBChatHistoryProvider : ChatHistoryProvider, IAsyncDisposable
{
    /// <summary>The stored MongoDB envelope schema version.</summary>
    public const int SchemaVersion = 4;

    /// <summary>The public Agent Framework JSON serialization version.</summary>
    public const int FrameworkSerializationVersion = 1;

    /// <summary>
    /// Test-only seam for the clock that bounds operation deadlines; defaults to <see cref="TimeProvider.System"/>
    /// and is never part of the public construction surface.
    /// </summary>
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    private const int RetryStateVersion = 3;

    // Messages that AI context providers inject (RAG chunks, recalled memories) or that were replayed from history
    // are not part of the conversation, so by default only the caller's own request messages are stored.
    private static readonly Func<IEnumerable<ChatMessage>, IEnumerable<ChatMessage>> ExternalMessagesOnly =
        static messages => messages.Where(
            static message => message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.External);

    private static readonly IReadOnlyList<string> ProviderStateKeys =
        ["mongodb_history_pending_batches"];

    private readonly IMongoCollection<BsonDocument> _collection;
    private readonly MongoDBChatHistoryProviderOptions _options;
    private readonly OwnedResource<IMongoClient>? _client;
    private readonly ILogger<MongoDBChatHistoryProvider> _logger;
    private readonly object _retryLock = new();
    private readonly RetryState _directRetryState = new();
    private readonly HashSet<string> _activeRetryAttempts = [];

    /// <summary>Creates a provider over an injected collection, which remains caller-owned.</summary>
    /// <remarks>
    /// This overload's exact parameter signature (no <see cref="ILogger{TCategoryName}"/> parameter) is a binary
    /// compatibility surface: it must never gain a new parameter, including an optional one, because a caller
    /// already compiled against it resolves default argument values at its own compile time, not this callee's.
    /// Use the sibling overload accepting an explicit <see cref="ILogger{TCategoryName}"/> for structured operation
    /// telemetry. See docs/development/observability-security/dotnet-telemetry.md.
    /// </remarks>
    public MongoDBChatHistoryProvider(
        IMongoCollection<BsonDocument> collection,
        MongoDBChatHistoryProviderOptions options)
        : this(collection, options, logger: null)
    {
    }

    /// <summary>
    /// Creates a provider over an injected collection, which remains caller-owned, with an explicit logger for
    /// structured operation telemetry. See docs/development/observability-security/dotnet-telemetry.md.
    /// </summary>
    public MongoDBChatHistoryProvider(
        IMongoCollection<BsonDocument> collection,
        MongoDBChatHistoryProviderOptions options,
        ILogger<MongoDBChatHistoryProvider>? logger)
        : this(collection, new ValidatedOptions<MongoDBChatHistoryProviderOptions>(PrepareOptions(options)), logger)
    {
    }

    /// <summary>
    /// Core constructor accepting an already-validated, independent options snapshot (produced exactly once by
    /// <see cref="PrepareOptions"/>), so this never re-validates or re-trims caller-supplied options a second
    /// time. This matters for the connection-string-owned-client family below: if options were validated again
    /// after the owned client already existed and that later validation ever threw, the client would leak, since
    /// no <see cref="MongoDBChatHistoryProvider"/> instance would ever exist to dispose it.
    /// </summary>
    private MongoDBChatHistoryProvider(
        IMongoCollection<BsonDocument> collection,
        ValidatedOptions<MongoDBChatHistoryProviderOptions> options,
        ILogger<MongoDBChatHistoryProvider>? logger)
        : base(
            options.Value.ProvideOutputMessageFilter,
            options.Value.StoreInputRequestMessageFilter ?? ExternalMessagesOnly,
            options.Value.StoreInputResponseMessageFilter)
    {
        _options = options.Value;
        _collection = collection ?? throw new ArgumentNullException(nameof(collection));
        _logger = logger ?? NullLogger<MongoDBChatHistoryProvider>.Instance;
    }

    /// <summary>Creates a provider over an injected database, which remains caller-owned.</summary>
    /// <remarks>See the collection constructor's remarks on why this overload's signature must stay exact.</remarks>
    public MongoDBChatHistoryProvider(
        IMongoDatabase database,
        string collectionName,
        MongoDBChatHistoryProviderOptions options)
        : this(database, collectionName, options, logger: null)
    {
    }

    /// <summary>
    /// Creates a provider over an injected database, which remains caller-owned, with an explicit logger for
    /// structured operation telemetry.
    /// </summary>
    public MongoDBChatHistoryProvider(
        IMongoDatabase database,
        string collectionName,
        MongoDBChatHistoryProviderOptions options,
        ILogger<MongoDBChatHistoryProvider>? logger)
        : this(
            (database ?? throw new ArgumentNullException(nameof(database))).GetCollection<BsonDocument>(
                MongoDBChatHistoryProviderOptions.RequireText(collectionName, nameof(collectionName))),
            options,
            logger)
    {
    }

    /// <summary>Creates a provider over an injected client, which remains caller-owned.</summary>
    /// <remarks>See the collection constructor's remarks on why this overload's signature must stay exact.</remarks>
    public MongoDBChatHistoryProvider(
        IMongoClient client,
        string databaseName,
        string collectionName,
        MongoDBChatHistoryProviderOptions options)
        : this(client, databaseName, collectionName, options, logger: null)
    {
    }

    /// <summary>
    /// Creates a provider over an injected client, which remains caller-owned, with an explicit logger for
    /// structured operation telemetry.
    /// </summary>
    public MongoDBChatHistoryProvider(
        IMongoClient client,
        string databaseName,
        string collectionName,
        MongoDBChatHistoryProviderOptions options,
        ILogger<MongoDBChatHistoryProvider>? logger)
        : this(
            (client ?? throw new ArgumentNullException(nameof(client))).GetDatabase(
                MongoDBChatHistoryProviderOptions.RequireText(databaseName, nameof(databaseName))),
            collectionName,
            options,
            logger)
    {
    }

    /// <summary>Creates a provider-owned client from a connection string.</summary>
    /// <remarks>See the collection constructor's remarks on why this overload's signature must stay exact.</remarks>
    public MongoDBChatHistoryProvider(
        string connectionString,
        string databaseName,
        string collectionName,
        MongoDBChatHistoryProviderOptions options)
        : this(connectionString, databaseName, collectionName, options, logger: null)
    {
    }

    /// <summary>
    /// Creates a provider-owned client from a connection string, with an explicit logger for structured operation
    /// telemetry.
    /// </summary>
    public MongoDBChatHistoryProvider(
        string connectionString,
        string databaseName,
        string collectionName,
        MongoDBChatHistoryProviderOptions options,
        ILogger<MongoDBChatHistoryProvider>? logger)
        : this(connectionString, databaseName, collectionName, options, clientFactory: null, logger)
    {
    }

    /// <summary>
    /// Test-only seam mirroring <see cref="MongoClientFactory.FromConnectionString"/>'s existing
    /// <c>clientFactory</c> override. It exists solely so tests can substitute the underlying
    /// <see cref="IMongoClient"/> and prove that a validation/construction failure occurring after the owned
    /// client is created still disposes it; it is internal because it is not part of the public surface.
    /// </summary>
    internal MongoDBChatHistoryProvider(
        string connectionString,
        string databaseName,
        string collectionName,
        MongoDBChatHistoryProviderOptions options,
        Func<string, IMongoClient>? clientFactory,
        ILogger<MongoDBChatHistoryProvider>? logger = null)
        : this(Connect(connectionString, databaseName, collectionName, options, clientFactory), logger)
    {
    }

    private MongoDBChatHistoryProvider(
        (OwnedResource<IMongoClient> Client,
         IMongoCollection<BsonDocument> Collection,
         MongoDBChatHistoryProviderOptions Options) connected,
        ILogger<MongoDBChatHistoryProvider>? logger)
        : this(connected.Collection, new ValidatedOptions<MongoDBChatHistoryProviderOptions>(connected.Options), logger)
    {
        _client = connected.Client;
    }

    /// <summary>
    /// Validates and snapshots every constructor argument that does not require a MongoDB client (via
    /// <see cref="PrepareOptions"/>) entirely before creating an owned client, and disposes that client if the
    /// subsequent database/collection resolution step fails. Mirrors <see cref="MongoDBAgentSessionStore"/>'s
    /// and <see cref="MongoDBRAGProvider"/>'s equivalent construction-exception-safety design.
    /// </summary>
    private static (OwnedResource<IMongoClient> Client,
        IMongoCollection<BsonDocument> Collection,
        MongoDBChatHistoryProviderOptions Options) Connect(
        string connectionString,
        string databaseName,
        string collectionName,
        MongoDBChatHistoryProviderOptions options,
        Func<string, IMongoClient>? clientFactory)
    {
        MongoDBChatHistoryProviderOptions validated = PrepareOptions(options);
        string validDatabaseName =
            MongoDBChatHistoryProviderOptions.RequireText(databaseName, nameof(databaseName));
        string validCollectionName =
            MongoDBChatHistoryProviderOptions.RequireText(collectionName, nameof(collectionName));

        OwnedResource<IMongoClient> client =
            MongoClientFactory.FromConnectionString(connectionString, clientFactory);
        try
        {
            IMongoCollection<BsonDocument> collection = client.Value
                .GetDatabase(validDatabaseName)
                .GetCollection<BsonDocument>(validCollectionName);
            return (client, collection, validated);
        }
        catch
        {
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    /// <summary>
    /// Validates and produces a single independent, trimmed options snapshot. Called exactly once per
    /// construction path (whether or not an owned client is created), so a caller-supplied
    /// <see cref="MongoDBChatHistoryProviderOptions"/> is never inspected twice.
    /// </summary>
    private static MongoDBChatHistoryProviderOptions PrepareOptions(MongoDBChatHistoryProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        return options with
        {
            TenantId = options.TenantId?.Trim(),
            ApplicationId = options.ApplicationId.Trim(),
            AgentId = options.AgentId.Trim(),
            SessionId = options.SessionId.Trim(),
        };
    }

    /// <summary>Gets whether this provider owns its MongoDB client.</summary>
    public bool OwnsClient => _client?.OwnsValue is true;

    /// <inheritdoc />
    public override IReadOnlyList<string> StateKeys => ProviderStateKeys;

    /// <summary>Loads the latest authorized messages in chronological order.</summary>
    public Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(
        string sessionId,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.History,
            MongoDBTelemetryOperation.Load,
            mode: null,
            () => GetMessagesInnerAsync(sessionId, cancellationToken),
            static messages => new MongoDBTelemetryResult(
                messages.Count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                messages.Count,
                CandidateBucket: null),
            cancellationToken);

    private async Task<IReadOnlyList<ChatMessage>> GetMessagesInnerAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        BsonDocument scope = SessionScope(sessionId);
        cancellationToken.ThrowIfCancellationRequested();
        return await WithDeadlineAsync(
            async token =>
            {
                try
                {
                    FilterDefinition<BsonDocument> filter = ScopeFilter(scope) &
                        Builders<BsonDocument>.Filter.Eq("_kind", "message");
                    if (_options.MaxAge is { } maxAge)
                    {
                        filter &= Builders<BsonDocument>.Filter.Gte(
                            "created_at",
                            DateTime.UtcNow - maxAge);
                    }

                    var options = new FindOptions<BsonDocument, BsonDocument>
                    {
                        Sort = Builders<BsonDocument>.Sort.Descending("sequence"),
                        Limit = _options.MaxMessages,
                    };
                    using IAsyncCursor<BsonDocument> cursor = await _collection.FindAsync(
                        filter,
                        options,
                        token).ConfigureAwait(false);
                    var documents = new List<BsonDocument>();
                    while (await cursor.MoveNextAsync(token).ConfigureAwait(false))
                    {
                        documents.AddRange(cursor.Current);
                    }

                    documents.Reverse();
                    return (IReadOnlyList<ChatMessage>)documents.Select(DeserializeMessage).ToArray();
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (MongoDBIntegrationException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is MongoException or TimeoutException)
                {
                    throw new MongoDBRetrievalException(
                        "MongoDB History retrieval failed.",
                        exception);
                }
            },
            _options.RetrievalTimeout,
            "MongoDB History retrieval deadline exceeded.",
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Appends an exact idempotent message batch to the authorized session.</summary>
    /// <remarks>
    /// The batch is atomic: sequence allocation and the message inserts commit in one transaction, so a batch is all
    /// or nothing. Order is commit order, so a batch retried after a later batch committed is ordered after it.
    /// </remarks>
    /// <exception cref="MongoDBCapabilityException">
    /// The deployment does not support multi-document transactions (a standalone <c>mongod</c>).
    /// </exception>
    /// <exception cref="MongoDBPersistenceException">
    /// The batch was not written: for example a message would be stored as a document over MongoDB's 16 MiB document
    /// size limit (sizes are serialized document bytes, so escaped JSON characters count more than one byte), two
    /// messages of the batch share a message ID and identical content, the batch is partly stored or conflicts with
    /// stored messages, or the server or network failed (the cause is the inner exception).
    /// </exception>
    public Task SaveMessagesAsync(
        string sessionId,
        IEnumerable<ChatMessage> messages,
        CancellationToken cancellationToken = default) =>
        SaveMessagesCoreAsync(sessionId, messages, sessionState: null, cancellationToken);

    private Task SaveMessagesCoreAsync(
        string sessionId,
        IEnumerable<ChatMessage> messages,
        AgentSessionStateBag? sessionState,
        CancellationToken cancellationToken) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.History,
            MongoDBTelemetryOperation.Persist,
            mode: null,
            () => SaveMessagesCoreInnerAsync(sessionId, messages, sessionState, cancellationToken),
            static count => new MongoDBTelemetryResult(
                count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                count,
                CandidateBucket: null),
            cancellationToken);

    private async Task<int> SaveMessagesCoreInnerAsync(
        string sessionId,
        IEnumerable<ChatMessage> messages,
        AgentSessionStateBag? sessionState,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);
        BsonDocument scope = SessionScope(sessionId);
        cancellationToken.ThrowIfCancellationRequested();
        ChatMessage[] batch = messages.ToArray();
        if (batch.Length == 0)
        {
            return 0;
        }

        RetryAttempt? retryAttempt = null;
        try
        {
            await WithDeadlineAsync(
                async token =>
                {
                    var prepared = new List<PreparedMessage>(batch.Length);
                    for (int ordinal = 0; ordinal < batch.Length; ordinal++)
                    {
                        ChatMessage message = batch[ordinal];
                        prepared.Add(
                            new PreparedMessage(
                                message,
                                SerializeMessage(message),
                                ordinal,
                                !string.IsNullOrWhiteSpace(message.MessageId)));
                    }

                    string batchFingerprint = BatchFingerprint(scope, prepared);
                    int reserve = prepared.Any(static item => !item.HasFrameworkId) ? prepared.Count : 0;
                    retryAttempt = BeginRetryAttempt(batchFingerprint, reserve, sessionState);
                    var positionIds = new HashSet<string>(StringComparer.Ordinal);
                    List<BsonDocument> candidates = Candidates(scope, prepared, retryAttempt.Attempt, positionIds);

                    var distinct = new HashSet<string>(StringComparer.Ordinal);
                    foreach (PreparedMessage item in prepared)
                    {
                        if (item.HasFrameworkId &&
                            !distinct.Add(StableMessageId(item.Message.MessageId!, item.Payload.Bytes)))
                        {
                            throw new MongoDBPersistenceException(
                                $"A History batch contains a duplicate message ID ('{item.Message.MessageId}') " +
                                "with identical content; a message ID may repeat in a batch only with different " +
                                "content. The batch was not written.");
                        }
                    }

                    EnsureCandidatesFit(candidates);
                    try
                    {
                        await SaveBatchAsync(scope, candidates, positionIds, token).ConfigureAwait(false);
                    }
                    catch (PositionCollisionException)
                    {
                        // C1: the positions this attempt reserved hold other content, so the session state is stale (a
                        // state restored from before a save that committed, or a fork of one). Start a new lineage, which
                        // no stored row can use, and save once more; the messages are appended.
                        RestartLineage(retryAttempt, reserve, sessionState);
                        positionIds.Clear();
                        candidates = Candidates(scope, prepared, retryAttempt.Attempt, positionIds);
                        EnsureCandidatesFit(candidates);
                        try
                        {
                            await SaveBatchAsync(scope, candidates, positionIds, token).ConfigureAwait(false);
                        }
                        catch (PositionCollisionException exception)
                        {
                            throw new MongoDBPersistenceException(
                                "A History batch collided with stored messages under a new lineage as well: positions " +
                                "it reserved hold other content. The batch was not written.",
                                exception);
                        }
                    }
                },
                _options.PersistenceTimeout,
                "MongoDB History persistence deadline exceeded.",
                cancellationToken).ConfigureAwait(false);
            FinishRetryAttempt(retryAttempt, sessionState, retryableFailure: false);
            return batch.Length;
        }
        catch (OperationCanceledException)
        {
            FinishRetryAttempt(retryAttempt, sessionState, retryableFailure: true);
            throw;
        }
        catch (MongoDBTimeoutException)
        {
            FinishRetryAttempt(retryAttempt, sessionState, retryableFailure: true);
            throw;
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            FinishRetryAttempt(retryAttempt, sessionState, retryableFailure: true);
            throw new MongoDBPersistenceException(
                "MongoDB History persistence failed.",
                exception);
        }
        catch
        {
            FinishRetryAttempt(retryAttempt, sessionState, retryableFailure: false);
            throw;
        }
    }

    // The documents to insert. An id-less message takes its identity from the attempt's own lineage and base, not the
    // session's current lineage, so an attempt reserved before the session started a new lineage still derives the
    // identities it may already have committed. The _id of every position-derived candidate goes into positionIds.
    private static List<BsonDocument> Candidates(
        BsonDocument scope,
        IReadOnlyList<PreparedMessage> prepared,
        RetryAttemptState attempt,
        HashSet<string> positionIds)
    {
        var candidates = new List<BsonDocument>(prepared.Count);
        foreach (PreparedMessage item in prepared)
        {
            string stableMessageId = item.HasFrameworkId
                ? StableMessageId(item.Message.MessageId!, item.Payload.Bytes)
                : PositionMessageId(attempt.Lineage!, attempt.Base!.Value + item.Ordinal);
            string id = ScopedId(scope, stableMessageId);
            if (!item.HasFrameworkId)
            {
                positionIds.Add(id);
            }

            var candidate = new BsonDocument
            {
                { "_id", id },
                { "_kind", "message" },
                { "schema_version", SchemaVersion },
                { "framework_version", FrameworkSerializationVersion },
                { "stable_message_id", stableMessageId },
                {
                    "message_id",
                    item.Message.MessageId is null
                        ? BsonNull.Value
                        : item.Message.MessageId
                },
                { "role", item.Message.Role.Value },
                { "message", item.Payload },
            };
            candidate.AddRange(scope);
            candidates.Add(candidate);
        }

        return candidates;
    }

    /// <summary>
    /// Clears only the authorized session and resets its sequence allocator. While a full batch (10,000) of messages
    /// remains they are deleted, oldest first, in batches outside a transaction (a very large session cannot be deleted
    /// in one); the counter and the rest go in one transaction. A clear that fails part way leaves the session usable,
    /// and running it again finishes it.
    /// </summary>
    /// <exception cref="MongoDBCapabilityException">
    /// The deployment does not support multi-document transactions (a standalone <c>mongod</c>).
    /// </exception>
    public Task<long> ClearMessagesAsync(
        string sessionId,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.History,
            MongoDBTelemetryOperation.Delete,
            mode: null,
            () => ClearMessagesInnerAsync(sessionId, cancellationToken),
            static count => new MongoDBTelemetryResult(
                count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                (int)Math.Min(count, int.MaxValue),
                CandidateBucket: null),
            cancellationToken);

    private async Task<long> ClearMessagesInnerAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        BsonDocument scope = SessionScope(sessionId);
        cancellationToken.ThrowIfCancellationRequested();
        return await WithDeadlineAsync(
            async token =>
            {
                IClientSessionHandle? session = null;
                try
                {
                    session = await _collection.Database.Client
                        .StartSessionAsync(cancellationToken: token).ConfigureAwait(false);
                    long batched = await DeleteMessageBatchesAsync(session, scope, token).ConfigureAwait(false);
                    return batched + await session.WithTransactionAsync(
                        async (transaction, transactionToken) =>
                        {
                            try
                            {
                                // Counter first: it takes the session's write lock at the start of the snapshot, so a
                                // save committed during a long message delete cannot conflict the clear (which would
                                // otherwise restart, and under steady saves never finish); saves wait for the clear.
                                await _collection.DeleteOneAsync(
                                    transaction,
                                    Builders<BsonDocument>.Filter.Eq("_id", CounterId(scope)) &
                                        Builders<BsonDocument>.Filter.Eq("_kind", "sequence") &
                                        ScopeFilter(scope),
                                    cancellationToken: transactionToken).ConfigureAwait(false);
                                DeleteResult result = await _collection.DeleteManyAsync(
                                    transaction,
                                    ScopeFilter(scope) &
                                        Builders<BsonDocument>.Filter.Eq("_kind", "message"),
                                    cancellationToken: transactionToken).ConfigureAwait(false);
                                if (!result.IsAcknowledged)
                                {
                                    throw new MongoDBPersistenceException(
                                        "MongoDB History clear was not acknowledged.");
                                }

                                transactionToken.ThrowIfCancellationRequested();
                                return result.DeletedCount;
                            }
                            catch (Exception) when (transactionToken.IsCancellationRequested)
                            {
                                await MongoDBTransactionSupport.AbortWithOwnDeadlineAsync(transaction).ConfigureAwait(false);
                                throw;
                            }
                        },
                        HistoryTransactionOptions(),
                        token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (session is not null)
                    {
                        MongoDBTransactionSupport.EndServerTransaction(session, _collection.Database.Client);
                    }

                    throw;
                }
                catch (Exception exception) when (MongoDBTransactionSupport.IsUnsupported(exception))
                {
                    throw new MongoDBCapabilityException(
                        "MongoDB Chat History requires a deployment that supports multi-document transactions (a " +
                        "replica set or sharded cluster). This deployment does not support them, so nothing was " +
                        "cleared. Use a replica set (a single-node replica set is enough), a sharded cluster or " +
                        "mongos.",
                        exception);
                }
                catch (MongoDBIntegrationException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is MongoException or TimeoutException)
                {
                    throw new MongoDBPersistenceException(
                        "MongoDB History persistence failed.",
                        exception);
                }
                finally
                {
                    session?.Dispose();
                }
            },
            _options.PersistenceTimeout,
            "MongoDB History persistence deadline exceeded.",
            cancellationToken).ConfigureAwait(false);
    }

    // A clear deletes messages in batches of this size outside a transaction; one transaction holding a very large
    // session exceeds the server's transaction limits (the oldest-pinned-ID error, transactionLifetimeLimitSeconds).
    internal const int ClearBatchSize = 10_000;

    /// <summary>
    /// Deletes the session's messages, oldest first, in bounded batches while at least one full batch remains, so the
    /// transaction that follows (counter, remainder) stays small. A save that commits meanwhile is removed by that
    /// transaction. Every batch is idempotent, so an interrupted clear is finished by running it again, and oldest first
    /// means an interrupted clear leaves a contiguous suffix, not a history with holes.
    /// </summary>
    private async Task<long> DeleteMessageBatchesAsync(
        IClientSessionHandle session,
        BsonDocument scope,
        CancellationToken token)
    {
        IMongoCollection<BsonDocument> majority = _collection.WithWriteConcern(WriteConcern.WMajority);
        FilterDefinition<BsonDocument> messages =
            ScopeFilter(scope) & Builders<BsonDocument>.Filter.Eq("_kind", "message");
        long deleted = 0;
        bool transactionsChecked = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            using IAsyncCursor<BsonDocument> cursor = await PrimaryReads.FindAsync(
                messages,
                new FindOptions<BsonDocument, BsonDocument>
                {
                    Limit = ClearBatchSize,
                    Sort = Builders<BsonDocument>.Sort.Ascending("sequence"),
                    Projection = Builders<BsonDocument>.Projection.Include("_id"),
                },
                token).ConfigureAwait(false);
            // The _id values stay BsonValues: a foreign or corrupt document may have a non-string _id.
            BsonValue[] ids = (await cursor.ToListAsync(token).ConfigureAwait(false))
                .Select(static document => document["_id"])
                .ToArray();
            if (ids.Length < ClearBatchSize)
            {
                return deleted;
            }

            if (!transactionsChecked)
            {
                // Before the first delete: a deployment without transactions (a standalone mongod holding what an
                // earlier build wrote) must fail with nothing deleted, as the capability message says.
                await CheckTransactionsAreSupportedAsync(session, scope, token).ConfigureAwait(false);
                transactionsChecked = true;
            }

            DeleteResult result = await majority.DeleteManyAsync(
                messages & Builders<BsonDocument>.Filter.In("_id", ids),
                // The $in list is exact; without the hint the planner walks the message-unique index and examines
                // the whole session for every batch.
                new DeleteOptions { Hint = new BsonDocument("_id", 1) },
                token).ConfigureAwait(false);
            if (!result.IsAcknowledged)
            {
                throw new MongoDBPersistenceException("MongoDB History clear was not acknowledged.");
            }

            deleted += result.DeletedCount;
            if (result.DeletedCount == 0)
            {
                // Another clear removed them first; the transaction below removes whatever is left.
                return deleted;
            }
        }
    }

    /// <summary>A read-only transaction that fails the way any transaction does on a deployment without support.</summary>
    private Task CheckTransactionsAreSupportedAsync(
        IClientSessionHandle session,
        BsonDocument scope,
        CancellationToken token) =>
        session.WithTransactionAsync(
            async (transaction, transactionToken) =>
            {
                using IAsyncCursor<BsonDocument> cursor = await _collection.FindAsync(
                    transaction,
                    Builders<BsonDocument>.Filter.Eq("_id", CounterId(scope)) & ScopeFilter(scope),
                    new FindOptions<BsonDocument, BsonDocument> { Limit = 1 },
                    transactionToken).ConfigureAwait(false);
                _ = await cursor.ToListAsync(transactionToken).ConfigureAwait(false);
                return true;
            },
            HistoryTransactionOptions(),
            token);

    /// <summary>Explicitly provisions required regular and optional TTL indexes.</summary>
    public Task<IReadOnlyList<string>> EnsureIndexesAsync(
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.History,
            MongoDBTelemetryOperation.EnsureIndex,
            mode: null,
            () => EnsureIndexesInnerAsync(cancellationToken),
            static _ => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    private async Task<IReadOnlyList<string>> EnsureIndexesInnerAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var scopeKeys = new BsonDocument
        {
            { "scope_discriminator", 1 },
            { "session_id", 1 },
        };
        var partial = new BsonDocument
        {
            { "_kind", "message" },
            { "scope_discriminator", new BsonDocument("$type", "string") },
        };
        var models = new List<CreateIndexModel<BsonDocument>>
        {
            new(
                new BsonDocumentIndexKeysDefinition<BsonDocument>(
                    new BsonDocument(scopeKeys).Add("stable_message_id", 1)),
                new CreateIndexOptions<BsonDocument>
                {
                    Name = "history_scoped_message_unique",
                    Unique = true,
                    PartialFilterExpression = partial,
                }),
            new(
                new BsonDocumentIndexKeysDefinition<BsonDocument>(
                    new BsonDocument(scopeKeys).Add("sequence", 1)),
                new CreateIndexOptions<BsonDocument>
                {
                    Name = "history_scoped_sequence",
                    Unique = true,
                    PartialFilterExpression = partial,
                }),
        };
        if (_options.Retention is not null)
        {
            models.Add(
                new CreateIndexModel<BsonDocument>(
                    Builders<BsonDocument>.IndexKeys.Ascending("expires_at"),
                    new CreateIndexOptions<BsonDocument>
                    {
                        Name = "history_expiration_ttl",
                        ExpireAfter = TimeSpan.Zero,
                        PartialFilterExpression = partial,
                    }));
        }

        try
        {
            return (await _collection.Indexes.CreateManyAsync(
                models,
                cancellationToken).ConfigureAwait(false)).ToArray();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw new MongoDBPersistenceException(
                "MongoDB History index provisioning failed.",
                exception);
        }
    }

    /// <summary>Validates required regular indexes without mutating MongoDB.</summary>
    public Task ValidateIndexesAsync(CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.History,
            MongoDBTelemetryOperation.ValidateIndex,
            mode: null,
            () => ValidateIndexesInnerAsync(cancellationToken),
            static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    private async Task ValidateIndexesInnerAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using IAsyncCursor<BsonDocument> cursor = await _collection.Indexes.ListAsync(
                cancellationToken).ConfigureAwait(false);
            var indexes = new List<BsonDocument>();
            while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                indexes.AddRange(cursor.Current);
            }

            string[] scopeKeys = ["scope_discriminator", "session_id"];
            var partial = new BsonDocument
            {
                { "_kind", "message" },
                { "scope_discriminator", new BsonDocument("$type", "string") },
            };
            ValidateIndex(
                indexes,
                "history_scoped_message_unique",
                [.. scopeKeys, "stable_message_id"],
                expectedUnique: true,
                partial);
            ValidateIndex(
                indexes,
                "history_scoped_sequence",
                [.. scopeKeys, "sequence"],
                expectedUnique: true,
                partial);
            if (_options.Retention is not null)
            {
                BsonDocument ttl = ValidateIndex(
                    indexes,
                    "history_expiration_ttl",
                    ["expires_at"],
                    expectedUnique: false,
                    partial);
                if (!ttl.TryGetValue("expireAfterSeconds", out BsonValue seconds) ||
                    seconds.IsBsonNull ||
                    seconds.ToDouble() != 0)
                {
                    throw new MongoDBIndexMismatchException(
                        "Regular index 'history_expiration_ttl' does not match the required History definition.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (MongoDBIntegrationException)
        {
            throw;
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw new MongoDBRetrievalException(
                "MongoDB History index validation failed.",
                exception);
        }
    }

    /// <inheritdoc />
    protected override async ValueTask<IEnumerable<ChatMessage>> ProvideChatHistoryAsync(
        InvokingContext context,
        CancellationToken cancellationToken) =>
        await GetMessagesAsync(_options.SessionId, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    protected override async ValueTask StoreChatHistoryAsync(
        InvokedContext context,
        CancellationToken cancellationToken)
    {
        await SaveMessagesCoreAsync(
            _options.SessionId,
            context.RequestMessages.Concat(context.ResponseMessages ?? []),
            context.Session?.StateBag,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
        }
    }

    private BsonDocument SessionScope(string sessionId)
    {
        if (!string.Equals(sessionId?.Trim(), _options.SessionId, StringComparison.Ordinal))
        {
            throw new MongoDBConfigurationException(
                "The requested SessionId does not match this provider's authorized session.");
        }

        var dimensions = new BsonDocument
        {
            { "tenant_id", _options.TenantId is null ? BsonNull.Value : _options.TenantId },
            { "application_id", _options.ApplicationId },
            { "agent_id", _options.AgentId },
            { "user_id", BsonNull.Value },
        };
        return new BsonDocument
        {
            {
                "scope_discriminator",
                CanonicalScopeDiscriminator(
                    _options.TenantId,
                    _options.ApplicationId,
                    _options.AgentId)
            },
            { "tenant_id", dimensions["tenant_id"] },
            { "application_id", dimensions["application_id"] },
            { "agent_id", dimensions["agent_id"] },
            { "user_id", BsonNull.Value },
            { "session_id", _options.SessionId },
        };
    }

    // The $type term repeats what the equality already implies, but the query planner only uses an index whose partial
    // filter it can prove the query satisfies, and it cannot infer { $type: "string" } from an equality; without it
    // every load, clear and counter repair scans the whole collection.
    private static FilterDefinition<BsonDocument> ScopeFilter(BsonDocument scope)
    {
        var filter = new BsonDocument(scope)
        {
            ["scope_discriminator"] = new BsonDocument
            {
                { "$eq", scope["scope_discriminator"] },
                { "$type", "string" },
            },
        };
        return new BsonDocumentFilterDefinition<BsonDocument>(filter);
    }

    private async Task<long> AllocateSequenceAsync(
        IClientSessionHandle session,
        BsonDocument scope,
        int count,
        CancellationToken cancellationToken)
    {
        UpdateDefinition<BsonDocument> update = Builders<BsonDocument>.Update
            .Inc("sequence", count)
            .SetOnInsert("_kind", "sequence")
            .SetOnInsert("schema_version", SchemaVersion)
            .SetOnInsert("framework_version", FrameworkSerializationVersion);
        foreach (BsonElement element in scope)
        {
            update = update.SetOnInsert(element.Name, element.Value);
        }

        BsonDocument? counter = await _collection.FindOneAndUpdateAsync(
            session,
            CounterFilter(scope),
            update,
            new FindOneAndUpdateOptions<BsonDocument, BsonDocument>
            {
                IsUpsert = true,
                ReturnDocument = ReturnDocument.After,
            },
            cancellationToken).ConfigureAwait(false);
        if (counter is null || !counter.TryGetValue("sequence", out BsonValue sequence))
        {
            throw new MongoDBPersistenceException(
                "MongoDB History sequence allocation returned no value.");
        }

        return sequence.ToInt64() - count + 1;
    }

    // The scope fields (not only _id) are in the filter so a collection sharded on { scope_discriminator, session_id },
    // the only shard key the unique indexes allow, can target the upsert: before MongoDB 7.1 a sharded findAndModify
    // must target one shard, and an _id-only filter targets every shard that owns a chunk.
    private static FilterDefinition<BsonDocument> CounterFilter(BsonDocument scope) =>
        Builders<BsonDocument>.Filter.Eq("_id", CounterId(scope)) &
        new BsonDocumentFilterDefinition<BsonDocument>(scope);

    private IMongoCollection<BsonDocument> PrimaryReads =>
        _collection.WithReadPreference(ReadPreference.Primary);

    // Every option is pinned: an unset one falls back to the client's default, and a client default read concern of
    // "available" or "linearizable" is rejected inside a transaction (InvalidOptions, code 72).
    private static TransactionOptions HistoryTransactionOptions() =>
        new(
            readConcern: ReadConcern.Local,
            readPreference: ReadPreference.Primary,
            writeConcern: WriteConcern.WMajority);

    // The _id $in list is sent in chunks: one command with hundreds of thousands of ids exceeds the server's
    // message size limit (about 430,000 ids), however the batch itself commits.
    private const int PreCheckChunkSize = 5_000;

    private async Task<List<BsonDocument>> FindBatchAsync(
        BsonDocument scope,
        IReadOnlyList<BsonDocument> candidates,
        CancellationToken cancellationToken)
    {
        var found = new List<BsonDocument>();
        for (int start = 0; start < candidates.Count; start += PreCheckChunkSize)
        {
            string[] ids = candidates
                .Skip(start)
                .Take(PreCheckChunkSize)
                .Select(static c => c["_id"].AsString)
                .ToArray();
            using IAsyncCursor<BsonDocument> cursor = await PrimaryReads.FindAsync(
                Builders<BsonDocument>.Filter.In("_id", ids) &
                    Builders<BsonDocument>.Filter.Eq("_kind", "message") &
                    ScopeFilter(scope),
                new FindOptions<BsonDocument, BsonDocument>(),
                cancellationToken).ConfigureAwait(false);
            found.AddRange(await cursor.ToListAsync(cancellationToken).ConfigureAwait(false));
        }

        return found;
    }

    /// <summary>
    /// Returns true when every candidate is already stored and compatible; throws when only some are, or when a stored
    /// one differs. When a stored row holds a position identity of this batch (positionIds) and the batch is not stored
    /// exactly, the session state is stale and <see cref="PositionCollisionException"/> is thrown, unless a message with
    /// an ID conflicts, which fails as before.
    /// </summary>
    private static bool IsFullyStored(
        IReadOnlyList<BsonDocument> existing,
        IReadOnlyList<BsonDocument> candidates,
        HashSet<string> positionIds)
    {
        if (existing.Count == 0)
        {
            return false;
        }

        if (existing.Count != candidates.Count)
        {
            if (existing.Any(d => positionIds.Contains(d["_id"].AsString)))
            {
                throw new PositionCollisionException();
            }

            throw new MongoDBPersistenceException(
                "A History batch is partly stored: some of its messages (same ID and content) already exist and " +
                "others do not. The batch was not written; clear the session or save only the messages that are " +
                "not stored.");
        }

        var byId = existing.ToDictionary(static d => d["_id"].AsString, StringComparer.Ordinal);
        bool positionConflict = false;
        foreach (BsonDocument candidate in candidates)
        {
            string id = candidate["_id"].AsString;
            if (!IsCompatibleDuplicate(byId[id], candidate))
            {
                if (!positionIds.Contains(id))
                {
                    throw new MongoDBPersistenceException(
                        "A duplicate History message identity contains incompatible stored data.");
                }

                positionConflict = true;
            }
        }

        if (positionConflict)
        {
            throw new PositionCollisionException();
        }

        return true;
    }

    private async Task SaveBatchAsync(
        BsonDocument scope,
        List<BsonDocument> candidates,
        HashSet<string> positionIds,
        CancellationToken cancellationToken,
        bool counterRepaired = false)
    {
        if (IsFullyStored(
                await FindBatchAsync(scope, candidates, cancellationToken).ConfigureAwait(false),
                candidates,
                positionIds))
        {
            return;
        }

        string stage = "counter";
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
                        stage = "counter";
                        long firstSequence = await AllocateSequenceAsync(
                            transaction, scope, candidates.Count, token).ConfigureAwait(false);
                        DateTime now = DateTime.UtcNow;
                        for (int ordinal = 0; ordinal < candidates.Count; ordinal++)
                        {
                            BsonDocument candidate = candidates[ordinal];
                            foreach (BsonElement field in InsertedFields(firstSequence + ordinal, now))
                            {
                                candidate[field.Name] = field.Value;
                            }
                        }

                        stage = "insert";
                        await _collection.InsertManyAsync(
                            transaction,
                            candidates,
                            new InsertManyOptions { IsOrdered = true },
                            token).ConfigureAwait(false);

                        // The driver commits with this token. A cancelled token makes it mark the transaction committed
                        // without sending anything, leaving it open on the server, so stop here and abort instead.
                        token.ThrowIfCancellationRequested();
                        return true;
                    }
                    catch (Exception) when (token.IsCancellationRequested)
                    {
                        await MongoDBTransactionSupport.AbortWithOwnDeadlineAsync(transaction).ConfigureAwait(false);
                        throw;
                    }
                },
                HistoryTransactionOptions(),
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
                "MongoDB Chat History requires a deployment that supports multi-document transactions (a replica " +
                "set or sharded cluster) so that sequence allocation and the message writes commit atomically. " +
                "This deployment does not support them, so nothing was written. Use a replica set (a single-node " +
                "replica set is enough), a sharded cluster or mongos.",
                exception);
        }
        catch (FormatException exception) when (
            stage == "insert" && LargestDocument(candidates) is var largest && largest > BsonDocumentLimits.MaxDocumentBytes)
        {
            // A backstop for EnsureCandidatesFit: the driver refused a document over the limit while it serialized the
            // insert. WithTransactionAsync has aborted the transaction, so nothing was written and no sequence value was
            // used. Any other FormatException is not a size failure and propagates unchanged.
            throw BsonDocumentLimits.Oversized(OversizedMessage, largest, exception);
        }
        catch (MongoException exception) when (stage == "insert" && IsDuplicateKey(exception))
        {
            // A concurrent writer committed first. The aborted transaction burned no sequence value. Read after
            // WithTransactionAsync has returned, never on the aborted session.
            List<BsonDocument> existing = await FindBatchAsync(scope, candidates, cancellationToken)
                .ConfigureAwait(false);
            if (!IsFullyStored(existing, candidates, positionIds))
            {
                // None of this batch is stored. When the duplicate is on the sequence index, stored messages sit at or
                // above the counter (the counter document was deleted or restored from an older state): raise the
                // counter to the highest stored sequence and try once more, whatever the repair found (a concurrent
                // clear or expiry may have removed them). Any other duplicate, or one that survives the retry, is
                // reported as a conflict.
                if (!counterRepaired && IsSequenceIndexDuplicate(exception))
                {
                    _ = await RepairCounterAsync(scope, cancellationToken).ConfigureAwait(false);
                    await SaveBatchAsync(scope, candidates, positionIds, cancellationToken, counterRepaired: true)
                        .ConfigureAwait(false);
                    return;
                }

                throw new MongoDBPersistenceException(
                    "A duplicate key error was not caused by a concurrent save of this batch (" +
                    (IsSequenceIndexDuplicate(exception)
                        ? "stored messages sit at or above the sequence counter and raising the counter did not help"
                        : "the duplicate is on an index other than the sequence index") +
                    "). The batch was not written.",
                    exception);
            }
        }
        finally
        {
            session?.Dispose();
        }
    }

    private const string OversizedMessage = "A message in this History batch";

    // R-049: every message is one document, which MongoDB limits to 16 MiB. Each candidate is measured exactly as
    // SaveBatchAsync will insert it, with placeholders for the fields it sets inside the transaction, so an oversized
    // batch fails before any server call. The failure is not retryable: the same bytes fail every time.
    private void EnsureCandidatesFit(IReadOnlyList<BsonDocument> candidates)
    {
        BsonElement[] placeholders = InsertedFields(0L, DateTime.UtcNow).ToArray();
        foreach (BsonDocument candidate in candidates)
        {
            long size = BsonDocumentLimits.MeasureWithPayload(candidate, "message", placeholders);
            if (size > BsonDocumentLimits.MaxDocumentBytes)
            {
                throw BsonDocumentLimits.Oversized(OversizedMessage, size);
            }
        }
    }

    // The fields SaveBatchAsync sets on each candidate inside the transaction. Every one is fixed width (an Int64 and
    // DateTimes), so EnsureCandidatesFit measures them exactly with placeholder values.
    private IEnumerable<BsonElement> InsertedFields(long sequence, DateTime now)
    {
        yield return new BsonElement("sequence", sequence);
        yield return new BsonElement("created_at", now);
        if (_options.Retention is { } retention)
        {
            yield return new BsonElement("expires_at", now + retention);
        }
    }

    // The exact size of the largest candidate, measured independently of EnsureCandidatesFit's shortcut so a slip there
    // can't hide here. It serializes (and allocates) every candidate in full, so it runs only on the failure path.
    private static long LargestDocument(IReadOnlyList<BsonDocument> candidates) =>
        candidates.Count == 0 ? 0 : candidates.Max(BsonDocumentLimits.Measure);

    private const string SequenceIndexName = "history_scoped_sequence";

    // The sequence counter and stored sequences stay far below 2^53; a larger stored value is corruption and must not be
    // written into the counter (every later $inc would fail).
    private const long MaxRepairedSequence = 1L << 53;

    /// <summary>True when a duplicate-key failure names the unique sequence index.</summary>
    private static bool IsSequenceIndexDuplicate(MongoException exception) =>
        exception switch
        {
            MongoBulkWriteException bulk => bulk.WriteErrors.Any(static error =>
                error.Category == ServerErrorCategory.DuplicateKey &&
                error.Message.Contains(SequenceIndexName, StringComparison.Ordinal)),
            MongoWriteException write => write.WriteError.Category == ServerErrorCategory.DuplicateKey &&
                write.WriteError.Message.Contains(SequenceIndexName, StringComparison.Ordinal),
            MongoCommandException command => command.Message.Contains(SequenceIndexName, StringComparison.Ordinal),
            _ => false,
        };

    /// <summary>Raises the session's counter to the highest stored sequence; false when nothing is stored.</summary>
    private async Task<bool> RepairCounterAsync(BsonDocument scope, CancellationToken cancellationToken)
    {
        using IAsyncCursor<BsonDocument> cursor = await PrimaryReads.FindAsync(
            Builders<BsonDocument>.Filter.Eq("_kind", "message") &
                ScopeFilter(scope) &
                new BsonDocumentFilterDefinition<BsonDocument>(
                    new BsonDocument("sequence", new BsonDocument("$type", new BsonArray { "int", "long" }))),
            new FindOptions<BsonDocument, BsonDocument>
            {
                Sort = Builders<BsonDocument>.Sort.Descending("sequence"),
                Limit = 1,
                Projection = Builders<BsonDocument>.Projection.Include("sequence"),
            },
            cancellationToken).ConfigureAwait(false);
        BsonDocument? highest = (await cursor.ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        if (highest is null ||
            !highest.TryGetValue("sequence", out BsonValue sequence) ||
            !sequence.IsNumeric ||
            sequence.ToInt64() is < 0 or > MaxRepairedSequence)
        {
            return false;
        }

        UpdateDefinition<BsonDocument> update = Builders<BsonDocument>.Update
            .Max("sequence", sequence.ToInt64())
            .SetOnInsert("_kind", "sequence")
            .SetOnInsert("schema_version", SchemaVersion)
            .SetOnInsert("framework_version", FrameworkSerializationVersion);
        foreach (BsonElement element in scope)
        {
            update = update.SetOnInsert(element.Name, element.Value);
        }

        // This upsert runs outside a transaction and its filter carries the scope fields as well as _id, so the server
        // does not retry it when another writer creates the counter document first (E11000 on _id). The document exists
        // then, so repeating the update applies $max to it.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await _collection.FindOneAndUpdateAsync(
                    CounterFilter(scope),
                    update,
                    new FindOneAndUpdateOptions<BsonDocument, BsonDocument> { IsUpsert = true },
                    cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (MongoException exception) when (attempt < 2 && IsDuplicateKey(exception))
            {
            }
        }
    }

    private static BsonBinaryData SerializeMessage(ChatMessage message)
    {
        if (message is null)
        {
            throw new MongoDBMappingException("A History batch cannot contain a null message.");
        }

        try
        {
            // The framework serializer's exact UTF-8 bytes are stored verbatim as BSON Binary. Parsing them into a
            // BsonDocument would retype JSON numbers by heuristic, which is lossy (large integers, trailing-zero
            // decimals); MongoDBAgentSessionStore and MongoDBCheckpointStore store their payloads the same way.
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
                message,
                AgentAbstractionsJsonUtilities.DefaultOptions);
            return new BsonBinaryData(bytes, BsonBinarySubType.Binary);
        }
        catch (Exception exception) when (
            exception is JsonException or FormatException or ArgumentException or InvalidCastException
                or NotSupportedException or InvalidOperationException)
        {
            throw new MongoDBMappingException(
                "Agent Framework ChatMessage could not be serialized losslessly.",
                exception);
        }
    }

    private static ChatMessage DeserializeMessage(BsonDocument document)
    {
        if (!document.TryGetValue("schema_version", out BsonValue schema) ||
            !schema.IsInt32 ||
            schema.AsInt32 != SchemaVersion)
        {
            throw new MongoDBMappingException(
                "Unsupported History schema version: only version 4 can be read. Versions 1 and 2 cannot, and " +
                "neither can version 3: version 2 introduced a breaking authorization-scope boundary, version 3 " +
                "stores each message as exact JSON bytes and version 4 identifies a message by its id and " +
                "content. Clear the stored history (ClearMessagesAsync), or write a migration that deserializes " +
                "and re-serializes each message with the framework serializer, before replay; converting version 3 " +
                "data also requires recomputing stable_message_id and _id, so clearing the session is the supported " +
                "path.");
        }

        if (!document.TryGetValue("framework_version", out BsonValue framework) ||
            !framework.IsInt32 ||
            framework.AsInt32 != FrameworkSerializationVersion)
        {
            throw new MongoDBMappingException(
                "Unsupported framework serialization version; run a supported migration before replay.");
        }

        if (!document.TryGetValue("message", out BsonValue payload) ||
            !payload.IsBsonBinaryData)
        {
            throw new MongoDBMappingException(
                "Stored History message payload is invalid; migration is required.");
        }

        try
        {
            return JsonSerializer.Deserialize<ChatMessage>(
                    payload.AsBsonBinaryData.Bytes,
                    AgentAbstractionsJsonUtilities.DefaultOptions) ??
                throw new JsonException("The framework serializer returned null.");
        }
        catch (Exception exception) when (
            exception is JsonException or FormatException or ArgumentException or NotSupportedException
                or InvalidOperationException)
        {
            // Corrupt or foreign bytes can fail inside content constructors (UriFormatException,
            // ArgumentNullException), not only in the reader.
            throw new MongoDBMappingException(
                "Stored History payload is incompatible; run a supported migration.",
                exception);
        }
    }

    private static string BatchFingerprint(
        BsonDocument scope,
        IEnumerable<PreparedMessage> messages)
    {
        var value = new BsonDocument
        {
            { "scope", scope },
            {
                "messages",
                new BsonArray(messages.Select(
                    static item => (BsonValue)Convert.ToBase64String(item.Payload.Bytes)))
            },
        };
        return Hash(value.ToJson());
    }

    // R-054: a message's identity is its message id and its content, because the framework's history is an append-only
    // list in which one id can recur with different content (a tool-approval request, then the function call it
    // becomes). Same id and same bytes derive the same identity, so a retry stays idempotent.
    internal static string StableMessageId(string messageId, byte[] payload) =>
        $"{messageId}#{Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant()}";

    // R-028: an id-less message is identified by where its batch was reserved in the session's retry state. Same
    // lineage and position derive the same identity on every attempt; a genuine repeat reserves a later position.
    // A "~pos:" identity ends in ':' plus at most 19 digits, and a framework-id identity always ends in '#' plus 64 hex
    // digits, so the two forms cannot collide whatever the lineage holds.
    internal static string PositionMessageId(string lineage, long position) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"~pos:{lineage}:{position}");

    private static string ScopedId(BsonDocument scope, string messageId) =>
        Hash($"message|{scope.ToJson()}|{messageId}");

    private static string CounterId(BsonDocument scope) =>
        $"history-sequence:{Hash(scope.ToJson())}";

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string CanonicalScopeDiscriminator(
        string? tenantId,
        string applicationId,
        string agentId)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(
            stream,
            new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("dimensions");
            writer.WriteStartObject();
            writer.WriteString("agent_id", agentId);
            writer.WriteString("application_id", applicationId);
            if (tenantId is null)
            {
                writer.WriteNull("tenant_id");
            }
            else
            {
                writer.WriteString("tenant_id", tenantId);
            }

            writer.WriteNull("user_id");
            writer.WriteEndObject();
            writer.WriteNumber("version", 1);
            writer.WriteEndObject();
        }

        return Convert.ToHexString(SHA256.HashData(stream.ToArray())).ToLowerInvariant();
    }

    private RetryAttempt BeginRetryAttempt(
        string fingerprint,
        int reserve,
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

            RetryAttemptState attempt = batch.Failed!.Count == 0
                ? new RetryAttemptState()
                : batch.Failed[0];
            if (batch.Failed.Count > 0)
            {
                batch.Failed.RemoveAt(0);
            }

            if (reserve > 0 && attempt.Base is null)
            {
                state.Lineage ??= Guid.NewGuid().ToString("N");
                attempt.Lineage = state.Lineage;
                attempt.Base = state.Next;
                state.Next += reserve;
            }

            string attemptId = Guid.NewGuid().ToString();
            batch.InFlight!.Add(attemptId, attempt);
            // The only save before the first server call, and under the lock: when the session has no state yet,
            // LoadRetryState returns a detached new state, so two attempts begun on different threads would each
            // create a lineage and the last write would win, leaving the other attempt's Base under a foreign lineage.
            // Saving here means the second attempt loads the first one's lineage and advanced cursor. It runs before the
            // attempt is registered as active: if it throws, the attempt is not left active, and a state that kept the
            // in-flight entry turns it into a failed attempt (with its reservation) on the next load.
            SaveRetryState(sessionState, state);
            _activeRetryAttempts.Add(attemptId);
            return new RetryAttempt(fingerprint, attemptId, attempt);
        }
    }

    // C1: the attempt's reserved positions hold other content, so the session state is stale. The session and the
    // attempt move to a new lineage whose first positions the attempt takes; other attempts in the state keep the
    // lineage they reserved under, so their retries still derive the identities they may have committed.
    private void RestartLineage(
        RetryAttempt retryAttempt,
        int reserve,
        AgentSessionStateBag? sessionState)
    {
        lock (_retryLock)
        {
            RetryState state = LoadRetryState(sessionState);
            NormalizeRetryState(state);
            state.Lineage = Guid.NewGuid().ToString("N");
            state.Next = reserve;
            retryAttempt.Attempt.Lineage = state.Lineage;
            retryAttempt.Attempt.Base = 0;
            if (!state.Batches!.TryGetValue(retryAttempt.Fingerprint, out RetryBatch? batch))
            {
                batch = new();
                state.Batches.Add(retryAttempt.Fingerprint, batch);
            }

            batch.InFlight![retryAttempt.AttemptId] = retryAttempt.Attempt;
            SaveRetryState(sessionState, state);
        }
    }

    private void FinishRetryAttempt(
        RetryAttempt? attempt,
        AgentSessionStateBag? sessionState,
        bool retryableFailure)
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
            if (retryableFailure)
            {
                batch.Failed!.Add(attempt.Attempt);
            }

            if (batch.Failed!.Count == 0 && batch.InFlight.Count == 0)
            {
                state.Batches.Remove(attempt.Fingerprint);
            }

            SaveRetryState(sessionState, state);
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
            foreach ((string attemptId, RetryAttemptState attempt) in
                     batch.InFlight!.ToArray())
            {
                if (!_activeRetryAttempts.Contains(attemptId))
                {
                    batch.Failed!.Add(attempt);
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

        if (state.Next < 0 ||
            (state.Lineage is null && state.Next != 0) ||
            (state.Lineage is not null && string.IsNullOrWhiteSpace(state.Lineage)))
        {
            throw InvalidRetryState("the position cursor is invalid");
        }

        // Only an attempt reserved under the current lineage is bounded by its cursor: one reserved before the session
        // started a new lineage keeps its own lineage and positions.
        void CheckReserved(RetryAttemptState attempt)
        {
            if (attempt.Base is { } reserved &&
                string.Equals(attempt.Lineage, state.Lineage, StringComparison.Ordinal) &&
                reserved >= state.Next)
            {
                throw InvalidRetryState("an attempt reserves a position beyond the cursor");
            }
        }

        foreach ((string fingerprint, RetryBatch? batch) in state.Batches)
        {
            if (string.IsNullOrWhiteSpace(fingerprint) ||
                batch?.Failed is null ||
                batch.InFlight is null)
            {
                throw InvalidRetryState("a batch has an invalid shape");
            }

            foreach (RetryAttemptState? attempt in batch.Failed)
            {
                ValidateRetryAttempt(attempt, "failed attempt");
                CheckReserved(attempt!);
            }

            foreach ((string attemptId, RetryAttemptState? attempt) in batch.InFlight)
            {
                if (string.IsNullOrWhiteSpace(attemptId))
                {
                    throw InvalidRetryState("an in-flight attempt ID is empty");
                }

                ValidateRetryAttempt(attempt, "in-flight attempt");
                CheckReserved(attempt!);
            }
        }
    }

    private static void ValidateRetryAttempt(
        RetryAttemptState? attempt,
        string location)
    {
        // A position needs both a lineage and a base: one without the other, a negative base or a blank lineage is invalid.
        if (attempt is null ||
            attempt.Base is < 0 ||
            (attempt.Base is null) != (attempt.Lineage is null) ||
            (attempt.Lineage is not null && string.IsNullOrWhiteSpace(attempt.Lineage)))
        {
            throw InvalidRetryState($"{location} contains an invalid position");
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

        if (state.Batches!.Count == 0 && state.Lineage is null)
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
            "MongoDB History provider session retry state is invalid and cannot be migrated. " +
            "Migration guidance: clear 'mongodb_history_pending_batches' or restore a supported state version.";
        return innerException is null
            ? new MongoDBConfigurationException($"{guidance} Detail: {detail}.")
            : new MongoDBConfigurationException(
                $"{guidance} Detail: {detail}.",
                innerException);
    }

    private static bool IsDuplicateKey(MongoException exception) =>
        exception is MongoWriteException
        {
            WriteError.Category: ServerErrorCategory.DuplicateKey,
        } ||
        (exception is MongoBulkWriteException bulk &&
            bulk.WriteErrors.Any(static error => error.Category == ServerErrorCategory.DuplicateKey)) ||
        exception is MongoCommandException { Code: 11000 or 11001 };

    private static bool IsCompatibleDuplicate(
        BsonDocument existing,
        BsonDocument candidate) =>
        existing.GetValue("schema_version", BsonNull.Value) == SchemaVersion &&
        existing.GetValue("framework_version", BsonNull.Value) == FrameworkSerializationVersion &&
        existing.GetValue("stable_message_id", BsonNull.Value) ==
            candidate.GetValue("stable_message_id", BsonNull.Value) &&
        existing.GetValue("message_id", BsonNull.Value) ==
            candidate.GetValue("message_id", BsonNull.Value) &&
        existing.GetValue("message", BsonNull.Value) ==
            candidate.GetValue("message", BsonNull.Value);

    private static BsonDocument ValidateIndex(
        IEnumerable<BsonDocument> indexes,
        string name,
        IReadOnlyList<string> expectedKeys,
        bool expectedUnique,
        BsonDocument expectedPartial)
    {
        BsonDocument? index = indexes.FirstOrDefault(
            value => value.GetValue("name", "").AsString == name);
        if (index is null)
        {
            throw new MongoDBIndexMissingException(
                $"Regular index '{name}' does not exist; create it explicitly.");
        }

        if (!index.TryGetValue("key", out BsonValue keys) ||
            !keys.IsBsonDocument ||
            !keys.AsBsonDocument.Names.SequenceEqual(expectedKeys, StringComparer.Ordinal) ||
            keys.AsBsonDocument.Values.Any(value => value.ToInt32() != 1) ||
            index.GetValue("unique", false).ToBoolean() != expectedUnique ||
            index.GetValue("partialFilterExpression", BsonNull.Value) != expectedPartial)
        {
            throw new MongoDBIndexMismatchException(
                $"Regular index '{name}' does not match the required History definition.");
        }

        return index;
    }

    private async Task<T> WithDeadlineAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        TimeSpan? timeout,
        string timeoutMessage,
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
            throw new MongoDBTimeoutException(timeoutMessage, exception);
        }
    }

    private async Task WithDeadlineAsync(
        Func<CancellationToken, Task> operation,
        TimeSpan? timeout,
        string timeoutMessage,
        CancellationToken cancellationToken)
    {
        await WithDeadlineAsync(
            async token =>
            {
                await operation(token).ConfigureAwait(false);
                return true;
            },
            timeout,
            timeoutMessage,
            cancellationToken).ConfigureAwait(false);
    }

    private sealed record PreparedMessage(
        ChatMessage Message,
        BsonBinaryData Payload,
        int Ordinal,
        bool HasFrameworkId);

    private sealed record RetryAttempt(
        string Fingerprint,
        string AttemptId,
        RetryAttemptState Attempt);

    // Thrown by IsFullyStored when the batch's position identities are taken by other content (C1); caught once in
    // SaveMessagesCoreInnerAsync, which starts a new lineage and saves again. Never leaves the provider.
    private sealed class PositionCollisionException : Exception
    {
    }

    private sealed class RetryState
    {
        public int Version { get; set; } = RetryStateVersion;

        public Dictionary<string, RetryBatch>? Batches { get; set; } = [];

        // R-028: the lineage (random, created the first time an id-less message is saved) and the next unreserved
        // position. A fresh state gets a fresh lineage, so it can never derive an identity an earlier state used.
        public string? Lineage { get; set; }

        public long Next { get; set; }
    }

    private sealed class RetryBatch
    {
        public List<RetryAttemptState>? Failed { get; set; } = [];

        public Dictionary<string, RetryAttemptState>? InFlight { get; set; } = [];
    }

    private sealed class RetryAttemptState
    {
        // The lineage the positions were reserved under, and the first position reserved for the batch's messages; both
        // null for a batch whose messages all carry an id. The attempt keeps its lineage when the session later starts a
        // new one.
        public string? Lineage { get; set; }

        public long? Base { get; set; }
    }
}
