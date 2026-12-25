using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Security.Cryptography;
using System.Text.Json;

namespace MongoDB.AgentFramework;

/// <summary>Persists and replays exact ordered Agent Framework chat history.</summary>
/// <remarks>
/// One provider serves every conversation: whose history a run reads and writes comes from the
/// <see cref="MongoDBSessionIdentity"/> on its session. A run without one fails with a
/// <see cref="MongoDBConfigurationException"/>.
/// </remarks>
public sealed class MongoDBChatHistoryProvider : ChatHistoryProvider, IAsyncDisposable
{
    /// <summary>The stored MongoDB envelope schema version.</summary>
    public const int SchemaVersion = 6;

    /// <summary>
    /// Test-only seam for the clock that bounds operation deadlines; defaults to <see cref="TimeProvider.System"/>
    /// and is never part of the public construction surface.
    /// </summary>
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    // Messages that AI context providers inject (RAG chunks, recalled memories) or that were replayed from history
    // are not part of the conversation, so by default only the caller's own request messages are stored.
    private static readonly Func<IEnumerable<ChatMessage>, IEnumerable<ChatMessage>> ExternalMessagesOnly =
        static messages => messages.Where(
            static message => message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.External);

    private readonly IMongoCollection<BsonDocument> _collection;
    private readonly MongoDBChatHistoryProviderOptions _options;
    private readonly OwnedResource<IMongoClient>? _client;
    private readonly ILogger<MongoDBChatHistoryProvider> _logger;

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
            ApplicationId = options.ApplicationId.Trim(),
            AgentId = options.AgentId.Trim(),
        };
    }

    /// <summary>Gets whether this provider owns its MongoDB client.</summary>
    public bool OwnsClient => _client?.OwnsValue is true;

    /// <inheritdoc />
    public override IReadOnlyList<string> StateKeys => [];

    /// <summary>Loads the identity's latest messages in chronological order.</summary>
    /// <remarks>
    /// When the start of the conversation is left out (<see cref="MongoDBChatHistoryProviderOptions.MaxMessages"/>,
    /// <see cref="MongoDBChatHistoryProviderOptions.MaxAge"/> or expiry), the first messages are also left out while they
    /// hold a tool result or a confirmation that belongs to a message before them: a model service may refuse those.
    /// </remarks>
    public Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(
        MongoDBSessionIdentity identity,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.History,
            MongoDBTelemetryOperation.Load,
            mode: null,
            () => GetMessagesInnerAsync(identity, cancellationToken),
            static messages => new MongoDBTelemetryResult(
                messages.Count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                messages.Count,
                CandidateBucket: null),
            cancellationToken);

    private async Task<IReadOnlyList<ChatMessage>> GetMessagesInnerAsync(
        MongoDBSessionIdentity identity,
        CancellationToken cancellationToken)
    {
        BsonDocument scope = Scope(identity);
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
                    ChatMessage[] messages = [.. documents.Select(DeserializeMessage)];
                    bool complete = documents.Count == 0 || documents[0]["sequence"].ToInt64() <= 1;
                    return complete ? messages : (IReadOnlyList<ChatMessage>)WithoutOrphanedStart(messages);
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

    /// <summary>Drops messages from the start while they answer something that is not among the messages.</summary>
    private static ArraySegment<ChatMessage> WithoutOrphanedStart(ChatMessage[] messages)
    {
        int start = 0;
        while (start < messages.Length && AnswersSomethingEarlier(messages[start]))
        {
            start++;
        }

        return new(messages, start, messages.Length - start);
    }

    /// <summary>Whether the message holds a tool result or a confirmation without the call or request, for a message with nothing before it.</summary>
    private static bool AnswersSomethingEarlier(ChatMessage message) =>
        message.Contents.Any(content => content switch
        {
            // A service that runs tools itself puts the call and its result in one message.
            ToolResultContent result => !message.Contents.OfType<ToolCallContent>().Any(call => call.CallId == result.CallId),
            InputResponseContent response =>
                !message.Contents.OfType<InputRequestContent>().Any(request => request.RequestId == response.RequestId),
            _ => false,
        });

    /// <summary>Appends the messages that are not stored yet to the identity's session.</summary>
    /// <remarks>
    /// A message with a <see cref="ChatMessage.MessageId"/> is stored once: when the same id and content is already in the
    /// session, or twice among the messages, it is skipped, so a save can be repeated. A message without an id is always
    /// new. The save is atomic: sequence allocation and the inserts commit in one transaction, so either every new message
    /// is stored or none is. Order is commit order.
    /// </remarks>
    /// <exception cref="MongoDBCapabilityException">
    /// The deployment does not support multi-document transactions (a standalone <c>mongod</c>).
    /// </exception>
    /// <exception cref="MongoDBPersistenceException">
    /// Nothing was written: for example a message would be stored as a document over MongoDB's 16 MiB document size limit
    /// (sizes are serialized document bytes, so escaped JSON characters count more than one byte), a stored message has
    /// other content than its identity says, or the server or network failed (the cause is the inner exception).
    /// </exception>
    public Task SaveMessagesAsync(
        MongoDBSessionIdentity identity,
        IEnumerable<ChatMessage> messages,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.History,
            MongoDBTelemetryOperation.Persist,
            mode: null,
            () => SaveMessagesInnerAsync(identity, messages, cancellationToken),
            static count => new MongoDBTelemetryResult(
                count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                count,
                CandidateBucket: null),
            cancellationToken);

    private async Task<int> SaveMessagesInnerAsync(
        MongoDBSessionIdentity identity,
        IEnumerable<ChatMessage> messages,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);
        BsonDocument scope = Scope(identity);
        cancellationToken.ThrowIfCancellationRequested();
        ChatMessage[] batch = messages.ToArray();
        if (batch.Length == 0)
        {
            return 0;
        }

        try
        {
            await WithDeadlineAsync(
                async token =>
                {
                    List<Candidate> candidates = Candidates(scope, batch);
                    EnsureCandidatesFit(candidates);
                    await SaveBatchAsync(scope, candidates, token).ConfigureAwait(false);
                },
                _options.PersistenceTimeout,
                "MongoDB History persistence deadline exceeded.",
                cancellationToken).ConfigureAwait(false);
            return batch.Length;
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw new MongoDBPersistenceException(
                "MongoDB History persistence failed.",
                exception);
        }
    }

    /// <summary>The documents to insert, without a message that is there twice.</summary>
    private static List<Candidate> Candidates(BsonDocument scope, IReadOnlyList<ChatMessage> batch)
    {
        var candidates = new List<Candidate>(batch.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (ChatMessage message in batch)
        {
            JsonPayload payload = SerializeMessage(message);
            bool hasMessageId = !string.IsNullOrWhiteSpace(message.MessageId);
            string stableMessageId = hasMessageId
                ? StableMessageId(message.MessageId!, payload.Json)
                : $"~id:{Guid.NewGuid():N}";
            string id = MessageDocumentId(scope, stableMessageId);
            if (!ids.Add(id))
            {
                continue;
            }

            var document = new BsonDocument
            {
                { "_id", id },
                { "_kind", "message" },
                { "schema_version", SchemaVersion },
                { "stable_message_id", stableMessageId },
                { "message_id", message.MessageId is null ? BsonNull.Value : message.MessageId },
                { "role", message.Role.Value },
                { "message", payload.Stored },
            };
            document.AddRange(scope);
            candidates.Add(new Candidate(document, payload, hasMessageId));
        }

        return candidates;
    }

    /// <summary>
    /// Clears only the identity's session and resets its sequence allocator. While a full batch (10,000) of messages
    /// remains they are deleted, oldest first, in batches outside a transaction (a very large session cannot be deleted
    /// in one); the counter and the rest go in one transaction. A clear that fails part way leaves the session usable,
    /// and running it again finishes it.
    /// </summary>
    /// <exception cref="MongoDBCapabilityException">
    /// The deployment does not support multi-document transactions (a standalone <c>mongod</c>).
    /// </exception>
    public Task<long> ClearMessagesAsync(
        MongoDBSessionIdentity identity,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.History,
            MongoDBTelemetryOperation.Delete,
            mode: null,
            () => ClearMessagesInnerAsync(identity, cancellationToken),
            static count => new MongoDBTelemetryResult(
                count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                (int)Math.Min(count, int.MaxValue),
                CandidateBucket: null),
            cancellationToken);

    private async Task<long> ClearMessagesInnerAsync(
        MongoDBSessionIdentity identity,
        CancellationToken cancellationToken)
    {
        BsonDocument scope = Scope(identity);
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

    private const string IndexFeature = "History";

    private List<CreateIndexModel<BsonDocument>> IndexDefinitions()
    {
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

        return models;
    }

    /// <summary>Explicitly provisions required regular and optional TTL indexes.</summary>
    public Task<IReadOnlyList<string>> EnsureIndexesAsync(
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.History,
            MongoDBTelemetryOperation.EnsureIndex,
            mode: null,
            () => RegularIndexes.EnsureAsync(_collection, IndexDefinitions(), IndexFeature, cancellationToken),
            static _ => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    /// <summary>Validates required regular indexes without mutating MongoDB.</summary>
    public Task ValidateIndexesAsync(CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.History,
            MongoDBTelemetryOperation.ValidateIndex,
            mode: null,
            () => RegularIndexes.ValidateAsync(_collection, IndexDefinitions(), IndexFeature, cancellationToken),
            static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    /// <inheritdoc />
    protected override async ValueTask<IEnumerable<ChatMessage>> ProvideChatHistoryAsync(
        InvokingContext context,
        CancellationToken cancellationToken) =>
        await GetMessagesAsync(context.Session.RequireMongoDBIdentity("History"), cancellationToken)
            .ConfigureAwait(false);

    /// <inheritdoc />
    protected override async ValueTask StoreChatHistoryAsync(
        InvokedContext context,
        CancellationToken cancellationToken)
    {
        await SaveMessagesAsync(
            context.Session.RequireMongoDBIdentity("History"),
            context.RequestMessages.Concat(context.ResponseMessages ?? []),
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

    private BsonDocument Scope(MongoDBSessionIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return new BsonDocument
        {
            {
                "scope_discriminator",
                ScopeDiscriminator.Create(
                    identity.TenantId, _options.ApplicationId, _options.AgentId, identity.UserId)
            },
            { "tenant_id", identity.TenantId is null ? BsonNull.Value : identity.TenantId },
            { "application_id", _options.ApplicationId },
            { "agent_id", _options.AgentId },
            { "user_id", identity.UserId is null ? BsonNull.Value : identity.UserId },
            { "session_id", identity.SessionId },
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
            .Inc("sequence", (long)count)
            .SetOnInsert("_kind", "sequence")
            .SetOnInsert("schema_version", SchemaVersion);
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

    /// <summary>Returns the candidates that are not stored; throws when a stored one differs from its candidate.</summary>
    private async Task<List<Candidate>> WithoutStoredAsync(
        BsonDocument scope,
        List<Candidate> candidates,
        IEnumerable<Candidate> lookUp,
        CancellationToken cancellationToken)
    {
        string[] ids = lookUp.Select(static candidate => candidate.Id).ToArray();
        var stored = new Dictionary<string, BsonDocument>(StringComparer.Ordinal);
        for (int start = 0; start < ids.Length; start += PreCheckChunkSize)
        {
            using IAsyncCursor<BsonDocument> cursor = await PrimaryReads.FindAsync(
                Builders<BsonDocument>.Filter.In("_id", ids.Skip(start).Take(PreCheckChunkSize)) &
                    Builders<BsonDocument>.Filter.Eq("_kind", "message") &
                    ScopeFilter(scope),
                new FindOptions<BsonDocument, BsonDocument>(),
                cancellationToken).ConfigureAwait(false);
            foreach (BsonDocument document in await cursor.ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                stored.Add(document["_id"].AsString, document);
            }
        }

        var missing = new List<Candidate>(candidates.Count);
        foreach (Candidate candidate in candidates)
        {
            if (!stored.TryGetValue(candidate.Id, out BsonDocument? existing))
            {
                missing.Add(candidate);
            }
            else if (!IsSameMessage(existing, candidate.Document))
            {
                throw new MongoDBPersistenceException(
                    "A duplicate History message identity contains incompatible stored data.");
            }
        }

        return missing;
    }

    private async Task SaveBatchAsync(
        BsonDocument scope,
        List<Candidate> candidates,
        CancellationToken cancellationToken)
    {
        List<Candidate> pending = await WithoutStoredAsync(
            scope,
            candidates,
            candidates.Where(static candidate => candidate.HasMessageId),
            cancellationToken).ConfigureAwait(false);
        bool counterRepaired = false;
        while (pending.Count > 0)
        {
            MongoException? duplicate = await InsertAsync(scope, pending, cancellationToken).ConfigureAwait(false);
            if (duplicate is null)
            {
                return;
            }

            // A concurrent save may have stored some of the messages first: go on with the others.
            List<Candidate> missing = await WithoutStoredAsync(scope, pending, pending, cancellationToken)
                .ConfigureAwait(false);
            if (missing.Count == pending.Count)
            {
                // None of them is stored. When the duplicate is on the sequence index, stored messages sit at or above the
                // counter (the counter document was deleted or restored from an older state): raise the counter to the
                // highest stored sequence and try once more, whatever the repair found (a concurrent clear or expiry may
                // have removed them). Any other duplicate, or one that survives the retry, is reported as a conflict.
                if (counterRepaired || !IsSequenceIndexDuplicate(duplicate))
                {
                    throw new MongoDBPersistenceException(
                        "A duplicate key error was not caused by a concurrent save of these messages (" +
                        (IsSequenceIndexDuplicate(duplicate)
                            ? "stored messages sit at or above the sequence counter and raising the counter did not help"
                            : "the duplicate is on an index other than the sequence index") +
                        "). Nothing was written.",
                        duplicate);
                }

                _ = await RepairCounterAsync(scope, cancellationToken).ConfigureAwait(false);
                counterRepaired = true;
            }

            pending = missing;
        }
    }

    /// <summary>
    /// Inserts the candidates in one transaction, after the session's last message. Returns the duplicate key error when
    /// one is already stored or its sequence number is taken; then nothing was written and no sequence number was used.
    /// </summary>
    private async Task<MongoException?> InsertAsync(
        BsonDocument scope,
        IReadOnlyList<Candidate> candidates,
        CancellationToken cancellationToken)
    {
        BsonDocument[] documents = candidates.Select(static candidate => candidate.Document).ToArray();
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
                            transaction, scope, documents.Length, token).ConfigureAwait(false);
                        DateTime now = DateTime.UtcNow;
                        for (int ordinal = 0; ordinal < documents.Length; ordinal++)
                        {
                            foreach (BsonElement field in InsertedFields(firstSequence + ordinal, now))
                            {
                                documents[ordinal][field.Name] = field.Value;
                            }
                        }

                        stage = "insert";
                        await _collection.InsertManyAsync(
                            transaction,
                            documents,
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
            return null;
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
            stage == "insert" && LargestDocument(documents) is var largest && largest > BsonDocumentLimits.MaxDocumentBytes)
        {
            // A backstop for EnsureCandidatesFit: the driver refused a document over the limit while it serialized the
            // insert. WithTransactionAsync has aborted the transaction, so nothing was written and no sequence value was
            // used. Any other FormatException is not a size failure and propagates unchanged.
            throw BsonDocumentLimits.Oversized(OversizedMessage, largest, exception);
        }
        catch (MongoException exception) when (stage == "insert" && IsDuplicateKey(exception))
        {
            return exception;
        }
        finally
        {
            session?.Dispose();
        }
    }

    private const string OversizedMessage = "A message in this History batch";

    // R-049: every message is one document, which MongoDB limits to 16 MiB. Each candidate is measured exactly as
    // InsertAsync will insert it, with placeholders for the fields it sets inside the transaction, so an oversized
    // batch fails before any server call. A message that fits only as JSON text is changed to that.
    private void EnsureCandidatesFit(IReadOnlyList<Candidate> candidates)
    {
        BsonElement[] placeholders = InsertedFields(0L, DateTime.UtcNow).ToArray();
        foreach (Candidate candidate in candidates)
        {
            long size = candidate.Payload.Fit(candidate.Document, "message", placeholders);
            if (size > BsonDocumentLimits.MaxDocumentBytes)
            {
                throw BsonDocumentLimits.Oversized(OversizedMessage, size);
            }
        }
    }

    // The fields InsertAsync sets on each candidate inside the transaction. Every one is fixed width (an Int64 and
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

    // The exact size of the largest candidate as it was sent, with the real values in place of EnsureCandidatesFit's
    // placeholders, so a slip there can't hide here. It serializes every candidate, so it runs only on the failure path.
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
            .SetOnInsert("schema_version", SchemaVersion);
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

    private static JsonPayload SerializeMessage(ChatMessage message)
    {
        if (message is null)
        {
            throw new MongoDBMappingException("A History batch cannot contain a null message.");
        }

        try
        {
            return JsonPayload.FromUtf8Json(
                JsonSerializer.SerializeToUtf8Bytes(message, AgentAbstractionsJsonUtilities.DefaultOptions));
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
        StoredVersion.Require(
            document,
            SchemaVersion,
            "A stored History message",
            "Clear the session's history with ClearMessagesAsync, or use another collection.");

        if (!document.TryGetValue("message", out BsonValue payload) ||
            payload is not (BsonDocument or BsonString))
        {
            throw new MongoDBMappingException(
                "Stored History message payload is invalid; migration is required.");
        }

        try
        {
            return JsonSerializer.Deserialize<ChatMessage>(
                    JsonPayload.ReadUtf8Json(payload),
                    AgentAbstractionsJsonUtilities.DefaultOptions) ??
                throw new JsonException("The framework serializer returned null.");
        }
        catch (Exception exception) when (
            exception is JsonException or FormatException or ArgumentException or NotSupportedException
                or InvalidOperationException)
        {
            // Corrupt or foreign data can fail inside content constructors (UriFormatException,
            // ArgumentNullException), not only in the reader.
            throw new MongoDBMappingException(
                "Stored History payload is incompatible; run a supported migration.",
                exception);
        }
    }

    // R-054: a message's identity is its message id and its content, because the framework's history is an append-only
    // list in which one id can recur with different content (a tool-approval request, then the function call it
    // becomes). Same id and same bytes derive the same identity, so a retry stays idempotent.
    internal static string StableMessageId(string messageId, byte[] payload) =>
        $"{messageId}#{Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant()}";

    private static string MessageDocumentId(BsonDocument scope, string stableMessageId) =>
        StoredId.Create(
            "message", scope["scope_discriminator"].AsString, scope["session_id"].AsString, stableMessageId);

    private static string CounterId(BsonDocument scope) =>
        StoredId.Create("sequence", scope["scope_discriminator"].AsString, scope["session_id"].AsString);

    private static bool IsDuplicateKey(MongoException exception) =>
        exception is MongoWriteException
        {
            WriteError.Category: ServerErrorCategory.DuplicateKey,
        } ||
        (exception is MongoBulkWriteException bulk &&
            bulk.WriteErrors.Any(static error => error.Category == ServerErrorCategory.DuplicateKey)) ||
        exception is MongoCommandException { Code: 11000 or 11001 };

    private static bool IsSameMessage(
        BsonDocument existing,
        BsonDocument candidate) =>
        StoredVersion.IsSupported(existing, SchemaVersion) &&
        existing.GetValue("stable_message_id", BsonNull.Value) ==
            candidate.GetValue("stable_message_id", BsonNull.Value) &&
        existing.GetValue("message_id", BsonNull.Value) ==
            candidate.GetValue("message_id", BsonNull.Value) &&
        JsonPayload.SameContent(existing.GetValue("message", BsonNull.Value), candidate["message"]);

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

    /// <summary>A message on its way to the collection.</summary>
    private sealed record Candidate(BsonDocument Document, JsonPayload Payload, bool HasMessageId)
    {
        public string Id => Document["_id"].AsString;
    }
}
