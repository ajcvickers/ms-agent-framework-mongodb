using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Driver;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MongoDB.AgentFramework;

/// <summary>
/// Persists a complete, versioned, authorized <see cref="AgentSession"/> snapshot for stateless agent hosting.
/// </summary>
/// <remarks>
/// <para>
/// This is an Agent Framework <see cref="AgentSessionStore"/>, so the framework's web hosts can load and save their
/// sessions here. The methods of its own have what that contract does not: versions, an expiration for one session, and
/// listing. Both work on the same stored sessions. They take the <see cref="AIAgent"/> because only the agent can turn its
/// sessions into JSON and back.
/// </para>
/// <para>
/// One store serves every user of one agent: each call takes the caller's <see cref="MongoDBSessionIdentity"/>, or a host's
/// key that <see cref="MongoDBAgentSessionStoreOptions.MapSessionKey"/> turns into one, and a session it
/// returns has the identity set, so the MongoDB providers of an agent that runs with it know whose conversation it is.
/// Take the identity from the authenticated caller.
/// </para>
/// <para>
/// Every stored session has a <c>schema_version</c>. One of another version is not read, but it is listed and can be deleted, and
/// <see cref="SetAsync"/> without an expected version replaces it.
/// </para>
/// </remarks>
public sealed partial class MongoDBAgentSessionStore : IMongoDBIndexSetup, IKeepsAttachments
{
    /// <summary>The stored MongoDB envelope schema version.</summary>
    internal const int SchemaVersion = 2;

    /// <summary>The version of a session whose files are kept apart: a reader that does not know of them cannot read it.</summary>
    internal const int AttachmentSchemaVersion = 3;

    // Beside the files: the hash of the session as it was before they were taken out, to tell whether another is the same.
    private const string ContentHashField = "content_sha256";

    // The document that says what the keys of this collection's files start with. Its scope is that of no session.
    private static readonly BsonDocument AttachmentPrefix = new()
    {
        { "_id", "session-attachment-prefix" },
        { "scope_discriminator", "session-attachment-prefix" },
        { "session_id", string.Empty },
    };

    /// <summary>
    /// Test-only seam for the clock that bounds operation deadlines; defaults to <see cref="TimeProvider.System"/>
    /// and is never part of the public construction surface.
    /// </summary>
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    private readonly IMongoCollection<BsonDocument> _collection;
    private readonly FirstUseIndexCheck _indexCheck = FirstUseIndexCheck.None;
    private readonly MongoDBAgentSessionStoreOptions _options;
    private readonly AttachmentFiles _files;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<MongoDBAgentSessionStore> _logger;

    /// <summary>Creates the store. The caller keeps the database: nothing here is disposed.</summary>
    public MongoDBAgentSessionStore(
        IMongoDatabase database,
        MongoDBAgentSessionStoreOptions options,
        ILoggerFactory? loggerFactory = null)
        : this(
            OptionChecks.GetCollection(
                database, (options ?? throw new ArgumentNullException(nameof(options))).CollectionName),
            options,
            clock: null,
            loggerFactory?.CreateLogger<MongoDBAgentSessionStore>())
    {
        _indexCheck = new FirstUseIndexCheck(_collection, () => IndexDefinitions, IndexFeature);
    }

    /// <summary>
    /// For tests, which wrap the collection and set the clock. It ignores
    /// <see cref="MongoDBAgentSessionStoreOptions.CollectionName"/>.
    /// </summary>
    internal MongoDBAgentSessionStore(
        IMongoCollection<BsonDocument> collection,
        MongoDBAgentSessionStoreOptions options,
        Func<DateTimeOffset>? clock = null,
        ILogger<MongoDBAgentSessionStore>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Copy();
        _collection = collection ?? throw new ArgumentNullException(nameof(collection));
        _clock = clock ?? (static () => DateTimeOffset.UtcNow);
        _logger = logger ?? NullLogger<MongoDBAgentSessionStore>.Instance;
        _files = new AttachmentFiles(
            _collection,
            _options.Attachments,
            _options.MaxInlineAttachmentBytes,
            _options.PersistenceTimeout,
            new AttachmentFiles.Owner(
                "MongoDB Session Store", "session", nameof(MongoDBAgentSessionStoreOptions), AttachmentPrefix, SchemaVersion),
            () => TimeProvider,
            _logger);
    }

    bool IKeepsAttachments.KeepsAttachments => _files.IsOn;

    // Files are deleted once a write says that nothing refers to them. A write that a failover could undo would then bring
    // back a session without its files.
    private IMongoCollection<BsonDocument> Writes =>
        _files.IsOn ? _collection.WithWriteConcern(WriteConcern.WMajority) : _collection;

    /// <summary>
    /// Loads the authorized session snapshot, or <see langword="null"/> if absent or logically expired (its
    /// <c>expires_at</c> is not in the future), even when the TTL index has not yet deleted the document. A
    /// logically expired session is treated as absent by <see cref="CreateAsync"/> (which replaces it) and by
    /// <see cref="SetAsync"/> with an expected version (which does not find it). Expiry is judged by this
    /// process's clock, not the server's as the TTL index does.
    /// </summary>
    /// <remarks>
    /// The session gets exactly the given identity, its session id included. <see cref="GetSessionAsync"/> instead keeps the
    /// conversation id that a host's session started with, and with it the session's History. Do not load such a session
    /// here and save it again.
    /// </remarks>
    public Task<MongoDBAgentSessionRecord?> GetAsync(
        MongoDBSessionIdentity identity,
        AIAgent agent,
        JsonSerializerOptions? serializerOptions = null,
        CancellationToken cancellationToken = default) =>
        LoadAsync(identity, agent, serializerOptions, keepConversation: false, cancellationToken);

