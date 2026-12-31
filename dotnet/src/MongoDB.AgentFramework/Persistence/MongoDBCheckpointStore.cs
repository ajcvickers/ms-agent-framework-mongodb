using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace MongoDB.AgentFramework;

/// <summary>
/// Persists immutable, versioned, authorized workflow checkpoints -- resumable execution state, pending
/// requests, executor state, and checkpoint lineage -- through the public
/// <see cref="Microsoft.Agents.AI.Workflows.Checkpointing.JsonCheckpointStore"/> contract.
/// </summary>
/// <remarks>
/// <para>
/// The framework's abstract <see cref="Microsoft.Agents.AI.Workflows.Checkpointing.JsonCheckpointStore"/> hooks
/// (<see cref="CreateCheckpointAsync"/>, <see cref="RetrieveCheckpointAsync"/>, <see cref="RetrieveIndexAsync"/>)
/// take no <see cref="CancellationToken"/> and give <see cref="CreateCheckpointAsync"/> no way to supply a checkpoint
/// identifier; the store always allocates one. Saves and reads are bounded by
/// <see cref="MongoDBCheckpointStoreOptions.PersistenceTimeout"/> and
/// <see cref="MongoDBCheckpointStoreOptions.RetrievalTimeout"/> instead. <see cref="RetrieveIndexAsync"/> returns
/// checkpoints in ascending <c>sequence</c> order, so the latest checkpoint is the index's last element.
/// <see cref="DeleteCheckpointsAsync"/> removes a session's checkpoints, which the framework's contract cannot.
/// </para>
/// <para>
/// Every stored checkpoint has a <c>schema_version</c>. One of another version is not read, but it can be deleted.
/// </para>
/// </remarks>
public sealed class MongoDBCheckpointStore : JsonCheckpointStore, IMongoDBIndexSetup, IKeepsAttachments
{
    /// <summary>The stored MongoDB envelope schema version.</summary>
    internal const int SchemaVersion = 3;

    /// <summary>The version of a checkpoint whose files are kept apart: a reader that does not know of them cannot read it.</summary>
    internal const int AttachmentSchemaVersion = 4;

    // How many checkpoints with files a delete takes at a time.
    private const int DeleteBatchSize = 100;

    // The document that says what the keys of this collection's files start with. Its scope is that of no workflow.
    private static readonly BsonDocument AttachmentPrefix = new()
    {
        { "_id", "checkpoint-attachment-prefix" },
        { "tenant_id", BsonNull.Value },
        { "workflow_id", "checkpoint-attachment-prefix" },
        { "session_id", string.Empty },
    };

    /// <summary>
    /// Test-only seam for the clock that bounds operation deadlines; defaults to <see cref="TimeProvider.System"/>
    /// and is never part of the public construction surface.
    /// </summary>
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    private const string CheckpointDocType = "checkpoint";
    private const string SequenceCounterDocType = "sequence";

    /// <summary>Bounds each query <see cref="RetrieveIndexAsync"/> issues for a session's index.</summary>
    private const int RetrieveIndexPageSize = 1_000;

    /// <summary>
    /// Partial filter shared by both regular lookup indexes: scopes each to checkpoint documents only, so
    /// neither index ever includes the sequence counter documents that intentionally share this
    /// collection.
    /// </summary>
    private static readonly BsonDocument CheckpointOnlyPartialFilter = new("_kind", CheckpointDocType);

    /// <summary>
    /// Partial filter for the TTL index: both checkpoint-document isolation (never a sequence counter, which
    /// has no <c>expires_at</c> field) AND an actual BSON date <c>expires_at</c> (never a checkpoint that was
    /// written with no expiration, whose <c>expires_at</c> is <see cref="BsonNull"/>) must hold together.
    /// </summary>
    private static readonly BsonDocument CheckpointExpirationTtlPartialFilter = new()
    {
        { "_kind", CheckpointDocType },
        { "expires_at", new BsonDocument("$type", "date") },
    };

    // Of the index that finds a user's checkpoints and counters: a store without users has nothing in it.
    private static readonly BsonDocument UsersOnlyPartialFilter = new("user_id", new BsonDocument("$type", "string"));

    private readonly IMongoCollection<BsonDocument> _collection;
    private readonly FirstUseIndexCheck _indexCheck = FirstUseIndexCheck.None;
    private readonly MongoDBCheckpointStoreOptions _options;
    private readonly AttachmentFiles _files;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<MongoDBCheckpointStore> _logger;

    // Set for a view that ForUser made. The store itself belongs to no user.
    private readonly string? _userId;

    /// <summary>Creates the store. The caller keeps the database: nothing here is disposed.</summary>
    public MongoDBCheckpointStore(
        IMongoDatabase database,
        MongoDBCheckpointStoreOptions options,
        ILoggerFactory? loggerFactory = null)
        : this(
            OptionChecks.GetCollection(
                database, (options ?? throw new ArgumentNullException(nameof(options))).CollectionName),
            options,
            clock: null,
            loggerFactory?.CreateLogger<MongoDBCheckpointStore>())
    {
        _indexCheck = new FirstUseIndexCheck(_collection, () => IndexDefinitions, IndexFeature);
    }

    /// <summary>
    /// For tests, which wrap the collection and set the clock. It ignores
    /// <see cref="MongoDBCheckpointStoreOptions.CollectionName"/>.
    /// </summary>
    internal MongoDBCheckpointStore(
        IMongoCollection<BsonDocument> collection,
        MongoDBCheckpointStoreOptions options,
        Func<DateTimeOffset>? clock = null,
        ILogger<MongoDBCheckpointStore>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Copy();
        _collection = collection ?? throw new ArgumentNullException(nameof(collection));
        _clock = clock ?? (static () => DateTimeOffset.UtcNow);
        _logger = logger ?? NullLogger<MongoDBCheckpointStore>.Instance;
        _files = CreateFiles();
    }

