using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace MongoDB.AgentFramework;

/// <summary>Persists and replays exact ordered Agent Framework chat history.</summary>
/// <remarks>
/// One provider serves every conversation: whose history a run reads and writes comes from the
/// <see cref="MongoDBSessionIdentity"/> on its session. A run without one fails with a
/// <see cref="MongoDBConfigurationException"/>.
/// </remarks>
public sealed class MongoDBChatHistoryProvider : ChatHistoryProvider, IMongoDBIndexSetup
{
    /// <summary>The stored MongoDB envelope schema version.</summary>
    internal const int SchemaVersion = 6;

    /// <summary>The version of a message whose files are kept apart: a reader that does not know of them cannot read it.</summary>
    internal const int AttachmentSchemaVersion = 7;

    private const string AttachmentsField = "attachments";

    private const string AttachmentKeyField = "attachments.key";

    private const int KeyBatchSize = 1000;

    // The one document that says what the keys of this collection's files start with.
    private const string PrefixId = "attachment-prefix";

    // An upload that has not finished may be a save in progress, here or in another collection that shares the store.
    private static readonly TimeSpan IncompleteUploadAge = TimeSpan.FromDays(1);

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
    private readonly FirstUseIndexCheck _indexCheck = FirstUseIndexCheck.None;
    private readonly MongoDBChatHistoryProviderOptions _options;
    private readonly ILogger<MongoDBChatHistoryProvider> _logger;

    /// <summary>Creates the provider. The caller keeps the database: nothing here is disposed.</summary>
    public MongoDBChatHistoryProvider(
        IMongoDatabase database,
        MongoDBChatHistoryProviderOptions options,
        ILoggerFactory? loggerFactory = null)
        : this(
            OptionChecks.GetCollection(
                database, (options ?? throw new ArgumentNullException(nameof(options))).CollectionName),
            options,
            loggerFactory?.CreateLogger<MongoDBChatHistoryProvider>())
    {
        _indexCheck = new FirstUseIndexCheck(_collection, () => IndexDefinitions(), IndexFeature);
    }

    /// <summary>For tests, which wrap the collection. It ignores <see cref="MongoDBChatHistoryProviderOptions.CollectionName"/>.</summary>
    internal MongoDBChatHistoryProvider(
        IMongoCollection<BsonDocument> collection,
        MongoDBChatHistoryProviderOptions options,
        ILogger<MongoDBChatHistoryProvider>? logger = null)
        : base(
            (options ?? throw new ArgumentNullException(nameof(options))).ProvideOutputMessageFilter,
            options.StorageInputRequestMessageFilter ?? ExternalMessagesOnly,
            options.StorageInputResponseMessageFilter)
    {
        _options = options.Copy();
        _collection = collection ?? throw new ArgumentNullException(nameof(collection));
        _logger = logger ?? NullLogger<MongoDBChatHistoryProvider>.Instance;
    }

    internal bool KeepsAttachments => _options.Attachments is not null;

    /// <inheritdoc />
    public override IReadOnlyList<string> StateKeys => [UnansweredCalls.StateKey];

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
                await _indexCheck.RequireAsync(write: false, token).ConfigureAwait(false);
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
                    var messages = new ChatMessage[documents.Count];
                    for (int index = 0; index < messages.Length; index++)
                    {
                        messages[index] = await ReadMessageAsync(documents[index], token).ConfigureAwait(false);
                    }

                    bool complete = documents.Count == 0 || documents[0]["sequence"].ToInt64() <= 1;
                    return complete ? messages : (IReadOnlyList<ChatMessage>)WithoutOrphanedStart(messages);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (MongoDBAgentFrameworkException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is MongoException or TimeoutException)
                {
                    throw DriverFailure.Retrieval(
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
    /// <exception cref="MongoDBAgentFrameworkException">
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
                    await _indexCheck.RequireAsync(write: true, token).ConfigureAwait(false);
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
            throw DriverFailure.Persistence(
                "MongoDB History persistence failed.",
                exception);
        }
    }

    /// <summary>The documents to insert, without a message that is there twice.</summary>
    private List<Candidate> Candidates(BsonDocument scope, IReadOnlyList<ChatMessage> batch)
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
            var files = new List<(string Key, AttachmentPayload.Attachment File)>();
            if (_options.Attachments is not null)
            {
                // After the identity, which is that of the message as the application gave it.
                (byte[] stripped, IReadOnlyList<AttachmentPayload.Attachment> taken) =
                    AttachmentPayload.TakeOut(payload.Json, _options.MaxInlineAttachmentBytes);
                if (taken.Count > 0)
                {
                    payload = JsonPayload.FromUtf8Json(stripped);
                    files.AddRange(taken.Select(static file => (Guid.NewGuid().ToString("N"), file)));
                    document["schema_version"] = AttachmentSchemaVersion;
                    document["message"] = payload.Stored;
                    document.Add(AttachmentsField, new BsonArray(files.Select(static attachment => new BsonDocument
                    {
                        { "path", attachment.File.Path },
                        { "key", attachment.Key },
                        { "media_type", attachment.File.MediaType },
                        { "size", (long)attachment.File.Content.Length },
                    })));
                }
            }