    // keepConversation: see ConversationOf.
    private Task<MongoDBAgentSessionRecord?> LoadAsync(
        MongoDBSessionIdentity identity,
        AIAgent agent,
        JsonSerializerOptions? serializerOptions,
        bool keepConversation,
        CancellationToken cancellationToken) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.SessionStore,
            MongoDBTelemetryOperation.Load,
            mode: null,
            () => LoadInnerAsync(identity, agent, serializerOptions, keepConversation, cancellationToken),
            static record => new MongoDBTelemetryResult(
                record is null ? MongoDBTelemetryOutcome.Empty : MongoDBTelemetryOutcome.Success,
                record is null ? 0 : 1,
                CandidateBucket: null),
            cancellationToken);

    private async Task<MongoDBAgentSessionRecord?> LoadInnerAsync(
        MongoDBSessionIdentity identity,
        AIAgent agent,
        JsonSerializerOptions? serializerOptions,
        bool keepConversation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(agent);
        BsonDocument scope = Scope(identity);
        cancellationToken.ThrowIfCancellationRequested();
        return await WithDeadlineAsync(
            async token =>
            {
                await _indexCheck.RequireAsync(write: false, token).ConfigureAwait(false);
                // The version whose files were not all there. A save deletes the files of the session it replaces, so that
                // version may only have been replaced since it was read.
                string? incomplete = null;
                while (true)
                {
                    BsonDocument? document;
                    try
                    {
                        document = await FindOneAsync(IdentityFilter(scope), token, primary: incomplete is not null)
                            .ConfigureAwait(false);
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
                            "MongoDB Session Store retrieval failed.",
                            exception);
                    }

                    if (document is null)
                    {
                        return null;
                    }

                    // An incompatible document is reported as such whether or not it has expired; only then is a
                    // compatible, logically expired one treated as absent.
                    ValidateSchemaVersion(document);
                    if (IsExpired(document, _clock()))
                    {
                        return null;
                    }

                    JsonElement payload;
                    if (HasFiles(document))
                    {
                        IReadOnlyDictionary<string, AttachmentPayload.Restored>? files = null;
                        try
                        {
                            files = await _files.ReadAsync(document, token).ConfigureAwait(false);
                        }
                        catch (MongoDBRetrievalException) when (Version(document) != incomplete)
                        {
                            // As when a file is deleted while it is read.
                        }

                        if (files is null ||
                            (files.Values.Any(static file => file.Content is null) && Version(document) != incomplete))
                        {
                            incomplete = Version(document);
                            continue;
                        }

                        _files.WarnOfNotes(files);
                        payload = DeserializePayloadElement(document, json => AttachmentPayload.PutBack(json, files));
                    }
                    else
                    {
                        payload = DeserializePayloadElement(document);
                    }

                    return await ToRecordAsync(
                        document, payload, identity, agent, serializerOptions, token, keepConversation)
                        .ConfigureAwait(false);
                }
            },
            _options.RetrievalTimeout,
            "MongoDB Session Store retrieval deadline exceeded.",
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Inserts a new authorized session snapshot. Fails if a session with the same identity already exists,
    /// unless the existing snapshot's content is identical to this call's (idempotent retry convergence).
    /// A logically expired session (its <c>expires_at</c> is not in the future) that the TTL index has not yet
    /// deleted counts as absent: it is replaced atomically (a compare-and-swap on the version read) by the new snapshot,
    /// whose version is the expired one's plus one, so a holder of the old version can never update or delete the
    /// new session. Expiry is judged by this process's clock, so a fast clock can replace a session another
    /// process still sees as live (the TTL index uses the server's clock).
    /// </summary>
    public Task<MongoDBAgentSessionRecord> CreateAsync(
        MongoDBSessionIdentity identity,
        AgentSession session,
        AIAgent agent,
        DateTimeOffset? expiresAt = null,
        JsonSerializerOptions? serializerOptions = null,
        CancellationToken cancellationToken = default) =>
        CreateTrackedAsync(
            identity, session, agent, NewSaveId(), expiresAt, serializerOptions, cancellationToken);

    /// <param name="identity">Whose session.</param>
    /// <param name="session">The session to store.</param>
    /// <param name="agent">The agent that owns the session.</param>
    /// <param name="saveId">The id of this save.</param>
    /// <param name="expiresAt">When the session expires.</param>
    /// <param name="serializerOptions">Options for the agent's serializer.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    private Task<MongoDBAgentSessionRecord> CreateTrackedAsync(
        MongoDBSessionIdentity identity,
        AgentSession session,
        AIAgent agent,
        string saveId,
        DateTimeOffset? expiresAt,
        JsonSerializerOptions? serializerOptions,
        CancellationToken cancellationToken) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.SessionStore,
            MongoDBTelemetryOperation.Persist,
            mode: null,
            () => CreateInnerAsync(
                identity, session, agent, saveId, expiresAt, serializerOptions, cancellationToken),
            static _ => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, 1, CandidateBucket: null),
            cancellationToken);

    private async Task<MongoDBAgentSessionRecord> CreateInnerAsync(
        MongoDBSessionIdentity identity,
        AgentSession session,
        AIAgent agent,
        string saveId,
        DateTimeOffset? expiresAt,
        JsonSerializerOptions? serializerOptions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(agent);
        BsonDocument scope = Scope(identity);
        cancellationToken.ThrowIfCancellationRequested();
        return await WithDeadlineAsync(
            async token =>
            {
                await _indexCheck.RequireAsync(write: true, token).ConfigureAwait(false);
                Snapshot snapshot = await SerializeAsync(agent, session, serializerOptions, token)
                    .ConfigureAwait(false);
                DateTimeOffset now = _clock();
                DateTimeOffset? effectiveExpiresAt = expiresAt ?? DefaultExpiresAt(now);
                bool expiryIsDefaultDerived = expiresAt is null && effectiveExpiresAt is not null;
                BsonDocument candidate = SessionDocument(scope, snapshot, saveId, now, effectiveExpiresAt);
                EnsureFits(candidate, snapshot);
                return await WithFilesAsync(
                    snapshot,
                    write => InsertAsync(
                        scope, candidate, snapshot, now, effectiveExpiresAt, expiryIsDefaultDerived, write, token),
                    stored => ToRecordAsync(
                        stored, PayloadOf(stored, snapshot), identity, agent, serializerOptions, token),
                    token).ConfigureAwait(false);
            },
            _options.PersistenceTimeout,
            "MongoDB Session Store persistence deadline exceeded.",
            cancellationToken).ConfigureAwait(false);
    }

    // Returns the session that is stored now: the candidate, or an existing one of the same content.
    private async Task<BsonDocument> InsertAsync(
        BsonDocument scope,
        BsonDocument candidate,
        Snapshot snapshot,
        DateTimeOffset now,
        DateTimeOffset? effectiveExpiresAt,
        bool expiryIsDefaultDerived,
        FileWrite write,
        CancellationToken cancellationToken)
    {
        try
        {
            write.MayBeStored = true;
            await Writes.InsertOneAsync(candidate, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (FormatException exception) when (
            BsonDocumentLimits.Measure(candidate) is var size && size > BsonDocumentLimits.MaxDocumentBytes)
        {
            // A backstop for EnsureFits: the driver refused the document while it serialized the insert, so
            // nothing was sent. Any other FormatException is not a size failure and propagates unchanged.
            write.MayBeStored = false;
            throw BsonDocumentLimits.Oversized(OversizedSnapshot, size, exception, _files.Remedy);
        }
        catch (MongoException exception) when (IsDuplicateKey(exception))
        {
            write.MayBeStored = false;

            // A logically expired document the TTL index has not yet deleted is absent. Replace it with one
            // compare-and-swap on the document read (its version, and still expired), writing the next version
            // so a stale holder of the old version can never match the new session. The TTL reaper may delete
            // it between the read and the swap, so an absent document retries the insert; the loop is bounded.
            BsonDocument? existing = null;
            bool settled = false;
            for (int attempt = 0; attempt < MaxReplaceAttempts && !settled; attempt++)
            {
                existing = await FindExistingForPersistAsync(scope, cancellationToken).ConfigureAwait(false);
                if (existing is null)
                {
                    if (await write.TryAsync(() => TryInsertAsync(candidate, cancellationToken)).ConfigureAwait(false))
                    {
                        return candidate;
                    }

                    continue;
                }

                if (HasCompatibleSchema(existing) && IsExpired(existing, now))
                {
                    BsonDocument replacement = candidate.DeepClone().AsBsonDocument;
                    replacement["version"] = existing["version"].ToInt64() + 1;
                    if (await write.TryAsync(() => ReplaceExpiredAsync(scope, replacement, existing, now, cancellationToken))
                        .ConfigureAwait(false))
                    {
                        write.Replaced = AttachmentFiles.Keys(existing);
                        return replacement;
                    }

                    // Replaced or removed by someone else first: judge what is there now.
                    continue;
                }

                settled = true;
            }

            if (!settled)
            {
                // Every attempt lost a race, so `existing` is stale or absent: judge a fresh read, never it.
                existing = await FindExistingForPersistAsync(scope, cancellationToken).ConfigureAwait(false);
                if (existing is null || (HasCompatibleSchema(existing) && IsExpired(existing, now)))
                {
                    throw new MongoDBConcurrencyException(
                        "Creating the session lost repeated races with concurrent writers or the TTL index " +
                        "at the same authorized identity. Retry the call.",
                        exception);
                }
            }

            if (existing is not null)
            {
                ValidateSchemaVersion(existing);
            }

            if (existing is not null &&
                ContentEquals(existing, snapshot, effectiveExpiresAt, expiryIsDefaultDerived, now))
            {
                // Converge on the persisted result unchanged: nothing is written, so the expiry it has stays.
                return existing;
            }

            throw new MongoDBConcurrencyException(
                "A session with the same authorized identity already exists with different content. " +
                "Use SetAsync with the current version to update it.",
                exception);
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
                "MongoDB Session Store persistence failed.",
                exception);
        }

        return candidate;
    }

    /// <summary>
    /// Replaces (or, when <paramref name="expectedVersion"/> is <see langword="null"/>, unconditionally creates
    /// or replaces) the authorized session snapshot. When <paramref name="expectedVersion"/> is supplied, the
    /// write is an atomic compare-and-swap: it succeeds only if the stored version still matches, and a retried
    /// call whose stored result already reflects this exact content converges rather than conflicting.
    /// A logically expired session counts as absent: with an expected version the call fails as if no session
    /// existed (it never revives the expired one); without one it rewrites whatever is stored, as before.
    /// </summary>
    public Task<MongoDBAgentSessionRecord> SetAsync(
        MongoDBSessionIdentity identity,
        AgentSession session,
        AIAgent agent,
        string? expectedVersion = null,
        DateTimeOffset? expiresAt = null,
        JsonSerializerOptions? serializerOptions = null,
        CancellationToken cancellationToken = default) =>
        SetTrackedAsync(
            identity, session, agent, NewSaveId(), expectedVersion, expectedSaves: null, expiresAt, serializerOptions,
            cancellationToken);

    // expectedSaves: like expectedVersion, but the stored session must come from one of these saves.
    private Task<MongoDBAgentSessionRecord> SetTrackedAsync(
        MongoDBSessionIdentity identity,
        AgentSession session,
        AIAgent agent,
        string saveId,
        string? expectedVersion,
        IReadOnlyList<BsonValue>? expectedSaves,
        DateTimeOffset? expiresAt,
        JsonSerializerOptions? serializerOptions,
        CancellationToken cancellationToken) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.SessionStore,
            MongoDBTelemetryOperation.Persist,
            mode: null,
            () => SetInnerAsync(
                identity, session, agent, saveId, expectedVersion, expectedSaves, expiresAt, serializerOptions,
                cancellationToken),
            static _ => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, 1, CandidateBucket: null),
            cancellationToken);

    private async Task<MongoDBAgentSessionRecord> SetInnerAsync(
        MongoDBSessionIdentity identity,
        AgentSession session,
        AIAgent agent,
        string saveId,
        string? expectedVersion,
        IReadOnlyList<BsonValue>? expectedSaves,
        DateTimeOffset? expiresAt,
        JsonSerializerOptions? serializerOptions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(agent);
        VersionToken? parsedExpectedVersion = ParseVersionOrNull(expectedVersion);
        BsonDocument scope = Scope(identity);
        cancellationToken.ThrowIfCancellationRequested();
        return await WithDeadlineAsync(
            async token =>
            {
                await _indexCheck.RequireAsync(write: true, token).ConfigureAwait(false);
                Snapshot snapshot = await SerializeAsync(agent, session, serializerOptions, token)
                    .ConfigureAwait(false);
                DateTimeOffset now = _clock();
                DateTimeOffset? effectiveExpiresAt = expiresAt ?? DefaultExpiresAt(now);
                bool expiryIsDefaultDerived = expiresAt is null && effectiveExpiresAt is not null;

                // The server limits an update by the document it results in, which has the fields and BSON types of a
                // created one: the stored created_at and version (an Int64 the update increments) in place of these.
                BsonDocument resulting = SessionDocument(scope, snapshot, saveId, now, effectiveExpiresAt);
                EnsureFits(resulting, snapshot);
                // Without an expected version, whatever is stored is replaced, also a session of another schema version.
                bool isUpsert = parsedExpectedVersion is null && expectedSaves is null;
                FilterDefinition<BsonDocument> filter = IdentityFilter(scope);
                if (!isUpsert)
                {
                    filter &= Builders<BsonDocument>.Filter.In("schema_version", SupportedVersions);
                }

                if (parsedExpectedVersion is { } expected)
                {
                    // A logically expired session is not found by a versioned update; it must not be revived. (An
                    // unconditional upsert keeps its in-place behaviour: it rewrites whatever is stored.)
                    filter &= VersionFilter(expected) & NotExpiredFilter(now);
                }

                if (expectedSaves is not null)
                {
                    filter &= Builders<BsonDocument>.Filter.In("save_id", expectedSaves) & NotExpiredFilter(now);
                }

                return await WithFilesAsync(
                    snapshot,
                    async write =>
                        await UpdateAsync(scope, filter, resulting, isUpsert, now, write, token).ConfigureAwait(false) ??
                        await FindSameAsync().ConfigureAwait(false),
                    stored => ToRecordAsync(
                        stored, PayloadOf(stored, snapshot), identity, agent, serializerOptions, token),
                    token).ConfigureAwait(false);

                // Nothing matched: what is there may be this very session, stored by an attempt whose reply was lost.
                async Task<BsonDocument> FindSameAsync()
                {
                    // Only reachable when a specific expected version or save was required and no document matched (either
                    // because none exists, because it differs, or because it has another schema version).
                    BsonDocument? existing = await FindExistingForPersistAsync(scope, token)
                        .ConfigureAwait(false);
                    if (existing is not null)
                    {
                        ValidateSchemaVersion(existing);
                    }

                    if (expectedSaves is not null)
                    {
                        // Someone else stored the session, but if it holds what this save would write, nothing is lost.
                        if (existing is not null &&
                            ContentEquals(existing, snapshot, effectiveExpiresAt, expiryIsDefaultDerived, now))
                        {
                            return existing;
                        }

                        throw new MongoDBConcurrencyException(
                            "The session was stored again, deleted or has expired since it was loaded. Load it again.");
                    }

                    if (existing is null || IsExpired(existing, now))
                    {
                        throw new MongoDBConcurrencyException(
                            "No session exists at the authorized identity for the expected version. " +
                            "Use CreateAsync, or SetAsync without an expected version, to create it.");
                    }

                    if (existing["version"].ToInt64() == parsedExpectedVersion!.Value.Number + 1 &&
                        ContentEquals(existing, snapshot, effectiveExpiresAt, expiryIsDefaultDerived, now))
                    {
                        // The exact write already succeeded on a prior, unacknowledged attempt: converge on the
                        // persisted result unchanged. Do not extend the expiry that write already committed.
                        return existing;
                    }

                    throw new MongoDBConcurrencyException(
                        $"Expected version '{expectedVersion}' does not match the stored version " +
                        $"'{Version(existing)}'. " +
                        "Reload the current session and retry.");
                }
            },
            _options.PersistenceTimeout,
            "MongoDB Session Store persistence deadline exceeded.",
            cancellationToken).ConfigureAwait(false);
    }

    // Returns the session as it is stored now, or null when the filter finds none to update.
    private async Task<BsonDocument?> UpdateAsync(
        BsonDocument scope,
        FilterDefinition<BsonDocument> filter,
        BsonDocument resulting,
        bool isUpsert,
        DateTimeOffset now,
        FileWrite write,
        CancellationToken cancellationToken)
    {
        UpdateDefinition<BsonDocument> update = Builders<BsonDocument>.Update
            .Set("schema_version", resulting["schema_version"])
            .Set("session", resulting["session"])
            .Set("save_id", resulting["save_id"])
            .Set("updated_at", now.UtcDateTime)
            .Set("expires_at", resulting["expires_at"])
            .Inc("version", 1L)
            .SetOnInsert("created_at", now.UtcDateTime)
            .SetOnInsert("session_id", scope["session_id"])
            .SetOnInsert("scope_discriminator", scope["scope_discriminator"])
            .SetOnInsert("tenant_id", scope["tenant_id"])
            .SetOnInsert("application_id", scope["application_id"])
            .SetOnInsert("agent_id", scope["agent_id"])
            .SetOnInsert("user_id", scope["user_id"]);
        foreach (string field in FileFields)
        {
            update = resulting.TryGetValue(field, out BsonValue value) ? update.Set(field, value) : update.Unset(field);
        }

        // With files, what comes back is the replaced session, without its content: its files go once it is replaced.
        var options = new FindOneAndUpdateOptions<BsonDocument, BsonDocument>
        {
            IsUpsert = isUpsert,
            ReturnDocument = ReturnDocument.After,
        };
        if (_files.IsOn)
        {
            options.ReturnDocument = ReturnDocument.Before;
            options.Projection = Builders<BsonDocument>.Projection.Exclude("session");
        }

        try
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    write.MayBeStored = true;
                    BsonDocument? found = await Writes.FindOneAndUpdateAsync(
                        filter,
                        update,
                        options,
                        cancellationToken).ConfigureAwait(false);
                    if (!_files.IsOn)
                    {
                        return found;
                    }

                    if (found is null)
                    {
                        write.MayBeStored = isUpsert;
                        return isUpsert ? resulting : null;
                    }

                    write.Replaced = AttachmentFiles.Keys(found);
                    var stored = new BsonDocument(resulting)
                    {
                        ["version"] = found.GetValue("version", 0L).ToInt64() + 1,
                        ["created_at"] = found.GetValue("created_at", resulting["created_at"]),
                    };
                    return stored;
                }
                catch (MongoException exception) when (
                    isUpsert && attempt < MaxReplaceAttempts && IsDuplicateKey(exception))
                {
                    write.MayBeStored = false;

                    // Another writer inserted the session first, and the server does not repeat an upsert whose
                    // filter has more than the _id. Now there is a session to update.
                }
            }
        }
        catch (MongoException exception) when (isUpsert && IsDuplicateKey(exception))
        {
            write.MayBeStored = false;
            throw new MongoDBConcurrencyException(
                "A concurrent write raced this unconditional upsert at the same authorized identity. " +
                "Reload the current session and retry.",
                exception);
        }
        catch (MongoCommandException exception) when (
            exception.Code == BsonObjectTooLarge &&
            BsonDocumentLimits.Measure(resulting) is var size && size > BsonDocumentLimits.MaxDocumentBytes)
        {
            // A backstop for EnsureFits. The driver doesn't refuse an update command for its size (so there is
            // no FormatException here); the server refuses the document it would result in, or a command over
            // 32 MiB + 64 KiB, and changes nothing. This re-measures the document EnsureFits already admitted,
            // so it fires only if JsonPayload.Fit and Measure disagree: it guards against measurement drift
            // and is otherwise unreachable. When the document this store writes fits, the refusal is about
            // something else (a stored field this store doesn't write, say) and stays a plain persistence
            // failure below; that guard is pinned by a test of a resulting document the server refuses.
            write.MayBeStored = false;
            throw BsonDocumentLimits.Oversized(OversizedSnapshot, size, exception, _files.Remedy);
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
                "MongoDB Session Store persistence failed.",
                exception);
        }
    }

    /// <summary>
    /// Deletes the authorized session snapshot. Returns <see langword="false"/> when no matching snapshot
    /// exists (an idempotent no-op), and throws <see cref="MongoDBConcurrencyException"/> when
    /// <paramref name="expectedVersion"/> is supplied but a differently versioned snapshot exists.
    /// </summary>
    public Task<bool> DeleteAsync(
        MongoDBSessionIdentity identity,
        string? expectedVersion = null,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.SessionStore,
            MongoDBTelemetryOperation.Delete,
            mode: null,
            () => DeleteInnerAsync(identity, expectedVersion, cancellationToken),
            static deleted => new MongoDBTelemetryResult(
                deleted ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                deleted ? 1 : 0,
                CandidateBucket: null),
            cancellationToken);

    private async Task<bool> DeleteInnerAsync(
        MongoDBSessionIdentity identity,
        string? expectedVersion,
        CancellationToken cancellationToken)
    {
        VersionToken? parsedExpectedVersion = ParseVersionOrNull(expectedVersion);
        BsonDocument scope = Scope(identity);
        cancellationToken.ThrowIfCancellationRequested();
        string[] files = [];
        bool deleted = await WithDeadlineAsync(
            async token =>
            {
                await _indexCheck.RequireAsync(write: true, token).ConfigureAwait(false);
                FilterDefinition<BsonDocument> filter = IdentityFilter(scope);
                if (parsedExpectedVersion is { } expected)
                {
                    filter &= VersionFilter(expected);
                }

                bool found;
                try
                {
                    if (_files.IsOn)
                    {
                        BsonDocument? removed = await Writes.FindOneAndDeleteAsync(
                            filter,
                            new FindOneAndDeleteOptions<BsonDocument, BsonDocument>
                            {
                                Projection = AttachmentFiles.KeysOnly,
                            },
                            token).ConfigureAwait(false);
                        found = removed is not null;
                        files = removed is null ? [] : [.. AttachmentFiles.Keys(removed)];
                    }
                    else
                    {
                        DeleteResult result = await _collection.DeleteOneAsync(filter, token)
                            .ConfigureAwait(false);
                        found = result.IsAcknowledged
                            ? result.DeletedCount > 0
                            : throw new MongoDBPersistenceException("MongoDB Session Store delete was not acknowledged.");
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
                    throw DriverFailure.Persistence(
                        "MongoDB Session Store persistence failed.",
                        exception);
                }

                if (found)
                {
                    return true;
                }

                if (parsedExpectedVersion is null)
                {
                    return false;
                }

                BsonDocument? existing = await FindExistingForPersistAsync(scope, token)
                    .ConfigureAwait(false);
                if (existing is not null)
                {
                    throw new MongoDBConcurrencyException(
                        $"Expected version '{expectedVersion}' does not match the stored version " +
                        $"'{Version(existing)}'. " +
                        "Reload the current session and retry the deletion.");
                }

                return false;
            },
            _options.PersistenceTimeout,
            "MongoDB Session Store persistence deadline exceeded.",
            cancellationToken).ConfigureAwait(false);

        // After the session: one that another version still holds must keep its files.
        await _files.DeleteAsync(
            files,
            "The session itself is deleted; DeleteUnreferencedAttachmentsAsync removes the files that are left.",
            cancellationToken).ConfigureAwait(false);
        return deleted;
    }

    /// <summary>
    /// Lists one user's sessions, the most recently saved first, without deserializing session content (no
    /// <see cref="AIAgent"/> is required).
    /// </summary>
    /// <remarks>
    /// A session saved while a caller pages through the list moves to the front of it, so the remaining pages may miss
    /// it. No session is returned twice unless it was saved again in between.
    /// </remarks>
    /// <param name="userId">
    /// The user whose sessions to list. <see langword="null"/> lists the sessions stored without a user, never everyone's.
    /// </param>
    /// <param name="tenantId">
    /// The user's tenant. <see langword="null"/> lists the sessions stored without a tenant, never every tenant's.
    /// </param>
    /// <param name="limit">The largest number of sessions to return, from 1 to 10000.</param>
    /// <param name="continuationToken">
    /// The <see cref="MongoDBAgentSessionPage.ContinuationToken"/> of the previous page. <see langword="null"/> or an
    /// empty string for the first.
    /// </param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public Task<MongoDBAgentSessionPage> ListAsync(
        string? userId,
        string? tenantId = null,
        int limit = 50,
        string? continuationToken = null,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.SessionStore,
            MongoDBTelemetryOperation.List,
            mode: null,
            () => ListInnerAsync(userId, tenantId, limit, continuationToken, cancellationToken),
            static page => new MongoDBTelemetryResult(
                page.Items.Count > 0 ? MongoDBTelemetryOutcome.Success : MongoDBTelemetryOutcome.Empty,
                page.Items.Count,
                CandidateBucket: null),
            cancellationToken);

    private async Task<MongoDBAgentSessionPage> ListInnerAsync(
        string? userId,
        string? tenantId,
        int limit,
        string? continuationToken,
        CancellationToken cancellationToken)
    {
        if (limit is < 1 or > 10_000)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "limit must be between 1 and 10000.");
        }

        BsonDocument owner = OwnerScope(
            MongoDBSessionIdentity.OptionalText(tenantId, nameof(tenantId)),
            MongoDBSessionIdentity.OptionalText(userId, nameof(userId)));
        FilterDefinition<BsonDocument>? afterPrevious =
            continuationToken is null or "" ? null : AfterFilter(continuationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return await WithDeadlineAsync(
            async token =>
            {
                await _indexCheck.RequireAsync(write: false, token).ConfigureAwait(false);
                try
                {
                    // The discriminator (a function of the four dimensions, stored by every create and set) is what
                    // session_recent { scope_discriminator, updated_at, session_id } is keyed on: without it the list
                    // scans the whole collection and sorts in memory. The four dimension equalities stay as a guard: they
                    // keep the filter self-evidently scoped, and protect against a document whose stored
                    // discriminator is not the canonical form.
                    FilterDefinition<BsonDocument> filter =
                        Builders<BsonDocument>.Filter.Eq("scope_discriminator", owner["scope_discriminator"]) &
                        ScopeFilter(owner) &
                        NotExpiredFilter(_clock());
                    if (afterPrevious is not null)
                    {
                        filter &= afterPrevious;
                    }

                    var findOptions = new FindOptions<BsonDocument, BsonDocument>
                    {
                        // Both descending, so the ascending index serves it read backwards. The id settles ties.
                        Sort = Builders<BsonDocument>.Sort.Descending("updated_at").Descending("session_id"),
                        Projection = Builders<BsonDocument>.Projection.Exclude("session").Exclude(AttachmentFiles.Field),
                        Limit = limit + 1,
                    };
                    using IAsyncCursor<BsonDocument> cursor = await _collection.FindAsync(
                        filter,
                        findOptions,
                        token).ConfigureAwait(false);
                    var documents = new List<BsonDocument>();
                    while (await cursor.MoveNextAsync(token).ConfigureAwait(false))
                    {
                        documents.AddRange(cursor.Current);
                    }

                    bool hasMore = documents.Count > limit;
                    if (hasMore)
                    {
                        documents.RemoveAt(documents.Count - 1);
                    }

                    return new MongoDBAgentSessionPage
                    {
                        Items = documents.Select(ToSummary).ToArray(),
                        ContinuationToken = hasMore ? CreateContinuationToken(documents[^1]) : null,
                    };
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
                        "MongoDB Session Store list failed.",
                        exception);
                }
            },
            _options.RetrievalTimeout,
            "MongoDB Session Store retrieval deadline exceeded.",
            cancellationToken).ConfigureAwait(false);
    }

    // Where a page ended: the last session's updated_at in milliseconds and its id. It says nothing about whose sessions
    // are listed, so a changed token can only start the caller's own list elsewhere.
    private static string CreateContinuationToken(BsonDocument last) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(
            last["updated_at"].AsBsonDateTime.MillisecondsSinceEpoch.ToString(CultureInfo.InvariantCulture) +
            ":" + last["session_id"].AsString));

    private static FilterDefinition<BsonDocument> AfterFilter(string continuationToken)
    {
        string position;
        try
        {
            position = StrictUtf8.GetString(Convert.FromBase64String(continuationToken));
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            throw InvalidContinuationToken(exception);
        }

        int separator = position.IndexOf(':');
        if (separator < 0 ||
            separator == position.Length - 1 ||
            !long.TryParse(
                position.Substring(0, separator),
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out long milliseconds))
        {
            throw InvalidContinuationToken();
        }

        var updatedAt = new BsonDateTime(milliseconds);
        string sessionId = position.Substring(separator + 1);
        // The first condition repeats what the second implies, as a range the index can start from.
        return Builders<BsonDocument>.Filter.Lte("updated_at", updatedAt) &
            (Builders<BsonDocument>.Filter.Lt("updated_at", updatedAt) |
             Builders<BsonDocument>.Filter.Lt("session_id", sessionId));
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static ArgumentException InvalidContinuationToken(Exception? innerException = null)
    {
        const string Message =
            "continuationToken is not one that ListAsync returned. Pass null to start from the first page.";
        return innerException is null
            ? new ArgumentException(Message, "continuationToken")
            : new ArgumentException(Message, "continuationToken", innerException);
    }

    private const string IndexFeature = "Session Store";

    private CreateIndexModel<BsonDocument>[] IndexDefinitions =>
        _files.IsOn ? [.. BaseIndexDefinitions, AttachmentFiles.Index("session_attachment_key")] : BaseIndexDefinitions;

    private static readonly CreateIndexModel<BsonDocument>[] BaseIndexDefinitions =
    [
        new(
            Builders<BsonDocument>.IndexKeys
                .Ascending("scope_discriminator")
                .Ascending("session_id"),
            new CreateIndexOptions<BsonDocument>
            {
                Name = "session_scope_lookup",
                Unique = true,
            }),
        new(
            Builders<BsonDocument>.IndexKeys
                .Ascending("scope_discriminator")
                .Ascending("updated_at")
                .Ascending("session_id"),
            new CreateIndexOptions<BsonDocument> { Name = "session_recent" }),
        new(
            Builders<BsonDocument>.IndexKeys.Ascending("expires_at"),
            new CreateIndexOptions<BsonDocument>
            {
                Name = "session_expiration_ttl",
                ExpireAfter = TimeSpan.Zero,
                PartialFilterExpression = new BsonDocument(
                    "expires_at",
                    new BsonDocument("$type", "date")),
            }),
    ];

    /// <summary>Explicitly provisions the lookup index, the listing index and the TTL index.</summary>
    public Task EnsureIndexesAsync(
        MongoDBIndexSetupOptions? options = null,
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.SessionStore,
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
            MongoDBTelemetryFeature.SessionStore,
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
    /// Deletes the files in <see cref="MongoDBAgentSessionStoreOptions.Attachments"/> that no session of this collection
    /// refers to, and returns how many. Sessions that expire leave their files behind, and so can a process that stops
    /// during a save, so an application that keeps files runs this from time to time.
    /// </summary>
    /// <remarks>
    /// It covers the whole collection, every application, agent, tenant and user. Files of other collections that share the
    /// store are left alone. A copy of the collection (a restored backup, say) takes the original's files for its own, so do
    /// not run it from a copy against a store the original still uses. An upload that has not finished is left for a day,
    /// whatever <paramref name="olderThan"/> says. No deadline bounds the whole call.
    /// </remarks>
    /// <param name="olderThan">
    /// How long ago a file must have been stored, one day by default. A save stores its files before its session, so use a
    /// short time only when nothing is saving.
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
            MongoDBTelemetryFeature.SessionStore,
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

    private BsonDocument OwnerScope(string? tenantId, string? userId) =>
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

    private BsonDocument Scope(MongoDBSessionIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return OwnerScope(identity.TenantId, identity.UserId).Add("session_id", identity.SessionId);
    }

    // The stored session document: what a create inserts, and the shape (the same fields and BSON types) of the document
    // a set results in.
    private static BsonDocument SessionDocument(
        BsonDocument scope,
        Snapshot snapshot,
        string saveId,
        DateTimeOffset now,
        DateTimeOffset? effectiveExpiresAt)
    {
        var document = new BsonDocument
        {
            { "_id", ScopedId(scope) },
            { "schema_version", snapshot.Files.Any ? AttachmentSchemaVersion : SchemaVersion },
            { "version", 1L },
            { "save_id", saveId },
            { "created_at", now.UtcDateTime },
            { "updated_at", now.UtcDateTime },
            {
                "expires_at",
                effectiveExpiresAt is { } expires
                    ? expires.UtcDateTime
                    : BsonNull.Value
            },
            { "session", snapshot.Payload.Stored },
        };
        document.AddRange(scope);
        if (snapshot.Files.Any)
        {
            document.Add(AttachmentFiles.Field, snapshot.Files.Entries);
            document.Add(ContentHashField, snapshot.ContentHash);
        }

        return document;
    }

    // The fields that only a session with files has.
    private static readonly string[] FileFields = [AttachmentFiles.Field, ContentHashField];

    /// <summary>What a save stores.</summary>
    /// <param name="Json">The session as the agent serialized it.</param>
    /// <param name="Payload">The same without the files that are kept apart.</param>
    /// <param name="Files">Those files.</param>
    private sealed record Snapshot(byte[] Json, JsonPayload Payload, AttachmentFiles.Taken Files)
    {
        private string? _contentHash;

        public string ContentHash => _contentHash ??= JsonPayload.ContentHash(Json);
    }

    /// <summary>What a write tells <see cref="WithFilesAsync"/>, which decides from it which files can go.</summary>
    private sealed class FileWrite
    {
        /// <summary>
        /// False when it is certain that the session was not stored. A write that was sent and got no answer may have been.
        /// </summary>
        public bool MayBeStored { get; set; }

        /// <summary>The files of the session that this write replaced.</summary>
        public IEnumerable<string> Replaced { get; set; } = [];

        /// <summary>A write that returns whether it stored the session.</summary>
        public async Task<bool> TryAsync(Func<Task<bool>> write)
        {
            MayBeStored = true;
            return MayBeStored = await write().ConfigureAwait(false);
        }
    }

    // Stores the snapshot's files, then the session. The files that nothing refers to after that are deleted: this save's
    // when it stored nothing, those of the session it replaced when it did. When that is not known they all stay, for
    // DeleteUnreferencedAttachmentsAsync. The write returns the session that is stored now. The record is made of it before
    // files are deleted, because a slow store could use up the time of the save.
    private async Task<MongoDBAgentSessionRecord> WithFilesAsync(
        Snapshot snapshot,
        Func<FileWrite, Task<BsonDocument>> writeAsync,
        Func<BsonDocument, Task<MongoDBAgentSessionRecord>> toRecordAsync,
        CancellationToken cancellationToken)
    {
        var write = new FileWrite();
        var uploaded = new List<string>();
        BsonDocument? stored = null;
        try
        {
            await _files.UploadAsync([snapshot.Files], uploaded, cancellationToken).ConfigureAwait(false);
            stored = await writeAsync(write).ConfigureAwait(false);
            return await toRecordAsync(stored).ConfigureAwait(false);
        }
        finally
        {
            if (stored is not null || !write.MayBeStored)
            {
                var kept = new HashSet<string>(
                    stored is null ? [] : AttachmentFiles.Keys(stored), StringComparer.Ordinal);
                await _files.DeleteUnusedAsync(
                    uploaded.Concat(write.Replaced).Where(key => !kept.Contains(key)).ToArray()).ConfigureAwait(false);
            }
        }
    }

    // The content of a session that a save returned. One with files has the content that was saved, so nothing is read back.
    private static JsonElement PayloadOf(BsonDocument stored, Snapshot snapshot) =>
        HasFiles(stored) ? JsonPayload.ReadElement(snapshot.Json) : DeserializePayloadElement(stored);

    // Every save has its own id. A version starts again when a session is deleted and created again; this does not.
    private static string NewSaveId() => Guid.NewGuid().ToString("N");

    private const string OversizedSnapshot = "The session snapshot";

    // The server's code for a document or command over its size limit.
    private const int BsonObjectTooLarge = 10334;

    // R-049: a session is one document, which MongoDB limits to 16 MiB. The document is measured exactly before any
    // server call, so an oversized snapshot fails without one. The failure is not retryable: the same bytes fail again.
    // A snapshot that fits only as JSON text is changed to that.
    private void EnsureFits(BsonDocument document, Snapshot snapshot)
    {
        long size = snapshot.Payload.Fit(document, "session", []);
        if (size > BsonDocumentLimits.MaxDocumentBytes)
        {
            throw BsonDocumentLimits.Oversized(OversizedSnapshot, size, remedy: _files.Remedy);
        }
    }

    private static FilterDefinition<BsonDocument> ScopeFilter(BsonDocument dimensions) =>
        Builders<BsonDocument>.Filter.Eq("tenant_id", dimensions["tenant_id"]) &
        Builders<BsonDocument>.Filter.Eq("application_id", dimensions["application_id"]) &
        Builders<BsonDocument>.Filter.Eq("agent_id", dimensions["agent_id"]) &
        Builders<BsonDocument>.Filter.Eq("user_id", dimensions["user_id"]);

    // scope_discriminator is there for a sharded collection: the unique index allows only a shard key that starts with it.
    private static FilterDefinition<BsonDocument> IdentityFilter(BsonDocument scope) =>
        Builders<BsonDocument>.Filter.Eq("_id", ScopedId(scope)) &
        Builders<BsonDocument>.Filter.Eq("scope_discriminator", scope["scope_discriminator"]) &
        ScopeFilter(scope) &
        Builders<BsonDocument>.Filter.Eq("session_id", scope["session_id"]);

    /// <summary>
    /// A document is not expired when it has no expiration (<c>expires_at</c> is null) or its expiration is
    /// still in the future (a document expiring exactly at <paramref name="now"/> is expired). Applied to
    /// <see cref="ListAsync"/> and to the filter of <see cref="SetAsync"/> with an expected version, so neither
    /// surfaces or revives a session that is logically expired but has not yet been reaped by the TTL index
    /// (<see cref="GetAsync"/> and <see cref="CreateAsync"/> use <c>IsExpired</c> on the document they read).
    /// <paramref name="now"/> comes from the store's clock.
    /// </summary>
    private static FilterDefinition<BsonDocument> NotExpiredFilter(DateTimeOffset now) =>
        Builders<BsonDocument>.Filter.Eq("expires_at", BsonNull.Value) |
        Builders<BsonDocument>.Filter.Gt("expires_at", now.UtcDateTime);

    // True when the stored document's expires_at is a date at or before "now" (the exact complement of NotExpiredFilter for
    // a null, missing or date expires_at, at the millisecond precision the server stores).
    private static bool IsExpired(BsonDocument document, DateTimeOffset now) =>
        document.TryGetValue("expires_at", out BsonValue expires) &&
        expires.BsonType == BsonType.DateTime &&
        expires.AsBsonDateTime.MillisecondsSinceEpoch <= now.ToUnixTimeMilliseconds();

    private const int MaxReplaceAttempts = 3;

    // An insert for the retry after a reaper removed the document: false when the identity is taken again.
    private async Task<bool> TryInsertAsync(BsonDocument document, CancellationToken cancellationToken)
    {
        try
        {
            await Writes.InsertOneAsync(document, cancellationToken: cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (MongoException exception) when (IsDuplicateKey(exception))
        {
            return false;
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
            throw DriverFailure.Persistence("MongoDB Session Store persistence failed.", exception);
        }
    }

    // Replaces the compatible, logically expired document that was read (<paramref name="existing"/>) with the given
    // one in a single replaceOne: a compare-and-swap whose filter holds only while the stored version is the one read
    // and expires_at is still at or before "now", so there is no delete-then-insert window and no ABA. Returns false
    // when nothing matched (it changed, was replaced or was reaped since the read).
    private async Task<bool> ReplaceExpiredAsync(
        BsonDocument scope,
        BsonDocument replacement,
        BsonDocument existing,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        FilterDefinition<BsonDocument> filter = IdentityFilter(scope) &
            Builders<BsonDocument>.Filter.Eq("schema_version", existing["schema_version"]) &
            Builders<BsonDocument>.Filter.Eq("version", existing["version"].ToInt64()) &
            Builders<BsonDocument>.Filter.Type("expires_at", BsonType.DateTime) &
            Builders<BsonDocument>.Filter.Lte("expires_at", now.UtcDateTime);
        try
        {
            ReplaceOneResult result = await Writes.ReplaceOneAsync(
                filter,
                replacement,
                new ReplaceOptions { IsUpsert = false },
                cancellationToken).ConfigureAwait(false);
            if (!result.IsAcknowledged)
            {
                throw new MongoDBPersistenceException("MongoDB Session Store replace was not acknowledged.");
            }

            return result.MatchedCount > 0;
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
            throw DriverFailure.Persistence("MongoDB Session Store persistence failed.", exception);
        }
    }

    private DateTimeOffset? DefaultExpiresAt(DateTimeOffset now) =>
        _options.Retention is { } retention ? now + retention : null;

    // The read-only follow-up a write makes after a conflict or a no-match. It runs outside the write's own catch
    // (or inside a catch handler), so it maps driver failures itself (R-059). Primary: a secondary may not have the
    // first attempt's write yet, and a read that misses it reports a false conflict or a false "no session".
    private async Task<BsonDocument?> FindExistingForPersistAsync(
        BsonDocument scope,
        CancellationToken cancellationToken)
    {
        try
        {
            return await FindOneAsync(IdentityFilter(scope), cancellationToken, primary: true).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw DriverFailure.Persistence("MongoDB Session Store persistence failed.", exception);
        }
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

    private async Task<Snapshot> SerializeAsync(
        AIAgent agent,
        AgentSession session,
        JsonSerializerOptions? serializerOptions,
        CancellationToken cancellationToken)
    {
        JsonElement element = await agent.SerializeSessionAsync(session, serializerOptions, cancellationToken)
            .ConfigureAwait(false);
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new MongoDBMappingException(
                "Agent Framework AgentSession serialization did not produce a JSON object; the session cannot " +
                "be stored losslessly.");
        }

        try
        {
            byte[] json = Encoding.UTF8.GetBytes(element.GetRawText());
            (byte[] stripped, AttachmentFiles.Taken files) = _files.TakeOut(json);
            return new Snapshot(json, JsonPayload.FromUtf8Json(stripped), files);
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            throw new MongoDBMappingException(
                "Agent Framework AgentSession could not be serialized losslessly.",
                exception);
        }
    }

    private static async Task<MongoDBAgentSessionRecord> ToRecordAsync(
        BsonDocument document,
        JsonElement payload,
        MongoDBSessionIdentity identity,
        AIAgent agent,
        JsonSerializerOptions? serializerOptions,
        CancellationToken cancellationToken,
        bool keepConversation = false)
    {
        AgentSession session = await agent.DeserializeSessionAsync(payload, serializerOptions, cancellationToken)
            .ConfigureAwait(false);
        // Whoever stored the session may have set another identity on it: the caller's always wins.
        session.SetMongoDBIdentity(keepConversation ? ConversationOf(session, identity) : identity);
        return new MongoDBAgentSessionRecord
        {
            SessionId = document["session_id"].AsString,
            Session = session,
            Version = Version(document),
            CreatedAt = new DateTimeOffset(document["created_at"].ToUniversalTime()),
            UpdatedAt = new DateTimeOffset(document["updated_at"].ToUniversalTime()),
            ExpiresAt = document.TryGetValue("expires_at", out BsonValue expires) && !expires.IsBsonNull
                ? new DateTimeOffset(expires.ToUniversalTime())
                : null,
            SaveId = document.GetValue("save_id", BsonNull.Value),
        };
    }

    // Of any schema_version: these fields are the same in all of them, and a list that stopped at a session it cannot read
    // would keep a user's other sessions from being found and deleted.
    private static MongoDBAgentSessionSummary ToSummary(BsonDocument document) =>
        new()
        {
            SessionId = document["session_id"].AsString,
            Version = Version(document),
            CreatedAt = new DateTimeOffset(document["created_at"].ToUniversalTime()),
            UpdatedAt = new DateTimeOffset(document["updated_at"].ToUniversalTime()),
            ExpiresAt = document.TryGetValue("expires_at", out BsonValue expires) && !expires.IsBsonNull
                ? new DateTimeOffset(expires.ToUniversalTime())
                : null,
        };

    private static readonly BsonValue[] SupportedVersions = [SchemaVersion, AttachmentSchemaVersion];

    // Told by the version and not by the field: an older build that replaces a session leaves the field as it was.
    private static bool HasFiles(BsonDocument document) =>
        StoredVersion.IsSupported(document, AttachmentSchemaVersion);

    private static void ValidateSchemaVersion(BsonDocument document) =>
        StoredVersion.Require(
            document,
            HasFiles(document) ? AttachmentSchemaVersion : SchemaVersion,
            "The stored session",
            "Delete it with DeleteAsync, or replace it with SetAsync without an expected version.");

    private static bool HasCompatibleSchema(BsonDocument document) =>
        HasFiles(document) || StoredVersion.IsSupported(document, SchemaVersion);

    private static JsonElement DeserializePayloadElement(BsonDocument document, Func<byte[], byte[]>? restore = null)
    {
        if (!document.TryGetValue("session", out BsonValue payload) ||
            payload is not (BsonDocument or BsonString))
        {
            throw new MongoDBMappingException(
                "Stored Session Store payload is invalid. Follow the manual remediation in " +
                "docs/development/persistence/dotnet-session-store-migration.md before retrying.");
        }

        try
        {
            byte[] json = JsonPayload.ReadUtf8Json(payload);
            return JsonPayload.ReadElement(restore is null ? json : restore(json));
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            throw new MongoDBMappingException(
                "Stored Session Store payload is incompatible. Follow the manual remediation in " +
                "docs/development/persistence/dotnet-session-store-migration.md before retrying.",
                exception);
        }
    }

    /// <summary>
    /// Compares stored envelope state against a candidate write for idempotent-retry convergence. The
    /// session payload's content must always match (see <see cref="SameSession"/>). The expiration comparison
    /// then depends on the
    /// candidate expiry's origin (see <see cref="ExpiresAtEquals"/>): an explicit caller-supplied
    /// <c>expiresAt</c> must match the stored value exactly (a retry that resends identical session content but
    /// a different explicit intended expiration is a genuine conflict, not a converging retry), while a
    /// default-derived candidate (the caller supplied no <c>expiresAt</c> and <see cref="MongoDBAgentSessionStoreOptions.Retention"/>
    /// computed one from "now") converges whenever the stored expiration is still a compatible, still-future
    /// default expiration -- since a retry recomputes "now" later than the original attempt did, comparing exact
    /// timestamps in that case would spuriously conflict on every retry.
    /// </summary>
    private static bool ContentEquals(
        BsonDocument existing,
        Snapshot candidate,
        DateTimeOffset? candidateExpiresAt,
        bool candidateExpiryIsDefaultDerived,
        DateTimeOffset now) =>
        SameSession(existing, candidate) &&
        ExpiresAtEquals(existing, candidateExpiresAt, candidateExpiryIsDefaultDerived, now);

    // The whole content, whichever files each keeps apart, which depends on the settings of the time.
    private static bool SameSession(BsonDocument existing, Snapshot candidate) =>
        HasFiles(existing)
            ? existing.GetValue(ContentHashField, BsonNull.Value) == candidate.ContentHash
            : existing.TryGetValue("session", out BsonValue payload) && JsonPayload.SameContent(payload, candidate.Json);

    private static bool ExpiresAtEquals(
        BsonDocument existing,
        DateTimeOffset? candidateExpiresAt,
        bool candidateExpiryIsDefaultDerived,
        DateTimeOffset now)
    {
        bool existingHasExpiry = existing.TryGetValue("expires_at", out BsonValue expires) && !expires.IsBsonNull;

        if (candidateExpiryIsDefaultDerived)
        {
            // The candidate's expiry was freshly computed from "now" because the caller supplied no explicit
            // expiresAt. A retry of the same logical write recomputes "now" later than the original attempt
            // did, so its default-derived candidate will almost never equal the persisted timestamp exactly --
            // comparing them exactly would spuriously treat every retry as a conflict. Converge instead purely
            // on whether the existing document already carries a still-future expiration (consistent with this
            // store's default-expiration semantics), and never extend it: the retry returns the original,
            // already-persisted expiry unchanged rather than pushing it further into the future. An existing
            // document with no expiry, or one whose expiry has already passed, is not a compatible default-
            // expiration convergence target and is therefore a genuine conflict.
            return existingHasExpiry && expires.ToUniversalTime() > now.UtcDateTime;
        }

        if (!existingHasExpiry)
        {
            return candidateExpiresAt is null;
        }

        if (candidateExpiresAt is null)
        {
            return false;
        }

        DateTime existingUtc = expires.ToUniversalTime();
        DateTime candidateUtc = TruncateToMillisecond(candidateExpiresAt.Value.UtcDateTime);
        return existingUtc == candidateUtc;
    }

    private static DateTime TruncateToMillisecond(DateTime value) =>
        new(value.Ticks - (value.Ticks % TimeSpan.TicksPerMillisecond), value.Kind);

    // The version number starts again when a session is deleted and created again, so a version also names the save.
    private readonly record struct VersionToken(long Number, BsonValue SaveId);

    private static string Version(BsonDocument document) =>
        document["version"].ToInt64().ToString(CultureInfo.InvariantCulture) + "." +
        document.GetValue("save_id", BsonNull.Value) switch { BsonString id => id.Value, _ => "" };

    private static FilterDefinition<BsonDocument> VersionFilter(VersionToken expected) =>
        Builders<BsonDocument>.Filter.Eq("version", expected.Number) &
        // Equality with null matches a document without the field.
        Builders<BsonDocument>.Filter.Eq("save_id", expected.SaveId);

    private static VersionToken? ParseVersionOrNull(string? version)
    {
        if (version is null)
        {
            return null;
        }

        int dot = version.IndexOf('.');
        if (dot < 0 ||
            !long.TryParse(version.Substring(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out long number) ||
            number < 1)
        {
            throw new ArgumentException(
                $"'{version}' is not a valid Session Store version token.");
        }

        string saveId = version.Substring(dot + 1);
        return new VersionToken(number, saveId.Length == 0 ? BsonNull.Value : (BsonValue)saveId);
    }

    private static bool IsDuplicateKey(MongoException exception) =>
        exception is MongoWriteException { WriteError.Category: ServerErrorCategory.DuplicateKey } ||
        exception is MongoCommandException { Code: 11000 or 11001 };

    private static string ScopedId(BsonDocument scope) =>
        Hash($"session|{scope["scope_discriminator"].AsString}|{scope["session_id"].AsString}");

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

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