    /// <summary>
    /// Returns this store as one user sees it, to give to the <see cref="CheckpointManager"/> of that user's runs:
    /// <c>CheckpointManager.CreateJson(store.ForUser(userId))</c>. The view reads, writes and deletes only the checkpoints
    /// saved through a view of the same tenant and user; neither this store nor another user's view sees them. It shares the
    /// database, the workflow and every other option, and costs nothing to create for each run.
    /// </summary>
    /// <param name="userId">The authenticated caller's user. Trimmed.</param>
    /// <param name="tenantId">
    /// The user's tenant, or <see langword="null"/> for the tenant of this store's options. A store that has a tenant takes
    /// no other.
    /// </param>
    /// <exception cref="ArgumentException">
    /// A value is empty or only whitespace, or the tenant is not this store's.
    /// </exception>
    /// <exception cref="InvalidOperationException">This store is already one user's view.</exception>
    public MongoDBCheckpointStore ForUser(string userId, string? tenantId = null)
    {
        OptionChecks.RequireArgument(userId, nameof(userId));
        if (tenantId is not null)
        {
            OptionChecks.RequireArgument(tenantId, nameof(tenantId));
        }

        if (_userId is not null)
        {
            throw new InvalidOperationException(
                "This Workflow Checkpoint Store is already one user's view. Call ForUser on the store it came from.");
        }

        MongoDBCheckpointStoreOptions options = _options.Copy();
        if (tenantId is not null)
        {
            if (options.TenantId is not null && options.TenantId != tenantId.Trim())
            {
                throw new ArgumentException(
                    "The store belongs to another tenant than this one (see MongoDBCheckpointStoreOptions.TenantId).",
                    nameof(tenantId));
            }

            options.TenantId = tenantId.Trim();
        }

        return new MongoDBCheckpointStore(this, options, userId.Trim());
    }

    private MongoDBCheckpointStore(MongoDBCheckpointStore store, MongoDBCheckpointStoreOptions options, string userId)
    {
        _options = options;
        _userId = userId;
        _collection = store._collection;
        _indexCheck = store._indexCheck;
        _clock = store._clock;
        _logger = store._logger;
        TimeProvider = store.TimeProvider;
        _files = CreateFiles();
    }

    private AttachmentFiles CreateFiles() =>
        new(
            _collection,
            _options.Attachments,
            _options.MaxInlineAttachmentBytes,
            _options.PersistenceTimeout,
            new AttachmentFiles.Owner(
                "MongoDB Workflow Checkpoint Store",
                "checkpoint",
                nameof(MongoDBCheckpointStoreOptions),
                AttachmentPrefix,
                SchemaVersion),
            () => TimeProvider,
            _logger);

    bool IKeepsAttachments.KeepsAttachments => _files.IsOn;

    // ---------------------------------------------------------------------------------------------------
    // Required JsonCheckpointStore hooks (framework-facing; no CancellationToken parameter is available --
    // see class remarks).
    // ---------------------------------------------------------------------------------------------------