            candidates.Add(new Candidate(document, payload, hasMessageId, files));
        }

        return candidates;
    }

    /// <summary>
    /// Clears only the identity's session, with the files its messages keep in
    /// <see cref="MongoDBChatHistoryProviderOptions.Attachments"/>, and resets its sequence allocator. While more than a batch (10,000) of messages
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

    /// <summary>
    /// Clears every session of one user that this provider's application and agent hold, each as
    /// <see cref="ClearMessagesAsync"/> clears it, and returns how many messages were deleted. Messages that a run saves
    /// while the call is made can remain. A call that fails part way has cleared some sessions; running it again finishes
    /// it. <see cref="MongoDBChatHistoryProviderOptions.PersistenceTimeout"/> bounds each session, not the whole call.
    /// </summary>
    /// <param name="userId">The user. Trimmed, as in a session's identity.</param>
    /// <param name="tenantId">
    /// The user's tenant. <see langword="null"/> clears the sessions stored without a tenant, never every tenant's.
    /// </param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="MongoDBCapabilityException">
    /// The deployment does not support multi-document transactions (a standalone <c>mongod</c>).
    /// </exception>
    public Task<long> ClearUserMessagesAsync(
        string userId,
        string? tenantId = null,
        CancellationToken cancellationToken = default)
    {
        string user = OptionChecks.RequireArgument(userId, nameof(userId)).Trim();
        string? tenant = MongoDBSessionIdentity.OptionalText(tenantId, nameof(tenantId));
        return MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.History,
            MongoDBTelemetryOperation.Delete,
            mode: null,
            () => ClearUserMessagesInnerAsync(user, tenant, cancellationToken),
            static count => new MongoDBTelemetryResult(
                count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                (int)Math.Min(count, int.MaxValue),
                CandidateBucket: null),
            cancellationToken);
    }

    private async Task<long> ClearUserMessagesInnerAsync(
        string userId,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        long deleted = 0;
        // Sessions in order of their id, each once: a user who is still talking cannot keep the call going.
        string last = string.Empty;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? sessionId = await WithDeadlineAsync(
                token => NextSessionAsync(UserScope(userId, tenantId), last, token),
                _options.PersistenceTimeout,
                "MongoDB History persistence deadline exceeded.",
                cancellationToken).ConfigureAwait(false);
            if (sessionId is null)
            {
                return deleted;
            }

            deleted += await ClearMessagesInnerAsync(
                new MongoDBSessionIdentity(sessionId, userId, tenantId), cancellationToken).ConfigureAwait(false);
            last = sessionId;
        }
    }

    /// <summary>The first of the user's sessions, after <paramref name="last"/>, that holds a message.</summary>
    private async Task<string?> NextSessionAsync(BsonDocument userScope, string last, CancellationToken token)
    {
        await _indexCheck.RequireAsync(write: true, token).ConfigureAwait(false);
        try
        {
            using IAsyncCursor<BsonDocument> cursor = await PrimaryReads.FindAsync(
                ScopeFilter(userScope) &
                    Builders<BsonDocument>.Filter.Eq("_kind", "message") &
                    Builders<BsonDocument>.Filter.Gt("session_id", last),
                new FindOptions<BsonDocument, BsonDocument>
                {
                    Limit = 1,
                    Sort = Builders<BsonDocument>.Sort.Ascending("session_id"),
                    Projection = Builders<BsonDocument>.Projection.Include("session_id"),
                },
                token).ConfigureAwait(false);
            List<BsonDocument> found = await cursor.ToListAsync(token).ConfigureAwait(false);
            return found.Count == 0 ? null : found[0]["session_id"].AsString;
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw DriverFailure.Persistence("MongoDB History persistence failed.", exception);
        }
    }

    private async Task<long> ClearMessagesInnerAsync(
        MongoDBSessionIdentity identity,
        CancellationToken cancellationToken)
    {
        BsonDocument scope = Scope(identity);
        cancellationToken.ThrowIfCancellationRequested();

        // Files go before the messages that name them: a clear that fails can then be run again.
        var deletedFiles = new HashSet<string>(StringComparer.Ordinal);
        if (_options.Attachments is not null)
        {
            List<string> keys = await WithDeadlineAsync(
                async token =>
                {
                    await _indexCheck.RequireAsync(write: true, token).ConfigureAwait(false);
                    try
                    {
                        return await FileKeysAsync(scope, session: null, token).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is MongoException or TimeoutException)
                    {
                        throw DriverFailure.Persistence("MongoDB History persistence failed.", exception);
                    }
                },
                _options.PersistenceTimeout,
                "MongoDB History persistence deadline exceeded.",
                cancellationToken).ConfigureAwait(false);
            await DeleteFilesAsync(keys, cancellationToken).ConfigureAwait(false);
            deletedFiles.UnionWith(keys);
        }

        // Those of messages that are saved between the two, which the transaction below deletes with the rest.
        List<string> savedMeanwhile = [];
        long deleted = await WithDeadlineAsync(
            async token =>
            {
                await _indexCheck.RequireAsync(write: true, token).ConfigureAwait(false);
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
                                if (_options.Attachments is not null)
                                {
                                    savedMeanwhile = (await FileKeysAsync(scope, transaction, transactionToken)
                                            .ConfigureAwait(false))
                                        .Where(key => !deletedFiles.Contains(key))
                                        .ToList();
                                }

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
                catch (MongoDBAgentFrameworkException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is MongoException or TimeoutException)
                {
                    throw DriverFailure.Persistence(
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
        await DeleteFilesAsync(savedMeanwhile, cancellationToken).ConfigureAwait(false);
        return deleted;
    }

    // A clear deletes messages in batches of this size outside a transaction; one transaction holding a very large
    // session exceeds the server's transaction limits (the oldest-pinned-ID error, transactionLifetimeLimitSeconds).
    internal const int ClearBatchSize = 10_000;

    /// <summary>
    /// Deletes the session's messages, oldest first, in bounded batches while more than one batch remains, so the
    /// transaction that follows (counter, remainder) stays small, and always has a message to delete with the counter:
    /// a session is found by its messages, so a counter left alone would keep its user's name for good. A save that commits meanwhile is removed by that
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
                    // One more than a batch, to see whether more remains than the transaction takes.
                    Limit = ClearBatchSize + 1,
                    Sort = Builders<BsonDocument>.Sort.Ascending("sequence"),
                    Projection = Builders<BsonDocument>.Projection.Include("_id"),
                },
                token).ConfigureAwait(false);
            // The _id values stay BsonValues: a foreign or corrupt document may have a non-string _id.
            BsonValue[] ids = (await cursor.ToListAsync(token).ConfigureAwait(false))
                .Select(static document => document["_id"])
                .ToArray();
            if (ids.Length <= ClearBatchSize)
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
                messages & Builders<BsonDocument>.Filter.In("_id", ids.Take(ClearBatchSize)),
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
                        // Messages and the counter of each session: whatever says when it expires.
                        PartialFilterExpression =
                            new BsonDocument("scope_discriminator", new BsonDocument("$type", "string")),
                    }));
        }

        if (_options.Attachments is not null)
        {
            models.Add(
                new CreateIndexModel<BsonDocument>(
                    Builders<BsonDocument>.IndexKeys.Ascending(AttachmentKeyField),
                    new CreateIndexOptions<BsonDocument>
                    {
                        Name = "history_attachment_key",
                        PartialFilterExpression =
                            new BsonDocument(AttachmentKeyField, new BsonDocument("$exists", true)),
                    }));
        }

        return models;
    }

    /// <summary>Explicitly provisions required regular and optional TTL indexes.</summary>
    public Task EnsureIndexesAsync(
        MongoDBIndexSetupOptions? options = null,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.History,
            MongoDBTelemetryOperation.EnsureIndex,
            mode: null,
            async () =>
            {
                await RegularIndexes.EnsureAsync(_collection, IndexDefinitions(), IndexFeature, cancellationToken)
                    .ConfigureAwait(false);
                if (_options.Attachments is { } store)
                {
                    await store.EnsureAsync(cancellationToken).ConfigureAwait(false);
                }

                _indexCheck.MarkPresent();
            },
            static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    /// <summary>Validates required regular indexes without mutating MongoDB.</summary>
    public Task ValidateIndexesAsync(CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.History,
            MongoDBTelemetryOperation.ValidateIndex,
            mode: null,
            async () =>
            {
                await RegularIndexes.ValidateAsync(_collection, IndexDefinitions(), IndexFeature, cancellationToken)
                    .ConfigureAwait(false);
                if (_options.Attachments is { } store)
                {
                    await store.ValidateAsync(cancellationToken).ConfigureAwait(false);
                }
            },
            static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    /// <summary>
    /// Deletes the files in <see cref="MongoDBChatHistoryProviderOptions.Attachments"/> that no message of this History
    /// collection refers to, and returns how many. Messages that expire leave their files behind, and so can a process
    /// that stops during a save, so an application that keeps files runs this from time to time.
    /// </summary>
    /// <remarks>
    /// It covers the whole collection, every application, agent, tenant and user. Files of other History collections that
    /// share the store are left alone. A copy of the collection (a restored backup, say) takes the original's files for
    /// its own, so do not run it from a copy against a store the original still uses. An upload that has not finished is
    /// left for a day, whatever <paramref name="olderThan"/> says. No deadline bounds the whole call.
    /// </remarks>
    /// <param name="olderThan">
    /// How long ago a file must have been stored, one day by default. A save stores its files before its messages, so
    /// use a short time only when nothing is saving.
    /// </param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="MongoDBConfigurationException">No <c>Attachments</c> is set.</exception>
    public Task<int> DeleteUnreferencedAttachmentsAsync(
        TimeSpan? olderThan = null,
        CancellationToken cancellationToken = default)
    {
        MongoDBAttachmentStore store = _options.Attachments ?? throw new MongoDBConfigurationException(
            "MongoDB History has no files to delete: MongoDBChatHistoryProviderOptions.Attachments is not set.");
        TimeSpan age = olderThan ?? TimeSpan.FromDays(1);
        if (age < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(olderThan), age, "The age cannot be negative.");
        }

        return MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.History,
            MongoDBTelemetryOperation.Delete,
            mode: null,
            () => DeleteUnreferencedInnerAsync(store, age, cancellationToken),
            static count => new MongoDBTelemetryResult(
                count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                count,
                CandidateBucket: null),
            cancellationToken);
    }

    private async Task<int> DeleteUnreferencedInnerAsync(
        MongoDBAttachmentStore store,
        TimeSpan age,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DateTimeOffset before = DateTimeOffset.UtcNow - age;
        try
        {
            await _indexCheck.RequireAsync(write: true, cancellationToken).ConfigureAwait(false);
            DateTimeOffset incompleteBefore = DateTimeOffset.UtcNow - IncompleteUploadAge;
            await store.DeleteIncompleteAsync(before < incompleteBefore ? before : incompleteBefore, cancellationToken)
                .ConfigureAwait(false);
            if (await ReadKeyPrefixAsync(cancellationToken).ConfigureAwait(false) is not { } prefix)
            {
                return 0;
            }

            int deleted = 0;
            var keys = new List<string>(KeyBatchSize);
            await foreach (string key in store.ListAsync(prefix, before, cancellationToken).ConfigureAwait(false))
            {
                keys.Add(key);
                if (keys.Count == KeyBatchSize)
                {
                    deleted += await DeleteUnreferencedAsync(store, keys, cancellationToken).ConfigureAwait(false);
                    keys.Clear();
                }
            }

            return deleted + await DeleteUnreferencedAsync(store, keys, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsAttachmentFailure(exception, cancellationToken))
        {
            throw DriverFailure.Persistence("MongoDB History could not delete unreferenced files.", exception);
        }
    }

    private async Task<int> DeleteUnreferencedAsync(
        MongoDBAttachmentStore store,
        IReadOnlyCollection<string> keys,
        CancellationToken cancellationToken)
    {
        if (keys.Count == 0)
        {
            return 0;
        }

        using IAsyncCursor<BsonDocument> cursor = await PrimaryReads.FindAsync(
            Builders<BsonDocument>.Filter.Eq("_kind", "message") &
                Builders<BsonDocument>.Filter.Exists(AttachmentKeyField) &
                Builders<BsonDocument>.Filter.In(AttachmentKeyField, keys),
            new FindOptions<BsonDocument, BsonDocument>
            {
                Collation = Collation.Simple,
                Projection = Builders<BsonDocument>.Projection.Include(AttachmentKeyField),
            },
            cancellationToken).ConfigureAwait(false);
        var referenced = new HashSet<string>(
            (await cursor.ToListAsync(cancellationToken).ConfigureAwait(false)).SelectMany(Keys),
            StringComparer.Ordinal);
        int deleted = 0;
        foreach (string key in keys.Where(key => !referenced.Contains(key)))
        {
            await store.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
            deleted++;
        }

        return deleted;
    }

    // Held by the collection, not made from its name: a renamed collection keeps its files, and a new one of the old name,
    // or one of the same name elsewhere, leaves them alone. The scope fields are those of no session; they are there for a
    // sharded collection, which targets an upsert by its shard key.
    private static FilterDefinition<BsonDocument> PrefixFilter =>
        new BsonDocumentFilterDefinition<BsonDocument>(
            new BsonDocument { { "_id", PrefixId }, { "scope_discriminator", PrefixId }, { "session_id", string.Empty } });

    private async Task<string?> ReadKeyPrefixAsync(CancellationToken cancellationToken)
    {
        using IAsyncCursor<BsonDocument> cursor = await PrimaryReads.FindAsync(
            PrefixFilter, new FindOptions<BsonDocument, BsonDocument> { Limit = 1 }, cancellationToken)
            .ConfigureAwait(false);
        BsonDocument? named = (await cursor.ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        return named is null ? null : named["prefix"].AsString + "/";
    }

    private async Task<string> CreateKeyPrefixAsync(CancellationToken cancellationToken)
    {
        UpdateDefinition<BsonDocument> update = Builders<BsonDocument>.Update
            .SetOnInsert("_kind", "attachment_prefix")
            .SetOnInsert("schema_version", SchemaVersion)
            .SetOnInsert("prefix", Guid.NewGuid().ToString("N"));
        IMongoCollection<BsonDocument> majority = _collection.WithWriteConcern(WriteConcern.WMajority);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                BsonDocument named = await majority.FindOneAndUpdateAsync(
                    PrefixFilter,
                    update,
                    new FindOneAndUpdateOptions<BsonDocument, BsonDocument>
                    {
                        IsUpsert = true,
                        ReturnDocument = ReturnDocument.After,
                    },
                    cancellationToken).ConfigureAwait(false);
                return named["prefix"].AsString + "/";
            }
            catch (MongoException exception) when (attempt < 2 && IsDuplicateKey(exception))
            {
                // Another save made it first.
            }
        }
    }

    private static IEnumerable<string> Keys(BsonDocument message) =>
        message.TryGetValue(AttachmentsField, out BsonValue files) && files is BsonArray array
            ? array.OfType<BsonDocument>()
                .Select(static file => file.GetValue("key", BsonNull.Value))
                .OfType<BsonString>()
                .Select(static key => key.Value)
            : [];

    // A store of the application's own can fail with anything, a cancellation of its own among it (an HTTP timeout).
    private static bool IsAttachmentFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is not MongoDBAgentFrameworkException &&
        !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested);

    /// <summary>The keys of the files of the session's messages.</summary>
    private async Task<List<string>> FileKeysAsync(
        BsonDocument scope, IClientSessionHandle? session, CancellationToken cancellationToken)
    {
        FilterDefinition<BsonDocument> filter = ScopeFilter(scope) &
            Builders<BsonDocument>.Filter.Eq("_kind", "message") &
            Builders<BsonDocument>.Filter.Exists(AttachmentKeyField);
        var options = new FindOptions<BsonDocument, BsonDocument>
        {
            Projection = Builders<BsonDocument>.Projection.Include(AttachmentKeyField),
        };
        using IAsyncCursor<BsonDocument> cursor = session is null
            ? await PrimaryReads.FindAsync(filter, options, cancellationToken).ConfigureAwait(false)
            : await _collection.FindAsync(session, filter, options, cancellationToken).ConfigureAwait(false);
        return (await cursor.ToListAsync(cancellationToken).ConfigureAwait(false)).SelectMany(Keys).ToList();
    }

    // Each with a deadline of its own: a session with many files in a slow store would otherwise never get to its end.
    private async Task DeleteFilesAsync(IEnumerable<string> keys, CancellationToken cancellationToken)
    {
        foreach (string key in keys)
        {
            await WithDeadlineAsync(
                async token =>
                {
                    try
                    {
                        await _options.Attachments!.DeleteAsync(key, token).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (IsAttachmentFailure(exception, token))
                    {
                        throw DriverFailure.Persistence(
                            "MongoDB History could not delete an attached file. Clear the session again; if it is " +
                            "empty, DeleteUnreferencedAttachmentsAsync removes what is left.",
                            exception);
                    }
                },
                _options.PersistenceTimeout,
                "MongoDB History persistence deadline exceeded.",
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<ChatMessage> ReadMessageAsync(BsonDocument document, CancellationToken cancellationToken)
    {
        if (!document.Contains(AttachmentsField))
        {
            return DeserializeMessage(document);
        }

        RequireVersion(document);
        MongoDBAttachmentStore store = _options.Attachments ?? throw new MongoDBConfigurationException(
            "A stored History message has files that are kept apart from it: set " +
            "MongoDBChatHistoryProviderOptions.Attachments to the store they were saved in.");
        var files = new Dictionary<string, AttachmentPayload.Restored>(StringComparer.Ordinal);
        if (document[AttachmentsField] is not BsonArray entries)
        {
            throw InvalidPayload();
        }

        foreach (BsonValue entry in entries)
        {
            if (entry is not BsonDocument file ||
                file.GetValue("path", BsonNull.Value) is not BsonString path ||
                file.GetValue("key", BsonNull.Value) is not BsonString key ||
                file.GetValue("media_type", BsonNull.Value) is not BsonString mediaType)
            {
                throw InvalidPayload();
            }

            byte[]? content = await ReadFileAsync(store, key.Value, cancellationToken).ConfigureAwait(false);
            if (content is null)
            {
                _logger.LogWarning(
                    "MongoDB History put a note in place of an attached file that is no longer in the attachment store.");
            }

            files[path.Value] = new AttachmentPayload.Restored(mediaType.Value, content);
        }

        return DeserializeMessage(document, json => AttachmentPayload.PutBack(json, files));
    }

    private static async Task<byte[]?> ReadFileAsync(
        MongoDBAttachmentStore store, string key, CancellationToken cancellationToken)
    {
        try
        {
            using Stream? stream = await store.OpenReadAsync(key, cancellationToken).ConfigureAwait(false);
            if (stream is null)
            {
                return null;
            }

            using var content = new MemoryStream();
            await stream.CopyToAsync(content, 81920, cancellationToken).ConfigureAwait(false);
            return content.ToArray();
        }
        catch (Exception exception) when (IsAttachmentFailure(exception, cancellationToken))
        {
            throw DriverFailure.Retrieval("MongoDB History could not read an attached file.", exception);
        }
    }

    /// <summary>Loads the history a run sends to the model.</summary>
    /// <remarks>
    /// A tool call that waits for an approval the framework can no longer take, because the session that remembered it was
    /// not saved, is left out: replaying it would fail every later turn. <see cref="GetMessagesAsync"/> still returns it.
    /// </remarks>
    protected override async ValueTask<IEnumerable<ChatMessage>> ProvideChatHistoryAsync(
        InvokingContext context,
        CancellationToken cancellationToken)
    {
        if (_options.Attachments is null)
        {
            RefuseFilesTooLargeToKeep(context.RequestMessages);
        }

        IReadOnlyList<ChatMessage> history = await GetMessagesAsync(Identity(context.Session), cancellationToken)
            .ConfigureAwait(false);
        (IReadOnlyList<ChatMessage> sent, int leftOut) =
            UnansweredCalls.WithoutLost(context.Agent, context.Session!, history, context.RequestMessages);
        if (leftOut > 0)
        {
            _logger.LogInformation(
                "MongoDB History left out {Count} tool call(s) that can no longer be answered: the session does not remember them.",
                leftOut);
        }

        return sent;
    }

    // A run is saved after the model answered. A request that could not be saved then is refused now, before the call is
    // paid for. The files alone are counted, as base64, so nothing is refused that would have fitted.
    private void RefuseFilesTooLargeToKeep(IEnumerable<ChatMessage> requestMessages)
    {
        foreach (ChatMessage message in (_options.StorageInputRequestMessageFilter ?? ExternalMessagesOnly)(requestMessages))
        {
            long size = FileCharacters(message.Contents);
            if (size > BsonDocumentLimits.MaxDocumentBytes)
            {
                throw BsonDocumentLimits.Oversized(
                    "A message of this run",
                    size,
                    remedy: "The model was not called. " + AttachmentsRemedy);
            }
        }
    }

    // The length of the files in the contents, tool results among them, as base64.
    private static long FileCharacters(IEnumerable<AIContent> contents) =>
        contents.Sum(static content => content switch
        {
            DataContent data => (data.Data.Length + 2L) / 3 * 4,
            FunctionResultContent { Result: DataContent data } => (data.Data.Length + 2L) / 3 * 4,
            FunctionResultContent { Result: IEnumerable<AIContent> results } => FileCharacters(results),
            _ => 0L,
        });

    private const string AttachmentsRemedy =
        "Set MongoDBChatHistoryProviderOptions.Attachments to keep large files apart from their messages, or send less.";

    /// <inheritdoc />
    protected override async ValueTask StoreChatHistoryAsync(
        InvokedContext context,
        CancellationToken cancellationToken)
    {
        ChatMessage[] messages = UnansweredCalls.ToStore(
            context.Agent, context.Session!, context.RequestMessages.Concat(context.ResponseMessages ?? []));
        MongoDBSessionIdentity identity = Identity(context.Session);
        ChatMessage[] unstored = messages;
        List<string> resolving = UnansweredCalls.Resolving(context.Agent, context.Session!, messages);
        if (resolving.Count > 0)
        {
            // Another window, with the session as it was when the question was asked, may have answered first.
            IReadOnlyList<ChatMessage> history = await GetMessagesAsync(identity, cancellationToken).ConfigureAwait(false);
            unstored = UnansweredCalls.WithoutAnswered(messages, history, resolving);
        }

        await SaveMessagesAsync(identity, unstored, cancellationToken).ConfigureAwait(false);
        UnansweredCalls.Remember(context.Agent, context.Session!, messages);
    }

    private MongoDBSessionIdentity Identity(AgentSession? session) =>
        session.RequireMongoDBIdentity("History", _options.TrustStoredIdentity);

    private BsonDocument Scope(MongoDBSessionIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return UserScope(identity.UserId, identity.TenantId).Add("session_id", identity.SessionId);
    }

    /// <summary>What every session of one user of this application and agent has in common.</summary>
    private BsonDocument UserScope(string? userId, string? tenantId) =>
        new()
        {
            {
                "scope_discriminator",
                ScopeDiscriminator.Create(tenantId, _options.ApplicationId!, _options.AgentId!, userId)
            },
            { "tenant_id", tenantId is null ? BsonNull.Value : tenantId },
            { "application_id", _options.ApplicationId },
            { "agent_id", _options.AgentId },
            { "user_id", userId is null ? BsonNull.Value : userId },
        };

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
        DateTime now,
        CancellationToken cancellationToken)
    {
        // A pipeline, to decide the expiry from what the counter holds in the same round trip. The scope fields are not
        // set here: the upsert takes them from the filter's equalities, so no value of the application's is read as an
        // expression.
        BsonValue previous = new BsonDocument("$ifNull", new BsonArray { "$sequence", 0L });
        var set = new BsonDocument
        {
            { "_kind", "sequence" },
            { "schema_version", new BsonDocument("$ifNull", new BsonArray { "$schema_version", SchemaVersion }) },
            { "sequence", new BsonDocument("$add", new BsonArray { previous, (long)count }) },
        };
        BsonDocument[] stages;
        if (_options.Retention is { } retention)
        {
            // The counter expires with the last message. Not one that already numbered messages which never expire: those
            // would get their numbers again once it was gone.
            var keeps = new BsonDocument("$and", new BsonArray
            {
                new BsonDocument("$gt", new BsonArray { previous, 0L }),
                new BsonDocument("$eq", new BsonArray { new BsonDocument("$type", "$expires_at"), "missing" }),
            });
            set.Add("expires_at", new BsonDocument("$cond", new BsonArray
            {
                keeps,
                "$$REMOVE",
                new BsonDocument("$max", new BsonArray { "$expires_at", now + retention }),
            }));
            stages = [new BsonDocument("$set", set)];
        }
        else
        {
            // These messages never expire, so from now on the counter that numbers them must not either.
            stages = [new BsonDocument("$set", set), new BsonDocument("$unset", "expires_at")];
        }

        UpdateDefinition<BsonDocument> update = Builders<BsonDocument>.Update.Pipeline(stages);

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

        // Files are stored before the messages that name them, under keys that no other save has, so the ones whose
        // messages turn out not to be stored can be deleted. A commit that was sent may have happened: then they stay, for
        // DeleteUnreferencedAttachmentsAsync to remove if it did not.
        var uploaded = new List<string>();
        var commitSent = new StrongBox<bool>();
        IReadOnlyList<Candidate>? stored = null;
        try
        {
            await UploadAsync(pending, uploaded, cancellationToken).ConfigureAwait(false);
            stored = await InsertPendingAsync(scope, pending, commitSent, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (stored is not null || !commitSent.Value)
            {
                var kept = new HashSet<string>(
                    stored?.SelectMany(static candidate => candidate.Files.Select(static file => file.Key)) ?? [],
                    StringComparer.Ordinal);
                await DeleteUnusedAsync(uploaded.Where(key => !kept.Contains(key)).ToArray()).ConfigureAwait(false);
            }
        }
    }

    private async Task UploadAsync(
        IReadOnlyList<Candidate> candidates, List<string> uploaded, CancellationToken cancellationToken)
    {
        if (candidates.All(static candidate => candidate.Files.Count == 0))
        {
            return;
        }

        string prefix = await CreateKeyPrefixAsync(cancellationToken).ConfigureAwait(false);
        foreach (Candidate candidate in candidates)
        {
            candidate.UsePrefix(prefix);
        }

        foreach ((string key, AttachmentPayload.Attachment file) in candidates.SelectMany(static c => c.Files))
        {
            // Listed first: a call that fails may still have stored the file.
            uploaded.Add(key);
            try
            {
                await _options.Attachments!.SaveAsync(key, file.Content, file.MediaType, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (IsAttachmentFailure(exception, cancellationToken))
            {
                throw DriverFailure.Persistence(
                    "MongoDB History could not store an attached file; no message was written.", exception);
            }
        }
    }

    // With a deadline of its own: the save's may have passed, and its cancellation must not stop this.
    private async Task DeleteUnusedAsync(IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0)
        {
            return;
        }

        using CancellationTokenSource deadline =
            TimeProvider.CreateDeadlineSource(_options.PersistenceTimeout ?? TimeSpan.FromMinutes(1));
        try
        {
            foreach (string key in keys)
            {
                await _options.Attachments!.DeleteAsync(key, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            // Never in place of the failure that is being reported.
            _logger.LogWarning(
                "MongoDB History left {Count} file(s) of an unsaved message ({Reason}); " +
                "DeleteUnreferencedAttachmentsAsync removes them.",
                keys.Count,
                FailureReason.Describe(exception));
        }
    }

    /// <summary>Inserts the pending messages and returns those this call stored.</summary>
    private async Task<IReadOnlyList<Candidate>> InsertPendingAsync(
        BsonDocument scope,
        List<Candidate> pending,
        StrongBox<bool> commitSent,
        CancellationToken cancellationToken)
    {
        bool counterRepaired = false;
        while (pending.Count > 0)
        {
            MongoException? duplicate =
                await InsertAsync(scope, pending, commitSent, cancellationToken).ConfigureAwait(false);
            if (duplicate is null)
            {
                break;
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
                    throw DriverFailure.Persistence(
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

        return pending;
    }

    /// <summary>
    /// Inserts the candidates in one transaction, after the session's last message. Returns the duplicate key error when
    /// one is already stored or its sequence number is taken; then nothing was written and no sequence number was used.
    /// </summary>
    private async Task<MongoException?> InsertAsync(
        BsonDocument scope,
        IReadOnlyList<Candidate> candidates,
        StrongBox<bool> commitSent,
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
                        commitSent.Value = false;
                        stage = "counter";
                        DateTime now = DateTime.UtcNow;
                        long firstSequence = await AllocateSequenceAsync(
                            transaction, scope, documents.Length, now, token).ConfigureAwait(false);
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
                        commitSent.Value = true;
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
                throw BsonDocumentLimits.Oversized(
                    OversizedMessage,
                    size,
                    remedy: _options.Attachments is null ? AttachmentsRemedy : null);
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
        if (_options.Retention is { } retention)
        {
            update = update.SetOnInsert("expires_at", DateTime.UtcNow + retention);
        }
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
                "Agent Framework ChatMessage could not be serialized losslessly" +
                (UnserializablePart(message) is { } part
                    ? $": {part} cannot be written as JSON. Change or remove it."
                    : "."),
                exception);
        }
    }

    // The first part of a message that the serializer refuses, by name only: what it holds can be private.
    private static string? UnserializablePart(ChatMessage message)
    {
        static bool Writes(object? value, Type type)
        {
            try
            {
                JsonSerializer.SerializeToUtf8Bytes(value, type, AgentAbstractionsJsonUtilities.DefaultOptions);
                return true;
            }
            catch (Exception)
            {
                // Whatever a getter or a converter throws, this is the part that fails.
                return false;
            }
        }

        static string? Entry(IEnumerable<KeyValuePair<string, object?>>? entries, string name) =>
            entries?.Where(entry => !Writes(entry.Value, typeof(object)))
                .Select(entry => $"{name}[\"{entry.Key}\"]")
                .FirstOrDefault();

        if (Entry(message.AdditionalProperties, "additionalProperties") is { } own)
        {
            return own;
        }

        for (int index = 0; index < message.Contents.Count; index++)
        {
            AIContent content = message.Contents[index];
            string path = $"contents[{index}]";
            if (Entry(content.AdditionalProperties, $"{path}.additionalProperties") is { } property)
            {
                return property;
            }

            if (content is FunctionCallContent call && Entry(call.Arguments, $"{path}.arguments") is { } argument)
            {
                return argument;
            }

            if (content is FunctionResultContent result && !Writes(result.Result, typeof(object)))
            {
                return $"{path}.result";
            }

            if (!Writes(content, typeof(AIContent)))
            {
                return $"{path} ({content.GetType().Name})";
            }
        }

        return null;
    }

    private static int VersionOf(BsonDocument message) =>
        message.Contains(AttachmentsField) ? AttachmentSchemaVersion : SchemaVersion;

    private static void RequireVersion(BsonDocument document) =>
        StoredVersion.Require(
            document,
            VersionOf(document),
            "A stored History message",
            "Clear the session's history with ClearMessagesAsync, or use another collection.");

    private static MongoDBMappingException InvalidPayload() =>
        new("Stored History message payload is invalid; migration is required.");

    private static ChatMessage DeserializeMessage(BsonDocument document, Func<byte[], byte[]>? restore = null)
    {
        RequireVersion(document);

        if (!document.TryGetValue("message", out BsonValue payload) ||
            payload is not (BsonDocument or BsonString))
        {
            throw InvalidPayload();
        }

        try
        {
            byte[] json = JsonPayload.ReadUtf8Json(payload);
            return JsonSerializer.Deserialize<ChatMessage>(
                    restore is null ? json : restore(json),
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
        StoredVersion.IsSupported(existing, VersionOf(existing)) &&
        existing.GetValue("stable_message_id", BsonNull.Value) ==
            candidate.GetValue("stable_message_id", BsonNull.Value) &&
        existing.GetValue("message_id", BsonNull.Value) ==
            candidate.GetValue("message_id", BsonNull.Value) &&
        // With files taken out of either, what is left depends on the settings of the time. The stable id, which holds
        // the hash of the message as it was given, already says whether the content is the same.
        (existing.Contains(AttachmentsField) || candidate.Contains(AttachmentsField) ||
            JsonPayload.SameContent(existing.GetValue("message", BsonNull.Value), candidate["message"]));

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
    private sealed record Candidate(
        BsonDocument Document,
        JsonPayload Payload,
        bool HasMessageId,
        List<(string Key, AttachmentPayload.Attachment File)> Files)
    {
        public string Id => Document["_id"].AsString;

        /// <summary>Puts the prefix in front of each file's key, here and in the document.</summary>
        public void UsePrefix(string prefix)
        {
            for (int index = 0; index < Files.Count; index++)
            {
                Files[index] = (prefix + Files[index].Key, Files[index].File);
                Document[AttachmentsField][index]["key"] = Files[index].Key;
            }
        }
    }
}