    /// <inheritdoc/>
    /// <remarks>
    /// Always allocates a fresh <see cref="CheckpointInfo.CheckpointId"/> (the base contract gives callers no
    /// way to request one), applies this store's configured <see cref="MongoDBCheckpointStoreOptions.Retention"/>
    /// if any (the base contract has no expiry parameter), and applies this store's configured
    /// <see cref="MongoDBCheckpointStoreOptions.PersistenceTimeout"/> even though the base contract gives no
    /// <see cref="CancellationToken"/> to observe an external one -- a hung write still fails with a stable
    /// <see cref="MongoDBUnavailableException"/> rather than blocking the caller indefinitely.
    /// </remarks>
    public override async ValueTask<CheckpointInfo> CreateCheckpointAsync(
        string sessionId,
        JsonElement value,
        CheckpointInfo? parent = null)
    {
        return await MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.CheckpointStore,
            MongoDBTelemetryOperation.Persist,
            mode: null,
            () => WithDeadlineAsync(
                token => SaveAsync(sessionId, value, parent?.CheckpointId, token),
                _options.PersistenceTimeout,
                "MongoDB Workflow Checkpoint Store persistence deadline exceeded.",
                CancellationToken.None),
            static _ => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, 1, CandidateBucket: null),
            CancellationToken.None).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="KeyNotFoundException">No checkpoint with <paramref name="key"/> exists in scope.</exception>
    public override async ValueTask<JsonElement> RetrieveCheckpointAsync(string sessionId, CheckpointInfo key)
    {
        ArgumentNullException.ThrowIfNull(key);
        JsonElement? payload = await MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.CheckpointStore,
            MongoDBTelemetryOperation.Load,
            mode: null,
            () => LoadAsync(sessionId, key.CheckpointId),
            static loaded => new MongoDBTelemetryResult(
                loaded is null ? MongoDBTelemetryOutcome.Empty : MongoDBTelemetryOutcome.Success,
                loaded is null ? 0 : 1,
                CandidateBucket: null),
            CancellationToken.None).ConfigureAwait(false);
        return payload ?? throw new KeyNotFoundException(
            "No checkpoint exists at the requested authorized identity. If it was saved, it has been deleted, or it " +
            "expired: Retention counts from when a checkpoint was saved.");
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Returns every matching checkpoint (the base contract is unbounded), in ascending, monotonic
    /// <c>sequence</c> order -- never timestamp order -- so framework callers such as
    /// <c>CheckpointManager.GetLatestCheckpointAsync</c> that rely on this ordering to find the head checkpoint
    /// observe correct results. Internally paged in bounded batches to avoid one unbounded query, but exactly
    /// one <see cref="MongoDBCheckpointStoreOptions.RetrievalTimeout"/> deadline governs the <em>entire</em>
    /// multi-page operation -- the deadline is established once, before the first page is fetched, and is never
    /// reset as later pages are fetched, so a slow or stalled page cannot silently grant the operation a fresh
    /// full timeout budget. A stable upper <c>sequence</c> bound is also captured once, from the scoped latest
    /// committed checkpoint at that instant, before the first page is fetched; every page is filtered to that
    /// snapshot bound (inclusive), so checkpoints committed by other writers <em>during</em> this enumeration
    /// are excluded rather than making the operation unbounded or returning an inconsistent, ever-growing
    /// result.
    /// </remarks>
    public override async ValueTask<IEnumerable<CheckpointInfo>> RetrieveIndexAsync(
        string sessionId,
        CheckpointInfo? withParent = null) =>
        await MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.CheckpointStore,
            MongoDBTelemetryOperation.List,
            mode: null,
            () => RetrieveIndexInnerAsync(sessionId, withParent),
            static results => new MongoDBTelemetryResult(
                results.Count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                results.Count,
                CandidateBucket: null),
            CancellationToken.None).ConfigureAwait(false);

    private async Task<IReadOnlyList<CheckpointInfo>> RetrieveIndexInnerAsync(
        string sessionId,
        CheckpointInfo? withParent)
    {
        BsonDocument scope = Scope(sessionId);
        return await WithDeadlineAsync(
            async token =>
            {
                await _indexCheck.RequireAsync(write: false, token).ConfigureAwait(false);
                try
                {
                    long? upperBound = await FindMaxSequenceAsync(scope, sessionId, token).ConfigureAwait(false);
                    var results = new List<CheckpointInfo>();
                    if (upperBound is null)
                    {
                        return (IReadOnlyList<CheckpointInfo>)results;
                    }

                    long? afterSequence = null;
                    bool hasMore;
                    do
                    {
                        (IReadOnlyList<BsonDocument> documents, hasMore) = await FindCheckpointPageAsync(
                            scope, sessionId, afterSequence, upperBound.Value, RetrieveIndexPageSize, token)
                            .ConfigureAwait(false);
                        foreach (BsonDocument document in documents)
                        {
                            ValidateSchemaVersion(document);
                            if (withParent is null || ParentOf(document) == withParent.CheckpointId)
                            {
                                results.Add(new CheckpointInfo(
                                    document["session_id"].AsString, document["checkpoint_id"].AsString));
                            }
                        }

                        if (documents.Count > 0)
                        {
                            afterSequence = documents[^1]["sequence"].ToInt64();
                        }
                    } while (hasMore);

                    return (IReadOnlyList<CheckpointInfo>)results;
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
                        "MongoDB Workflow Checkpoint Store list failed.",
                        exception);
                }
            },
            _options.RetrievalTimeout,
            "MongoDB Workflow Checkpoint Store retrieval deadline exceeded.",
            CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<JsonElement?> LoadAsync(string sessionId, string checkpointId)
    {
        BsonDocument scope = Scope(sessionId);
        OptionChecks.RequireArgument(checkpointId, nameof(checkpointId));
        return await WithDeadlineAsync(
            async token =>
            {
                await _indexCheck.RequireAsync(write: false, token).ConfigureAwait(false);
                try
                {
                    for (bool again = false; ; again = true)
                    {
                        BsonDocument? document = await FindOneAsync(
                            IdentityFilter(scope, sessionId, checkpointId), token, primary: again).ConfigureAwait(false);
                        if (document is null)
                        {
                            return (JsonElement?)null;
                        }

                        ValidateSchemaVersion(document);
                        if (!HasFiles(document))
                        {
                            return DeserializePayloadElement(document);
                        }

                        IReadOnlyDictionary<string, AttachmentPayload.Restored> files;
                        try
                        {
                            files = await _files.ReadAsync(document, token).ConfigureAwait(false);
                        }
                        catch (MongoDBRetrievalException) when (!again)
                        {
                            // As when a file is deleted while it is read: look whether the checkpoint is still there.
                            continue;
                        }

                        if (files.Values.All(static file => file.Content is not null))
                        {
                            return DeserializePayloadElement(
                                document, json => AttachmentPayload.PutBack(json, files));
                        }

                        // Deleting a checkpoint deletes its files first, so look whether it is still there.
                        if (again)
                        {
                            throw new MongoDBRetrievalException(
                                "A file of the checkpoint is no longer in the attachment store, so the workflow's state " +
                                "is not complete. Go on from another checkpoint.");
                        }
                    }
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
                        "MongoDB Workflow Checkpoint Store retrieval failed.",
                        exception);
                }
            },
            _options.RetrievalTimeout,
            "MongoDB Workflow Checkpoint Store retrieval deadline exceeded.",
            CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes every checkpoint of <paramref name="sessionId"/> in this store's tenant and workflow, of any schema
    /// version, and returns how many there were. A session with none is not an error. Checkpoints that a running
    /// workflow saves during or after the call can remain.
    /// </summary>
    /// <remarks>
    /// The session's sequence counter is kept, so that a checkpoint saved later is still numbered after the deleted
    /// ones.
    /// </remarks>
    public Task<long> DeleteCheckpointsAsync(string sessionId, CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.CheckpointStore,
            MongoDBTelemetryOperation.Delete,
            mode: null,
            () => DeleteCheckpointsInnerAsync(sessionId, cancellationToken),
            static deleted => new MongoDBTelemetryResult(
                deleted > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                (int)Math.Min(deleted, int.MaxValue),
                CandidateBucket: null),
            cancellationToken);

    /// <summary>
    /// Deletes every checkpoint of this view's user, in every session of the store's workflow, and returns how many there
    /// were. The sequence counters of those sessions go too, so nothing that names the user is left. Call it on a view
    /// that <see cref="ForUser"/> made, when the user's workflows are not running: checkpoints that a running one saves
    /// during the call can remain, numbered out of order. A store with another workflow id keeps its own.
    /// </summary>
    /// <exception cref="InvalidOperationException">This store is not one user's view.</exception>
    public Task<long> DeleteAllCheckpointsAsync(CancellationToken cancellationToken = default)
    {
        if (_userId is null)
        {
            throw new InvalidOperationException(
                "Only one user's view deletes all its checkpoints. Call ForUser first.");
        }

        return MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.CheckpointStore,
            MongoDBTelemetryOperation.Delete,
            mode: null,
            () => DeleteAllCheckpointsInnerAsync(cancellationToken),
            static deleted => new MongoDBTelemetryResult(
                deleted > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                (int)Math.Min(deleted, int.MaxValue),
                CandidateBucket: null),
            cancellationToken);
    }

    private async Task<long> DeleteAllCheckpointsInnerAsync(CancellationToken cancellationToken)
    {
        // The $type term lets the query use the index of users' documents, as in History's ScopeFilter.
        FilterDefinition<BsonDocument> user =
            ScopeFilter(IsolationScope()) & Builders<BsonDocument>.Filter.Type("user_id", BsonType.String);
        FilterDefinition<BsonDocument> checkpoints = user & Builders<BsonDocument>.Filter.Eq("_kind", CheckpointDocType);
        cancellationToken.ThrowIfCancellationRequested();
        (long deleted, FilterDefinition<BsonDocument> rest) =
            await DeleteWithFilesAsync(checkpoints, cancellationToken).ConfigureAwait(false);
        return deleted + await WithDeadlineAsync(
            async token =>
            {
                long others = await DeleteManyAsync(rest, token).ConfigureAwait(false);
                await DeleteManyAsync(
                    user & Builders<BsonDocument>.Filter.Eq("_kind", SequenceCounterDocType), token)
                    .ConfigureAwait(false);
                return others;
            },
            _options.PersistenceTimeout,
            "MongoDB Workflow Checkpoint Store persistence deadline exceeded.",
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes the checkpoints that have files, each file before the checkpoint that lists it: a delete that fails can then
    /// be run again. Returns how many there were, and the filter of those that are left to delete.
    /// </summary>
    private async Task<(long Deleted, FilterDefinition<BsonDocument> Others)> DeleteWithFilesAsync(
        FilterDefinition<BsonDocument> checkpoints, CancellationToken cancellationToken)
    {
        if (!_files.IsOn)
        {
            return (0, checkpoints);
        }

        FilterDefinition<BsonDocument> withFiles = checkpoints & AttachmentFiles.HasFiles();
        long deleted = 0;
        while (true)
        {
            List<BsonDocument> batch = await WithDeadlineAsync(
                token => FindFilesAsync(withFiles, token),
                _options.PersistenceTimeout,
                "MongoDB Workflow Checkpoint Store persistence deadline exceeded.",
                cancellationToken).ConfigureAwait(false);
            if (batch.Count == 0)
            {
                // One saved from now on stays, with its files, as one saved after the call does.
                return (deleted, checkpoints & AttachmentFiles.HasFiles(exist: false));
            }

            await _files.DeleteAsync(
                batch.SelectMany(AttachmentFiles.Keys), "Delete the checkpoints again.", cancellationToken)
                .ConfigureAwait(false);
            deleted += await WithDeadlineAsync(
                token => DeleteManyAsync(
                    withFiles & Builders<BsonDocument>.Filter.In("_id", batch.Select(static found => found["_id"])), token),
                _options.PersistenceTimeout,
                "MongoDB Workflow Checkpoint Store persistence deadline exceeded.",
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<List<BsonDocument>> FindFilesAsync(
        FilterDefinition<BsonDocument> filter, CancellationToken cancellationToken)
    {
        await _indexCheck.RequireAsync(write: true, cancellationToken).ConfigureAwait(false);
        try
        {
            using IAsyncCursor<BsonDocument> cursor = await _collection.WithReadPreference(ReadPreference.Primary).FindAsync(
                filter,
                new FindOptions<BsonDocument, BsonDocument>
                {
                    Collation = Collation.Simple,
                    Limit = DeleteBatchSize,
                    Projection = AttachmentFiles.KeysOnly,
                },
                cancellationToken).ConfigureAwait(false);
            return await cursor.ToListAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw DriverFailure.Persistence("MongoDB Workflow Checkpoint Store delete failed.", exception);
        }
    }

    private async Task<long> DeleteManyAsync(FilterDefinition<BsonDocument> filter, CancellationToken token)
    {
        await _indexCheck.RequireAsync(write: true, token).ConfigureAwait(false);
        try
        {
            // The collection's own collation could match another user of the same name in other capitals.
            DeleteResult result = await _collection
                .DeleteManyAsync(filter, new DeleteOptions { Collation = Collation.Simple }, token)
                .ConfigureAwait(false);
            if (!result.IsAcknowledged)
            {
                throw new MongoDBPersistenceException(
                    "MongoDB Workflow Checkpoint Store delete was not acknowledged.");
            }

            return result.DeletedCount;
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw DriverFailure.Persistence("MongoDB Workflow Checkpoint Store delete failed.", exception);
        }
    }

    private async Task<long> DeleteCheckpointsInnerAsync(string sessionId, CancellationToken cancellationToken)
    {
        BsonDocument scope = Scope(sessionId);
        cancellationToken.ThrowIfCancellationRequested();
        (long deleted, FilterDefinition<BsonDocument> rest) =
            await DeleteWithFilesAsync(ScopeSessionFilter(scope, sessionId), cancellationToken).ConfigureAwait(false);
        return deleted + await WithDeadlineAsync(
            token => DeleteManyAsync(rest, token),
            _options.PersistenceTimeout,
            "MongoDB Workflow Checkpoint Store persistence deadline exceeded.",
            cancellationToken).ConfigureAwait(false);
    }

    private const string IndexFeature = "Workflow Checkpoint Store";

    private CreateIndexModel<BsonDocument>[] IndexDefinitions =>
        _files.IsOn ? [.. BaseIndexDefinitions, AttachmentFiles.Index("checkpoint_attachment_key")] : BaseIndexDefinitions;

    // Not a static field: a partial filter below may be initialized after it.
    private static CreateIndexModel<BsonDocument>[] BaseIndexDefinitions =>
    [
        new(
            Builders<BsonDocument>.IndexKeys
                .Ascending("tenant_id")
                .Ascending("workflow_id")
                .Ascending("session_id")
                .Ascending("checkpoint_id"),
            new CreateIndexOptions<BsonDocument>
            {
                Name = "checkpoint_identity_lookup",
                Unique = true,
                PartialFilterExpression = CheckpointOnlyPartialFilter,
            }),
        new(
            Builders<BsonDocument>.IndexKeys
                .Ascending("tenant_id")
                .Ascending("workflow_id")
                .Ascending("session_id")
                .Ascending("sequence"),
            new CreateIndexOptions<BsonDocument>
            {
                Name = "checkpoint_sequence_lookup",
                PartialFilterExpression = CheckpointOnlyPartialFilter,
            }),
        new(
            Builders<BsonDocument>.IndexKeys
                .Ascending("tenant_id")
                .Ascending("workflow_id")
                .Ascending("user_id"),
            new CreateIndexOptions<BsonDocument>
            {
                Name = "checkpoint_user_lookup",
                PartialFilterExpression = UsersOnlyPartialFilter,
            }),
        new(
            Builders<BsonDocument>.IndexKeys.Ascending("expires_at"),
            new CreateIndexOptions<BsonDocument>
            {
                Name = "checkpoint_expiration_ttl",
                ExpireAfter = TimeSpan.Zero,
                PartialFilterExpression = CheckpointExpirationTtlPartialFilter,
            }),
    ];

    /// <summary>
    /// Explicitly provisions the required regular lookup indexes and the optional TTL index. Never called
    /// implicitly during construction, saves, or retrieval.
    /// </summary>
    public Task EnsureIndexesAsync(
        MongoDBIndexSetupOptions? options = null,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.CheckpointStore,
            MongoDBTelemetryOperation.EnsureIndex,
            mode: null,
            async () =>
            {
                await RegularIndexes.EnsureAsync(_collection, IndexDefinitions, IndexFeature, cancellationToken)
                    .ConfigureAwait(false);
                await _files.EnsureStoreAsync(cancellationToken).ConfigureAwait(false);
                _indexCheck.MarkPresent();
            },
            static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    /// <summary>Validates the required regular and TTL indexes without mutating MongoDB.</summary>
    public Task ValidateIndexesAsync(CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.CheckpointStore,
            MongoDBTelemetryOperation.ValidateIndex,
            mode: null,
            async () =>
            {
                await RegularIndexes.ValidateAsync(_collection, IndexDefinitions, IndexFeature, cancellationToken)
                    .ConfigureAwait(false);
                await _files.ValidateStoreAsync(cancellationToken).ConfigureAwait(false);
            },
            static () => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    /// <summary>
    /// Deletes the files in <see cref="MongoDBCheckpointStoreOptions.Attachments"/> that no checkpoint of this collection
    /// refers to, and returns how many. Checkpoints that expire leave their files behind, and so can a process that stops
    /// during a save, so an application that keeps files runs this from time to time.
    /// </summary>
    /// <remarks>
    /// It covers the whole collection, every workflow, application, tenant and user. Files of other collections that share
    /// the store are left alone. A copy of the collection (a restored backup, say) takes the original's files for its own,
    /// so do not run it from a copy against a store the original still uses. An upload that has not finished is left for a
    /// day, whatever <paramref name="olderThan"/> says. No deadline bounds the whole call.
    /// </remarks>
    /// <param name="olderThan">
    /// How long ago a file must have been stored, one day by default. A save stores its files before its checkpoint, so
    /// use a short time only when nothing is saving.
    /// </param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="MongoDBConfigurationException">No <c>Attachments</c> is set.</exception>
    public Task<long> DeleteUnreferencedAttachmentsAsync(
        TimeSpan? olderThan = null,
        CancellationToken cancellationToken = default)
    {
        TimeSpan age = _files.RequireAge(olderThan);
        return MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.CheckpointStore,
            MongoDBTelemetryOperation.Delete,
            mode: null,
            async () =>
            {
                await _indexCheck.RequireAsync(write: true, cancellationToken).ConfigureAwait(false);
                return await _files.DeleteUnreferencedAsync(age, cancellationToken).ConfigureAwait(false);
            },
            static count => new MongoDBTelemetryResult(
                count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                (int)Math.Min(count, int.MaxValue),
                CandidateBucket: null),
            cancellationToken);
    }

    // ---------------------------------------------------------------------------------------------------
    // Shared internal core.
    // ---------------------------------------------------------------------------------------------------

    private async Task<CheckpointInfo> SaveAsync(
        string sessionId,
        JsonElement payload,
        string? parentCheckpointId,
        CancellationToken cancellationToken)
    {
        BsonDocument scope = Scope(sessionId);
        string checkpointId = Guid.NewGuid().ToString("N");
        (JsonPayload prepared, AttachmentFiles.Taken files) = SerializePayload(payload);
        await _indexCheck.RequireAsync(write: true, cancellationToken).ConfigureAwait(false);
        DateTimeOffset now = _clock();
        DateTimeOffset? expiresAt = DefaultExpiresAt(now);

        // R-049: a checkpoint is one document, which MongoDB limits to 16 MiB. It is measured exactly (the sequence the
        // transaction allocates is an Int64, as this placeholder is) before the transaction, so an oversized checkpoint
        // costs no server call. The failure is not retryable: the same bytes fail again.
        // A checkpoint that fits only as JSON text is stored as that.
        BsonDocument sized = BuildCheckpointDocument(
            scope, sessionId, checkpointId, parentCheckpointId, 1L, prepared.Stored, files, now, expiresAt);
        long size = prepared.Fit(sized, "checkpoint", []);
        if (size > BsonDocumentLimits.MaxDocumentBytes)
        {
            throw BsonDocumentLimits.Oversized(OversizedCheckpoint, size, remedy: _files.Remedy);
        }

        // Files are stored before the checkpoint that lists them, under keys that no other save has, so those of one that
        // is not stored can be deleted. A commit that was sent may have happened: then they stay, for
        // DeleteUnreferencedAttachmentsAsync to remove if it did not.
        var uploaded = new List<string>();
        var commitSent = new StrongBox<bool>();
        bool stored = false;
        try
        {
            await _files.UploadAsync([files], uploaded, cancellationToken).ConfigureAwait(false);
            CheckpointInfo saved = await InsertAsync(
                sequence => BuildCheckpointDocument(
                    scope, sessionId, checkpointId, parentCheckpointId, sequence, sized["checkpoint"], files, now, expiresAt),
                scope,
                sessionId,
                checkpointId,
                commitSent,
                cancellationToken).ConfigureAwait(false);
            stored = true;
            return saved;
        }
        finally
        {
            if (!stored && !commitSent.Value)
            {
                await _files.DeleteUnusedAsync(uploaded).ConfigureAwait(false);
            }
        }
    }

    private async Task<CheckpointInfo> InsertAsync(
        Func<long, BsonDocument> document,
        BsonDocument scope,
        string sessionId,
        string checkpointId,
        StrongBox<bool> commitSent,
        CancellationToken cancellationToken)
    {
        IClientSessionHandle? session = null;
        BsonDocument? inserting = null;
        try
        {
            session = await _collection.Database.Client.StartSessionAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            // Every option is pinned: a client default read concern of "available" or "linearizable" is rejected inside a
            // transaction (InvalidOptions, code 72).
            var transactionOptions = new TransactionOptions(
                readConcern: ReadConcern.Local,
                readPreference: ReadPreference.Primary,
                writeConcern: WriteConcern.WMajority);

            // Sequence allocation and the checkpoint insert commit atomically together inside one transaction,
            // so sequence genuinely reflects committed order under cross-process concurrency, not merely
            // allocation order. WithTransactionAsync's own retry loop (per official MongoDB driver guidance)
            // handles TransientTransactionError/UnknownTransactionCommitResult within this cancellation token.
            return await session.WithTransactionAsync(
                async (txnSession, token) =>
                {
                    try
                    {
                        // The driver runs this again when the answer to a commit allows it, though it may have been made.
                        if (commitSent.Value && await _collection
                            .Find(txnSession, IdentityFilter(scope, sessionId, checkpointId))
                            .AnyAsync(token).ConfigureAwait(false))
                        {
                            token.ThrowIfCancellationRequested();
                            return new CheckpointInfo(sessionId, checkpointId);
                        }

                        long sequence = await AllocateSequenceAsync(txnSession, scope, sessionId, token)
                            .ConfigureAwait(false);
                        BsonDocument candidate = document(sequence);
                        inserting = candidate;
                        await _collection.InsertOneAsync(txnSession, candidate, cancellationToken: token)
                            .ConfigureAwait(false);

                        // The driver commits with this token. A cancelled token makes its commit throw after marking
                        // the transaction committed without sending anything, so on a client that cannot kill
                        // sessions the transaction would stay open; stop here and abort instead (R-053).
                        token.ThrowIfCancellationRequested();
                        commitSent.Value = true;
                        return new CheckpointInfo(sessionId, checkpointId);
                    }
                    catch (Exception) when (token.IsCancellationRequested)
                    {
                        await MongoDBTransactionSupport.AbortWithOwnDeadlineAsync(txnSession).ConfigureAwait(false);
                        throw;
                    }
                },
                transactionOptions,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (MongoDBTransactionSupport.IsUnsupported(exception))
        {
            throw new MongoDBCapabilityException(
                "MongoDB Workflow Checkpoint Store requires a deployment that supports multi-document " +
                "transactions (a replica set or sharded cluster) so that monotonic sequence allocation and the " +
                "checkpoint write commit atomically. This deployment rejected the transaction as unsupported, " +
                "so no ordering guarantee could be honored; the checkpoint was not written. Deploy against a " +
                "replica set or sharded cluster, or mongos, to use this store.",
                exception);
        }
        catch (FormatException exception) when (
            inserting is not null &&
            BsonDocumentLimits.Measure(inserting) is var oversized && oversized > BsonDocumentLimits.MaxDocumentBytes)
        {
            // A backstop for the check above: the driver refused the document while it serialized the insert.
            // WithTransactionAsync has aborted the transaction, so nothing was written and no sequence value was used.
            // Any other FormatException is not a size failure and propagates unchanged.
            throw BsonDocumentLimits.Oversized(OversizedCheckpoint, oversized, exception);
        }
        catch (OperationCanceledException) when (session is not null)
        {
            MongoDBTransactionSupport.EndServerTransaction(session, _collection.Database.Client);
            throw;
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
            throw DriverFailure.Persistence(
                "MongoDB Workflow Checkpoint Store persistence failed.",
                exception);
        }
        finally
        {
            session?.Dispose();
        }
    }

    private async Task<long> AllocateSequenceAsync(
        IClientSessionHandle session,
        BsonDocument scope,
        string sessionId,
        CancellationToken cancellationToken)
    {
        string counterId = SequenceCounterDocumentId(scope, sessionId);
        // More than the _id, so a sharded collection can target the upsert: before MongoDB 7.1 it has to (as in History).
        FilterDefinition<BsonDocument> filter =
            Builders<BsonDocument>.Filter.Eq("_id", counterId) &
            Builders<BsonDocument>.Filter.Eq("tenant_id", scope["tenant_id"]) &
            Builders<BsonDocument>.Filter.Eq("workflow_id", scope["workflow_id"]) &
            Builders<BsonDocument>.Filter.Eq("session_id", sessionId);
        UpdateDefinition<BsonDocument> update = Builders<BsonDocument>.Update
            .Inc("sequence", 1L)
            .SetOnInsert("_kind", SequenceCounterDocType)
            .SetOnInsert("tenant_id", scope["tenant_id"])
            .SetOnInsert("workflow_id", scope["workflow_id"])
            .SetOnInsert("session_id", sessionId);
        if (scope["application_id"] is BsonString application)
        {
            update = update.SetOnInsert("application_id", application);
        }

        if (scope["user_id"] is BsonString user)
        {
            update = update.SetOnInsert("user_id", user);
        }

        BsonDocument result = await _collection.FindOneAndUpdateAsync(
            session,
            filter,
            update,
            new FindOneAndUpdateOptions<BsonDocument, BsonDocument>
            {
                IsUpsert = true,
                ReturnDocument = ReturnDocument.After,
            },
            cancellationToken).ConfigureAwait(false);
        return result["sequence"].ToInt64();
    }

    private const string OversizedCheckpoint = "The checkpoint";

    private static BsonDocument BuildCheckpointDocument(
        BsonDocument scope,
        string sessionId,
        string checkpointId,
        string? parentCheckpointId,
        long sequence,
        BsonValue storedPayload,
        AttachmentFiles.Taken files,
        DateTimeOffset now,
        DateTimeOffset? effectiveExpiresAt)
    {
        var document = new BsonDocument
        {
            { "_id", CheckpointDocumentId(scope, sessionId, checkpointId) },
            { "_kind", CheckpointDocType },
            { "schema_version", files.Any ? AttachmentSchemaVersion : SchemaVersion },
            { "tenant_id", scope["tenant_id"] },
            { "workflow_id", scope["workflow_id"] },
            { "session_id", sessionId },
            { "checkpoint_id", checkpointId },
            { "parent_checkpoint_id", parentCheckpointId is null ? BsonNull.Value : parentCheckpointId },
            { "sequence", sequence },
            { "created_at", now.UtcDateTime },
            {
                "expires_at",
                effectiveExpiresAt is { } expires ? (BsonValue)expires.UtcDateTime : BsonNull.Value
            },
            { "checkpoint", storedPayload },
        };
        if (scope["application_id"] is BsonString application)
        {
            document.Add("application_id", application);
        }

        if (scope["user_id"] is BsonString user)
        {
            document.Add("user_id", user);
        }

        if (files.Any)
        {
            document.Add(AttachmentFiles.Field, files.Entries);
        }

        return document;
    }

    private BsonDocument IsolationScope() =>
        new()
        {
            { "tenant_id", _options.TenantId is null ? BsonNull.Value : _options.TenantId },
            { "workflow_id", _options.WorkflowId },
            { "application_id", _options.ApplicationId is null ? BsonNull.Value : _options.ApplicationId },
            { "user_id", _userId is null ? BsonNull.Value : _userId },
        };

    private BsonDocument Scope(string sessionId)
    {
        // sessionId is opaque and must not be trimmed, mirroring MongoDBAgentSessionStore's session_id handling.
        OptionChecks.RequireArgument(sessionId, nameof(sessionId));
        BsonDocument dimensions = IsolationScope();
        return new BsonDocument
        {
            {
                "scope_discriminator",
                CanonicalScopeDiscriminator(_options.TenantId, _options.ApplicationId, _options.WorkflowId!, _userId)
            },
            { "tenant_id", dimensions["tenant_id"] },
            { "workflow_id", dimensions["workflow_id"] },
            { "application_id", dimensions["application_id"] },
            { "user_id", dimensions["user_id"] },
        };
    }

    private static FilterDefinition<BsonDocument> ScopeFilter(BsonDocument scope) =>
        Builders<BsonDocument>.Filter.Eq("tenant_id", scope["tenant_id"]) &
        Builders<BsonDocument>.Filter.Eq("workflow_id", scope["workflow_id"]) &
        // Equality with null matches a missing field: a document without an application or a user has none.
        Builders<BsonDocument>.Filter.Eq("application_id", scope["application_id"]) &
        Builders<BsonDocument>.Filter.Eq("user_id", scope["user_id"]);

    private static FilterDefinition<BsonDocument> ScopeSessionFilter(BsonDocument scope, string sessionId) =>
        ScopeFilter(scope) &
        Builders<BsonDocument>.Filter.Eq("session_id", sessionId) &
        Builders<BsonDocument>.Filter.Eq("_kind", CheckpointDocType);

    private static FilterDefinition<BsonDocument> IdentityFilter(BsonDocument scope, string sessionId, string checkpointId) =>
        Builders<BsonDocument>.Filter.Eq("_id", CheckpointDocumentId(scope, sessionId, checkpointId)) &
        ScopeFilter(scope) &
        Builders<BsonDocument>.Filter.Eq("session_id", sessionId) &
        Builders<BsonDocument>.Filter.Eq("checkpoint_id", checkpointId) &
        Builders<BsonDocument>.Filter.Eq("_kind", CheckpointDocType);

    private DateTimeOffset? DefaultExpiresAt(DateTimeOffset now) =>
        _options.Retention is { } retention ? now + retention : null;

    /// <summary>
    /// Returns the greatest committed <c>sequence</c> in scope, or <see langword="null"/> if no checkpoint
    /// exists. Reads only the raw <c>sequence</c> field (the find projects everything else out) -- it does not validate <c>schema_version</c>, since it exists purely to capture a snapshot upper bound for
    /// <see cref="RetrieveIndexAsync"/>'s enumeration, not to surface that document's content.
    /// </summary>
    private async Task<long?> FindMaxSequenceAsync(
        BsonDocument scope,
        string sessionId,
        CancellationToken cancellationToken)
    {
        var findOptions = new FindOptions<BsonDocument, BsonDocument>
        {
            Collation = Collation.Simple,
            Sort = Builders<BsonDocument>.Sort.Descending("sequence"),
            Limit = 1,
            Projection = Builders<BsonDocument>.Projection.Include("sequence").Exclude("_id"),
        };
        using IAsyncCursor<BsonDocument> cursor = await _collection.FindAsync(
            ScopeSessionFilter(scope, sessionId),
            findOptions,
            cancellationToken).ConfigureAwait(false);
        BsonDocument? document = await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false)
            ? cursor.Current.FirstOrDefault()
            : null;
        return document?["sequence"].ToInt64();
    }

    /// <summary>
    /// Fetches one page of a session's checkpoints in ascending <c>sequence</c> order, up to the upper bound captured
    /// before paging began, so later pages never observe checkpoints committed after it. The payload is projected out.
    /// </summary>
    private async Task<(IReadOnlyList<BsonDocument> Documents, bool HasMore)> FindCheckpointPageAsync(
        BsonDocument scope,
        string sessionId,
        long? afterSequenceExclusive,
        long maxSequenceInclusive,
        int limit,
        CancellationToken cancellationToken)
    {
        FilterDefinition<BsonDocument> filter = ScopeSessionFilter(scope, sessionId);
        if (afterSequenceExclusive is { } after)
        {
            filter &= Builders<BsonDocument>.Filter.Gt("sequence", after);
        }

        filter &= Builders<BsonDocument>.Filter.Lte("sequence", maxSequenceInclusive);

        var findOptions = new FindOptions<BsonDocument, BsonDocument>
        {
            Collation = Collation.Simple,
            Sort = Builders<BsonDocument>.Sort.Ascending("sequence"),
            Limit = limit + 1,
            // An index needs no payload, so no page of full checkpoints is downloaded to return ids (R-033). An
            // inclusion list, so a field added to the document later is not downloaded until a caller asks for it.
            Projection = Builders<BsonDocument>.Projection
                .Include("session_id")
                .Include("checkpoint_id")
                .Include("parent_checkpoint_id")
                .Include("sequence")
                .Include("schema_version")
                .Exclude("_id"),
        };
        using IAsyncCursor<BsonDocument> cursor = await _collection.FindAsync(filter, findOptions, cancellationToken)
            .ConfigureAwait(false);
        var documents = new List<BsonDocument>();
        while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            documents.AddRange(cursor.Current);
        }

        bool hasMore = documents.Count > limit;
        if (hasMore)
        {
            documents.RemoveAt(documents.Count - 1);
        }

        return (documents, hasMore);
    }

    private async Task<BsonDocument?> FindOneAsync(
        FilterDefinition<BsonDocument> filter,
        CancellationToken cancellationToken,
        bool primary = false)
    {
        IMongoCollection<BsonDocument> collection =
            primary ? _collection.WithReadPreference(ReadPreference.Primary) : _collection;
        using IAsyncCursor<BsonDocument> cursor = await collection.FindAsync(
            filter,
            new FindOptions<BsonDocument, BsonDocument> { Limit = 1 },
            cancellationToken).ConfigureAwait(false);
        return await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false)
            ? cursor.Current.FirstOrDefault()
            : null;
    }

    private (JsonPayload Payload, AttachmentFiles.Taken Files) SerializePayload(JsonElement payload)
    {
        try
        {
            (byte[] json, AttachmentFiles.Taken files) = _files.TakeOut(Encoding.UTF8.GetBytes(payload.GetRawText()));
            return (JsonPayload.FromUtf8Json(json), files);
        }
        catch (Exception exception) when (exception is FormatException or JsonException or InvalidOperationException)
        {
            throw new MongoDBMappingException(
                "Workflow checkpoint payload could not be serialized losslessly.",
                exception);
        }
    }

    private static string? ParentOf(BsonDocument document) =>
        document.TryGetValue("parent_checkpoint_id", out BsonValue parent) && !parent.IsBsonNull
            ? parent.AsString
            : null;

    private static bool HasFiles(BsonDocument document) =>
        StoredVersion.IsSupported(document, AttachmentSchemaVersion);

    private static void ValidateSchemaVersion(BsonDocument document) =>
        StoredVersion.Require(
            document,
            HasFiles(document) ? AttachmentSchemaVersion : SchemaVersion,
            "The stored checkpoint",
            "Delete the session's checkpoints with DeleteCheckpointsAsync, or use another collection.");

    private static JsonElement DeserializePayloadElement(BsonDocument document, Func<byte[], byte[]>? restore = null)
    {
        if (!document.TryGetValue("checkpoint", out BsonValue payload) ||
            payload is not (BsonDocument or BsonString))
        {
            throw new MongoDBMappingException(
                "Stored Workflow Checkpoint Store payload is invalid. Follow the manual remediation in " +
                "docs/development/persistence/dotnet-checkpoint-store-migration.md before retrying.");
        }

        try
        {
            byte[] json = JsonPayload.ReadUtf8Json(payload);
            return JsonPayload.ReadElement(restore is null ? json : restore(json));
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            throw new MongoDBMappingException(
                "Stored Workflow Checkpoint Store payload is incompatible. Follow the manual remediation in " +
                "docs/development/persistence/dotnet-checkpoint-store-migration.md before retrying.",
                exception);
        }
    }

    private static string CheckpointDocumentId(BsonDocument scope, string sessionId, string checkpointId) =>
        StoredId.Create("checkpoint", scope["scope_discriminator"].AsString, sessionId, checkpointId);

    private static string SequenceCounterDocumentId(BsonDocument scope, string sessionId) =>
        StoredId.Create("sequence_counter", scope["scope_discriminator"].AsString, sessionId);

    private static void WriteOptionalLengthPrefixed(Stream stream, string? value)
    {
        if (value is null)
        {
            stream.WriteByte(0);
            return;
        }

        stream.WriteByte(1);
        StoredId.Write(stream, value);
    }

    private static string CanonicalScopeDiscriminator(string? tenantId, string? applicationId, string workflowId, string? userId)
    {
        using var stream = new MemoryStream();
        // A view and an application each have their own marker, so no user id gives a view the ids of the store's own
        // documents, and a store without an application keeps the ids it has always given.
        string marker = userId is null ? "workflow-scope" : "workflow-user-scope";
        StoredId.Write(stream, applicationId is null ? marker : "application-" + marker);
        WriteOptionalLengthPrefixed(stream, tenantId);
        StoredId.Write(stream, workflowId);
        if (applicationId is not null)
        {
            StoredId.Write(stream, applicationId);
        }

        if (userId is not null)
        {
            StoredId.Write(stream, userId);
        }

        return StoredId.Hash(stream.ToArray());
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
}
