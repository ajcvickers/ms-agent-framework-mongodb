using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.AgentFramework.Internal;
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
/// Stored documents carry explicit <c>schema_version</c>/<c>framework_version</c> markers; a document written by
/// an unsupported version is never read, updated, or deleted -- see
/// docs/development/persistence/dotnet-session-store-migration.md for the required manual remediation.
/// </para>
/// </remarks>
public sealed partial class MongoDBAgentSessionStore : IAsyncDisposable
{
    /// <summary>The stored MongoDB envelope schema version.</summary>
    public const int SchemaVersion = 2;

    /// <summary>The internal Agent Framework JSON envelope compatibility marker (not the NuGet package version).</summary>
    public const int FrameworkSerializationVersion = 1;

    /// <summary>
    /// Test-only seam for the clock that bounds operation deadlines; defaults to <see cref="TimeProvider.System"/>
    /// and is never part of the public construction surface.
    /// </summary>
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    private readonly IMongoCollection<BsonDocument> _collection;
    private readonly MongoDBAgentSessionStoreOptions _options;
    private readonly OwnedResource<IMongoClient>? _client;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<MongoDBAgentSessionStore> _logger;

    /// <summary>Creates a store over an injected collection, which remains caller-owned.</summary>
    /// <remarks>
    /// This overload's exact parameter signature (no <see cref="ILogger{TCategoryName}"/> parameter) is a binary
    /// compatibility surface: it must never gain a new parameter, including an optional one, because a caller
    /// already compiled against it resolves default argument values at its own compile time, not this callee's.
    /// Use the sibling overload accepting an explicit <see cref="ILogger{TCategoryName}"/> for structured operation
    /// telemetry. See docs/development/observability-security/dotnet-telemetry.md.
    /// </remarks>
    public MongoDBAgentSessionStore(
        IMongoCollection<BsonDocument> collection,
        MongoDBAgentSessionStoreOptions options)
        : this(collection, options, logger: null)
    {
    }

    /// <summary>
    /// Creates a store over an injected collection, which remains caller-owned, with an explicit logger for
    /// structured operation telemetry. See docs/development/observability-security/dotnet-telemetry.md.
    /// </summary>
    public MongoDBAgentSessionStore(
        IMongoCollection<BsonDocument> collection,
        MongoDBAgentSessionStoreOptions options,
        ILogger<MongoDBAgentSessionStore>? logger)
        : this(collection, options, DefaultClock, logger)
    {
    }

    /// <summary>
    /// Test-only seam allowing "now" to be injected instead of <see cref="DateTimeOffset.UtcNow"/>, so
    /// default-expiration retry-convergence behavior across elapsed time (a retried <see cref="CreateAsync"/> or
    /// compare-and-swap <see cref="SetAsync"/> call whose default-derived candidate expiry is recomputed later
    /// than the persisted one) is unit-testable with a fake clock instead of a real sleep.
    /// </summary>
    internal MongoDBAgentSessionStore(
        IMongoCollection<BsonDocument> collection,
        MongoDBAgentSessionStoreOptions options,
        Func<DateTimeOffset> clock,
        ILogger<MongoDBAgentSessionStore>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        options.Validate();
        _options = options with
        {
            ApplicationId = options.ApplicationId.Trim(),
            AgentId = options.AgentId.Trim(),
        };
        _collection = collection ?? throw new ArgumentNullException(nameof(collection));
        _clock = clock;
        _logger = logger ?? NullLogger<MongoDBAgentSessionStore>.Instance;
    }

    /// <summary>Creates a store over an injected database, which remains caller-owned.</summary>
    /// <remarks>See the collection constructor's remarks on why this overload's signature must stay exact.</remarks>
    public MongoDBAgentSessionStore(
        IMongoDatabase database,
        string collectionName,
        MongoDBAgentSessionStoreOptions options)
        : this(database, collectionName, options, logger: null)
    {
    }

    /// <summary>
    /// Creates a store over an injected database, which remains caller-owned, with an explicit logger for
    /// structured operation telemetry.
    /// </summary>
    public MongoDBAgentSessionStore(
        IMongoDatabase database,
        string collectionName,
        MongoDBAgentSessionStoreOptions options,
        ILogger<MongoDBAgentSessionStore>? logger)
        : this(
            (database ?? throw new ArgumentNullException(nameof(database))).GetCollection<BsonDocument>(
                MongoDBAgentSessionStoreOptions.RequireText(collectionName, nameof(collectionName))),
            options,
            logger)
    {
    }

    /// <summary>Creates a store over an injected client, which remains caller-owned.</summary>
    /// <remarks>See the collection constructor's remarks on why this overload's signature must stay exact.</remarks>
    public MongoDBAgentSessionStore(
        IMongoClient client,
        string databaseName,
        string collectionName,
        MongoDBAgentSessionStoreOptions options)
        : this(client, databaseName, collectionName, options, logger: null)
    {
    }

    /// <summary>
    /// Creates a store over an injected client, which remains caller-owned, with an explicit logger for
    /// structured operation telemetry.
    /// </summary>
    public MongoDBAgentSessionStore(
        IMongoClient client,
        string databaseName,
        string collectionName,
        MongoDBAgentSessionStoreOptions options,
        ILogger<MongoDBAgentSessionStore>? logger)
        : this(
            (client ?? throw new ArgumentNullException(nameof(client))).GetDatabase(
                MongoDBAgentSessionStoreOptions.RequireText(databaseName, nameof(databaseName))),
            collectionName,
            options,
            logger)
    {
    }

    /// <summary>Creates a provider-owned client from a connection string.</summary>
    /// <remarks>See the collection constructor's remarks on why this overload's signature must stay exact.</remarks>
    public MongoDBAgentSessionStore(
        string connectionString,
        string databaseName,
        string collectionName,
        MongoDBAgentSessionStoreOptions options)
        : this(connectionString, databaseName, collectionName, options, logger: null)
    {
    }

    /// <summary>
    /// Creates a provider-owned client from a connection string, with an explicit logger for structured operation
    /// telemetry.
    /// </summary>
    public MongoDBAgentSessionStore(
        string connectionString,
        string databaseName,
        string collectionName,
        MongoDBAgentSessionStoreOptions options,
        ILogger<MongoDBAgentSessionStore>? logger)
        : this(connectionString, databaseName, collectionName, options, clientFactory: null, logger)
    {
    }

    /// <summary>
    /// Test-only seam mirroring <see cref="MongoClientFactory.FromConnectionString"/>'s existing
    /// <c>clientFactory</c> override. It exists solely so tests can substitute the underlying
    /// <see cref="IMongoClient"/> and prove that a construction failure occurring after the owned client is
    /// created (for example resolving the database/collection) still disposes it; it is internal because it is
    /// not part of the public surface.
    /// </summary>
    internal MongoDBAgentSessionStore(
        string connectionString,
        string databaseName,
        string collectionName,
        MongoDBAgentSessionStoreOptions options,
        Func<string, IMongoClient>? clientFactory,
        ILogger<MongoDBAgentSessionStore>? logger = null)
        : this(Connect(connectionString, databaseName, collectionName, options, clientFactory), logger)
    {
    }

    private MongoDBAgentSessionStore(
        (OwnedResource<IMongoClient> Client,
         IMongoCollection<BsonDocument> Collection,
         MongoDBAgentSessionStoreOptions Options) connected,
        ILogger<MongoDBAgentSessionStore>? logger)
        : this(connected.Collection, connected.Options, DefaultClock, logger)
    {
        _client = connected.Client;
    }

    /// <summary>
    /// Validates every constructor argument that does not require a MongoDB client entirely before creating an owned
    /// client. If this validated first and a chained constructor validated those requirements afterward instead, an
    /// invalid option would throw only after <see cref="MongoClientFactory.FromConnectionString"/> had already created
    /// a client, and since no <see cref="MongoDBAgentSessionStore"/> instance would ever exist to dispose it, that
    /// client would leak. Resolving the database/collection can still throw after the client exists (a real
    /// network-dependent step); this method disposes the client itself in that case, since it runs before any instance
    /// exists either.
    /// </summary>
    private static (OwnedResource<IMongoClient> Client,
        IMongoCollection<BsonDocument> Collection,
        MongoDBAgentSessionStoreOptions Options) Connect(
        string connectionString,
        string databaseName,
        string collectionName,
        MongoDBAgentSessionStoreOptions options,
        Func<string, IMongoClient>? clientFactory)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        string validDatabaseName = MongoDBAgentSessionStoreOptions.RequireText(databaseName, nameof(databaseName));
        string validCollectionName =
            MongoDBAgentSessionStoreOptions.RequireText(collectionName, nameof(collectionName));

        OwnedResource<IMongoClient> client = MongoClientFactory.FromConnectionString(connectionString, clientFactory);
        try
        {
            IMongoCollection<BsonDocument> collection = client.Value
                .GetDatabase(validDatabaseName)
                .GetCollection<BsonDocument>(validCollectionName);
            return (client, collection, options);
        }
        catch
        {
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    /// <summary>Gets whether this store owns its MongoDB client.</summary>
    public bool OwnsClient => _client?.OwnsValue is true;

    private static DateTimeOffset DefaultClock() => DateTimeOffset.UtcNow;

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
                BsonDocument? document;
                try
                {
                    document = await FindOneAsync(IdentityFilter(scope), token).ConfigureAwait(false);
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
                return IsExpired(document, _clock())
                    ? null
                    : await ToRecordAsync(
                        document,
                        identity,
                        agent,
                        serializerOptions,
                        token,
                        keepConversation).ConfigureAwait(false);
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
        CreateTrackedAsync(identity, session, agent, NewSaveId(), expiresAt, serializerOptions, cancellationToken);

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
            () => CreateInnerAsync(identity, session, agent, saveId, expiresAt, serializerOptions, cancellationToken),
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
                JsonPayload payload = await SerializePayloadAsync(agent, session, serializerOptions, token)
                    .ConfigureAwait(false);
                DateTimeOffset now = _clock();
                DateTimeOffset? effectiveExpiresAt = expiresAt ?? DefaultExpiresAt(now);
                bool expiryIsDefaultDerived = expiresAt is null && effectiveExpiresAt is not null;
                BsonDocument candidate = SessionDocument(scope, payload, saveId, now, effectiveExpiresAt);
                EnsureFits(candidate, payload);
                try
                {
                    await _collection.InsertOneAsync(candidate, cancellationToken: token)
                        .ConfigureAwait(false);
                }
                catch (FormatException exception) when (
                    BsonDocumentLimits.Measure(candidate) is var size && size > BsonDocumentLimits.MaxDocumentBytes)
                {
                    // A backstop for EnsureFits: the driver refused the document while it serialized the insert, so
                    // nothing was sent. Any other FormatException is not a size failure and propagates unchanged.
                    throw BsonDocumentLimits.Oversized(OversizedSnapshot, size, exception);
                }
                catch (MongoException exception) when (IsDuplicateKey(exception))
                {
                    // A logically expired document the TTL index has not yet deleted is absent. Replace it with one
                    // compare-and-swap on the document read (its version, and still expired), writing the next version
                    // so a stale holder of the old version can never match the new session. The TTL reaper may delete
                    // it between the read and the swap, so an absent document retries the insert; the loop is bounded.
                    BsonDocument? existing = null;
                    bool settled = false;
                    for (int attempt = 0; attempt < MaxReplaceAttempts && !settled; attempt++)
                    {
                        existing = await FindExistingForPersistAsync(scope, token).ConfigureAwait(false);
                        if (existing is null)
                        {
                            if (await TryInsertAsync(candidate, token).ConfigureAwait(false))
                            {
                                return await ToRecordAsync(candidate, identity, agent, serializerOptions, token).ConfigureAwait(false);
                            }

                            continue;
                        }

                        if (HasCompatibleSchema(existing) && IsExpired(existing, now))
                        {
                            BsonDocument replacement = candidate.DeepClone().AsBsonDocument;
                            replacement["version"] = existing["version"].ToInt64() + 1;
                            if (await ReplaceExpiredAsync(scope, replacement, existing, now, token).ConfigureAwait(false))
                            {
                                return await ToRecordAsync(replacement, identity, agent, serializerOptions, token).ConfigureAwait(false);
                            }

                            // Replaced or removed by someone else first: judge what is there now.
                            continue;
                        }

                        settled = true;
                    }

                    if (!settled)
                    {
                        // Every attempt lost a race, so `existing` is stale or absent: judge a fresh read, never it.
                        existing = await FindExistingForPersistAsync(scope, token).ConfigureAwait(false);
                        if (existing is null || (HasCompatibleSchema(existing) && IsExpired(existing, now)))
                        {
                            throw new MongoDBConcurrencyException(
                                "Creating the session lost repeated races with concurrent writers or the TTL index " +
                                "at the same authorized identity. Retry the call.",
                                exception);
                        }
                    }

                    if (existing is not null && !HasCompatibleSchema(existing))
                    {
                        throw IncompatibleSchemaException();
                    }

                    if (existing is not null &&
                        ContentEquals(existing, payload, effectiveExpiresAt, expiryIsDefaultDerived, now))
                    {
                        // Converge on the persisted result unchanged: a retry never extends the expiry that the
                        // original, successful attempt already wrote.
                        return await ToRecordAsync(existing, identity, agent, serializerOptions, token).ConfigureAwait(false);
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
                catch (MongoDBIntegrationException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is MongoException or TimeoutException)
                {
                    throw new MongoDBPersistenceException(
                        "MongoDB Session Store persistence failed.",
                        exception);
                }

                return await ToRecordAsync(candidate, identity, agent, serializerOptions, token).ConfigureAwait(false);
            },
            _options.PersistenceTimeout,
            "MongoDB Session Store persistence deadline exceeded.",
            cancellationToken).ConfigureAwait(false);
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
        long? parsedExpectedVersion = ParseVersionOrNull(expectedVersion);
        BsonDocument scope = Scope(identity);
        cancellationToken.ThrowIfCancellationRequested();
        return await WithDeadlineAsync(
            async token =>
            {
                JsonPayload payload = await SerializePayloadAsync(agent, session, serializerOptions, token)
                    .ConfigureAwait(false);
                DateTimeOffset now = _clock();
                DateTimeOffset? effectiveExpiresAt = expiresAt ?? DefaultExpiresAt(now);
                bool expiryIsDefaultDerived = expiresAt is null && effectiveExpiresAt is not null;

                // The server limits an update by the document it results in, which has the fields and BSON types of a
                // created one: the stored created_at and version (an Int64 the update increments) in place of these.
                BsonDocument resulting = SessionDocument(scope, payload, saveId, now, effectiveExpiresAt);
                EnsureFits(resulting, payload);
                FilterDefinition<BsonDocument> filter = IdentityFilter(scope) &
                    Builders<BsonDocument>.Filter.Eq("schema_version", SchemaVersion) &
                    Builders<BsonDocument>.Filter.Eq("framework_version", FrameworkSerializationVersion);
                if (parsedExpectedVersion is { } expected)
                {
                    // A logically expired session is not found by a versioned update; it must not be revived. (An
                    // unconditional upsert keeps its in-place behaviour: it rewrites whatever is stored.)
                    filter &= Builders<BsonDocument>.Filter.Eq("version", expected) & NotExpiredFilter(now);
                }

                if (expectedSaves is not null)
                {
                    filter &= Builders<BsonDocument>.Filter.In("save_id", expectedSaves) & NotExpiredFilter(now);
                }

                UpdateDefinition<BsonDocument> update = Builders<BsonDocument>.Update
                    .Set("session", resulting["session"])
                    .Set("save_id", saveId)
                    .Set("updated_at", now.UtcDateTime)
                    .Set(
                        "expires_at",
                        effectiveExpiresAt is { } expires ? (BsonValue)expires.UtcDateTime : BsonNull.Value)
                    .Inc("version", 1L)
                    .SetOnInsert("schema_version", SchemaVersion)
                    .SetOnInsert("framework_version", FrameworkSerializationVersion)
                    .SetOnInsert("created_at", now.UtcDateTime)
                    .SetOnInsert("session_id", scope["session_id"])
                    .SetOnInsert("scope_discriminator", scope["scope_discriminator"])
                    .SetOnInsert("tenant_id", scope["tenant_id"])
                    .SetOnInsert("application_id", scope["application_id"])
                    .SetOnInsert("agent_id", scope["agent_id"])
                    .SetOnInsert("user_id", scope["user_id"]);
                bool isUpsert = parsedExpectedVersion is null && expectedSaves is null;
                BsonDocument? result;
                try
                {
                    result = await _collection.FindOneAndUpdateAsync(
                        filter,
                        update,
                        new FindOneAndUpdateOptions<BsonDocument, BsonDocument>
                        {
                            IsUpsert = isUpsert,
                            ReturnDocument = ReturnDocument.After,
                        },
                        token).ConfigureAwait(false);
                }
                catch (MongoException exception) when (isUpsert && IsDuplicateKey(exception))
                {
                    // The schema/framework-version-scoped filter above never matches an incompatible existing
                    // document, so an unconditional (no expected version) upsert attempted to insert a new
                    // document at the same deterministic _id and collided with it. The failed insert did not
                    // mutate the existing document; detect and reject the incompatibility read-only rather than
                    // reinterpreting it.
                    BsonDocument? incompatible = await FindExistingForPersistAsync(scope, token)
                        .ConfigureAwait(false);
                    if (incompatible is not null && !HasCompatibleSchema(incompatible))
                    {
                        throw IncompatibleSchemaException();
                    }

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
                    throw BsonDocumentLimits.Oversized(OversizedSnapshot, size, exception);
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
                    throw new MongoDBPersistenceException(
                        "MongoDB Session Store persistence failed.",
                        exception);
                }

                if (result is not null)
                {
                    return await ToRecordAsync(result, identity, agent, serializerOptions, token).ConfigureAwait(false);
                }

                // Only reachable when a specific expected version or save was required and no document matched (either
                // because none exists, because it differs, or because its schema/framework markers are
                // incompatible and were therefore excluded by the filter above without being mutated).
                BsonDocument? existing = await FindExistingForPersistAsync(scope, token)
                    .ConfigureAwait(false);
                if (existing is not null && !HasCompatibleSchema(existing))
                {
                    throw IncompatibleSchemaException();
                }

                if (expectedSaves is not null)
                {
                    throw new MongoDBConcurrencyException(
                        "The session was stored again, deleted or has expired since it was loaded. Load it again.");
                }

                if (existing is null || IsExpired(existing, now))
                {
                    throw new MongoDBConcurrencyException(
                        "No session exists at the authorized identity for the expected version. " +
                        "Use CreateAsync, or SetAsync without an expected version, to create it.");
                }

                if (existing["version"].ToInt64() == parsedExpectedVersion!.Value + 1 &&
                    ContentEquals(existing, payload, effectiveExpiresAt, expiryIsDefaultDerived, now))
                {
                    // The exact write already succeeded on a prior, unacknowledged attempt: converge on the
                    // persisted result unchanged. Do not extend the expiry that write already committed.
                    return await ToRecordAsync(existing, identity, agent, serializerOptions, token).ConfigureAwait(false);
                }

                throw new MongoDBConcurrencyException(
                    $"Expected version '{expectedVersion}' does not match the stored version " +
                    $"'{existing["version"].ToInt64().ToString(CultureInfo.InvariantCulture)}'. " +
                    "Reload the current session and retry.");
            },
            _options.PersistenceTimeout,
            "MongoDB Session Store persistence deadline exceeded.",
            cancellationToken).ConfigureAwait(false);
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
        long? parsedExpectedVersion = ParseVersionOrNull(expectedVersion);
        BsonDocument scope = Scope(identity);
        cancellationToken.ThrowIfCancellationRequested();
        return await WithDeadlineAsync(
            async token =>
            {
                FilterDefinition<BsonDocument> filter = IdentityFilter(scope) &
                    Builders<BsonDocument>.Filter.Eq("schema_version", SchemaVersion) &
                    Builders<BsonDocument>.Filter.Eq("framework_version", FrameworkSerializationVersion);
                if (parsedExpectedVersion is { } expected)
                {
                    filter &= Builders<BsonDocument>.Filter.Eq("version", expected);
                }

                DeleteResult result;
                try
                {
                    result = await _collection.DeleteOneAsync(filter, token)
                        .ConfigureAwait(false);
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
                    throw new MongoDBPersistenceException(
                        "MongoDB Session Store persistence failed.",
                        exception);
                }

                if (!result.IsAcknowledged)
                {
                    throw new MongoDBPersistenceException(
                        "MongoDB Session Store delete was not acknowledged.");
                }

                if (result.DeletedCount > 0)
                {
                    return true;
                }

                // Nothing matched the schema/framework-scoped filter above: distinguish not-found from an
                // incompatible document (rejected read-only, without mutation, regardless of whether an expected
                // version was supplied) from a genuine compare-and-swap conflict.
                BsonDocument? existing = await FindExistingForPersistAsync(scope, token)
                    .ConfigureAwait(false);
                if (existing is not null && !HasCompatibleSchema(existing))
                {
                    throw IncompatibleSchemaException();
                }

                if (parsedExpectedVersion is not null && existing is not null)
                {
                    throw new MongoDBConcurrencyException(
                        $"Expected version '{expectedVersion}' does not match the stored version " +
                        $"'{existing["version"].ToInt64().ToString(CultureInfo.InvariantCulture)}'. " +
                        "Reload the current session and retry the deletion.");
                }

                return false;
            },
            _options.PersistenceTimeout,
            "MongoDB Session Store persistence deadline exceeded.",
            cancellationToken).ConfigureAwait(false);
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
            throw new MongoDBConfigurationException("limit must be between 1 and 10000.");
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
                        Projection = Builders<BsonDocument>.Projection.Exclude("session"),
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
                catch (MongoDBIntegrationException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is MongoException or TimeoutException)
                {
                    throw new MongoDBRetrievalException(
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

    private static MongoDBConfigurationException InvalidContinuationToken(Exception? innerException = null)
    {
        const string Message =
            "continuationToken is not one that ListAsync returned. Pass null to start from the first page.";
        return innerException is null
            ? new MongoDBConfigurationException(Message)
            : new MongoDBConfigurationException(Message, innerException);
    }

    /// <summary>Explicitly provisions the lookup index, the listing index and the TTL index.</summary>
    public Task<IReadOnlyList<string>> EnsureIndexesAsync(
        CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.SessionStore,
            MongoDBTelemetryOperation.EnsureIndex,
            mode: null,
            () => EnsureIndexesInnerAsync(cancellationToken),
            static _ => new MongoDBTelemetryResult(MongoDBTelemetryOutcome.Success, null, null),
            cancellationToken);

    private async Task<IReadOnlyList<string>> EnsureIndexesInnerAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var models = new List<CreateIndexModel<BsonDocument>>
        {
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
        };
        try
        {
            return (await _collection.Indexes.CreateManyAsync(models, cancellationToken)
                .ConfigureAwait(false)).ToArray();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw new MongoDBPersistenceException(
                "MongoDB Session Store index provisioning failed.",
                exception);
        }
    }

    /// <summary>Validates the required regular and TTL indexes without mutating MongoDB.</summary>
    public Task ValidateIndexesAsync(CancellationToken cancellationToken = default) =>
        MongoDBTelemetry.TrackAsync(
            _logger,
            MongoDBTelemetryFeature.SessionStore,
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
            using IAsyncCursor<BsonDocument> cursor = await _collection.Indexes.ListAsync(cancellationToken)
                .ConfigureAwait(false);
            var indexes = new List<BsonDocument>();
            while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                indexes.AddRange(cursor.Current);
            }

            ValidateIndex(
                indexes,
                "session_scope_lookup",
                ["scope_discriminator", "session_id"],
                expectedUnique: true,
                expectedPartial: BsonNull.Value);
            ValidateIndex(
                indexes,
                "session_recent",
                ["scope_discriminator", "updated_at", "session_id"],
                expectedUnique: false,
                expectedPartial: BsonNull.Value);
            BsonDocument ttl = ValidateIndex(
                indexes,
                "session_expiration_ttl",
                ["expires_at"],
                expectedUnique: false,
                expectedPartial: new BsonDocument("expires_at", new BsonDocument("$type", "date")));
            if (!ttl.TryGetValue("expireAfterSeconds", out BsonValue seconds) ||
                seconds.IsBsonNull ||
                seconds.ToDouble() != 0)
            {
                throw new MongoDBIndexMismatchException(
                    "Regular index 'session_expiration_ttl' does not match the required Session Store definition.");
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
                "MongoDB Session Store index validation failed.",
                exception);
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

    private BsonDocument OwnerScope(string? tenantId, string? userId) =>
        new()
        {
            {
                "scope_discriminator",
                ScopeDiscriminator.Create(tenantId, _options.ApplicationId, _options.AgentId, userId)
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
        JsonPayload payload,
        string saveId,
        DateTimeOffset now,
        DateTimeOffset? effectiveExpiresAt)
    {
        var document = new BsonDocument
        {
            { "_id", ScopedId(scope) },
            { "schema_version", SchemaVersion },
            { "framework_version", FrameworkSerializationVersion },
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
            { "session", payload.Stored },
        };
        document.AddRange(scope);
        return document;
    }

    // Every save has its own id. A version starts again when a session is deleted and created again; this does not.
    private static string NewSaveId() => Guid.NewGuid().ToString("N");

    private const string OversizedSnapshot = "The session snapshot";

    // The server's code for a document or command over its size limit.
    private const int BsonObjectTooLarge = 10334;

    // R-049: a session is one document, which MongoDB limits to 16 MiB. The document is measured exactly before any
    // server call, so an oversized snapshot fails without one. The failure is not retryable: the same bytes fail again.
    // A snapshot that fits only as JSON text is changed to that.
    private static void EnsureFits(BsonDocument document, JsonPayload payload)
    {
        long size = payload.Fit(document, "session", []);
        if (size > BsonDocumentLimits.MaxDocumentBytes)
        {
            throw BsonDocumentLimits.Oversized(OversizedSnapshot, size);
        }
    }

    private static FilterDefinition<BsonDocument> ScopeFilter(BsonDocument dimensions) =>
        Builders<BsonDocument>.Filter.Eq("tenant_id", dimensions["tenant_id"]) &
        Builders<BsonDocument>.Filter.Eq("application_id", dimensions["application_id"]) &
        Builders<BsonDocument>.Filter.Eq("agent_id", dimensions["agent_id"]) &
        Builders<BsonDocument>.Filter.Eq("user_id", dimensions["user_id"]);

    private static FilterDefinition<BsonDocument> IdentityFilter(BsonDocument scope) =>
        Builders<BsonDocument>.Filter.Eq("_id", ScopedId(scope)) &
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
            await _collection.InsertOneAsync(document, cancellationToken: cancellationToken).ConfigureAwait(false);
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
        catch (MongoDBIntegrationException)
        {
            throw;
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw new MongoDBPersistenceException("MongoDB Session Store persistence failed.", exception);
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
            Builders<BsonDocument>.Filter.Eq("schema_version", SchemaVersion) &
            Builders<BsonDocument>.Filter.Eq("framework_version", FrameworkSerializationVersion) &
            Builders<BsonDocument>.Filter.Eq("version", existing["version"].ToInt64()) &
            Builders<BsonDocument>.Filter.Type("expires_at", BsonType.DateTime) &
            Builders<BsonDocument>.Filter.Lte("expires_at", now.UtcDateTime);
        try
        {
            ReplaceOneResult result = await _collection.ReplaceOneAsync(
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
        catch (MongoDBIntegrationException)
        {
            throw;
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw new MongoDBPersistenceException("MongoDB Session Store persistence failed.", exception);
        }
    }

    private DateTimeOffset? DefaultExpiresAt(DateTimeOffset now) =>
        _options.DefaultExpiration is { } defaultExpiration ? now + defaultExpiration : null;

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
            throw new MongoDBPersistenceException("MongoDB Session Store persistence failed.", exception);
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

    private static async Task<JsonPayload> SerializePayloadAsync(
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
            return JsonPayload.FromUtf8Json(Encoding.UTF8.GetBytes(element.GetRawText()));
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
        MongoDBSessionIdentity identity,
        AIAgent agent,
        JsonSerializerOptions? serializerOptions,
        CancellationToken cancellationToken,
        bool keepConversation = false)
    {
        ValidateSchemaVersion(document);
        JsonElement element = DeserializePayloadElement(document);
        AgentSession session = await agent.DeserializeSessionAsync(element, serializerOptions, cancellationToken)
            .ConfigureAwait(false);
        // Whoever stored the session may have set another identity on it: the caller's always wins.
        session.SetMongoDBIdentity(keepConversation ? ConversationOf(session, identity) : identity);
        return new MongoDBAgentSessionRecord
        {
            SessionId = document["session_id"].AsString,
            Session = session,
            Version = document["version"].ToInt64().ToString(CultureInfo.InvariantCulture),
            CreatedAt = new DateTimeOffset(document["created_at"].ToUniversalTime()),
            UpdatedAt = new DateTimeOffset(document["updated_at"].ToUniversalTime()),
            ExpiresAt = document.TryGetValue("expires_at", out BsonValue expires) && !expires.IsBsonNull
                ? new DateTimeOffset(expires.ToUniversalTime())
                : null,
            SaveId = document.GetValue("save_id", BsonNull.Value),
        };
    }

    private static MongoDBAgentSessionSummary ToSummary(BsonDocument document)
    {
        ValidateSchemaVersion(document);
        return new MongoDBAgentSessionSummary
        {
            SessionId = document["session_id"].AsString,
            Version = document["version"].ToInt64().ToString(CultureInfo.InvariantCulture),
            CreatedAt = new DateTimeOffset(document["created_at"].ToUniversalTime()),
            UpdatedAt = new DateTimeOffset(document["updated_at"].ToUniversalTime()),
            ExpiresAt = document.TryGetValue("expires_at", out BsonValue expires) && !expires.IsBsonNull
                ? new DateTimeOffset(expires.ToUniversalTime())
                : null,
        };
    }

    private static void ValidateSchemaVersion(BsonDocument document)
    {
        if (!HasCompatibleSchema(document))
        {
            throw IncompatibleSchemaException();
        }
    }

    /// <summary>
    /// Returns whether a stored document's <c>schema_version</c>/<c>framework_version</c> markers match the
    /// versions this build understands, without throwing. Used before any mutation so an incompatible document
    /// is detected and rejected read-only, distinct from a not-found or a genuine compare-and-swap conflict.
    /// </summary>
    private static bool HasCompatibleSchema(BsonDocument document) =>
        document.TryGetValue("schema_version", out BsonValue schema) &&
        schema.IsInt32 && schema.AsInt32 == SchemaVersion &&
        document.TryGetValue("framework_version", out BsonValue framework) &&
        framework.IsInt32 && framework.AsInt32 == FrameworkSerializationVersion;

    /// <summary>
    /// The exception thrown when a stored document exists at the authorized identity but its
    /// <c>schema_version</c>/<c>framework_version</c> markers are not supported by this build. Reused by every
    /// load and mutation path so this specific condition is always distinguishable from "not found" and from a
    /// genuine compare-and-swap version conflict, and is never silently reinterpreted or partially mutated.
    /// </summary>
    private static MongoDBMappingException IncompatibleSchemaException() =>
        new(
            "The stored session at this authorized identity was written with an unsupported schema_version or " +
            "framework_version for this build (expected schema_version " +
            SchemaVersion.ToString(CultureInfo.InvariantCulture) + " and framework_version " +
            FrameworkSerializationVersion.ToString(CultureInfo.InvariantCulture) +
            "). No read, update, or delete was attempted against it. Follow the manual remediation in " +
            "docs/development/persistence/dotnet-session-store-migration.md before retrying.");

    private static JsonElement DeserializePayloadElement(BsonDocument document)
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
            return JsonPayload.ReadElement(payload);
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
    /// session payload's content must always match (see <see cref="JsonPayload.SameContent"/>). The expiration comparison
    /// then depends on the
    /// candidate expiry's origin (see <see cref="ExpiresAtEquals"/>): an explicit caller-supplied
    /// <c>expiresAt</c> must match the stored value exactly (a retry that resends identical session content but
    /// a different explicit intended expiration is a genuine conflict, not a converging retry), while a
    /// default-derived candidate (the caller supplied no <c>expiresAt</c> and <see cref="MongoDBAgentSessionStoreOptions.DefaultExpiration"/>
    /// computed one from "now") converges whenever the stored expiration is still a compatible, still-future
    /// default expiration -- since a retry recomputes "now" later than the original attempt did, comparing exact
    /// timestamps in that case would spuriously conflict on every retry.
    /// </summary>
    private static bool ContentEquals(
        BsonDocument existing,
        JsonPayload candidatePayload,
        DateTimeOffset? candidateExpiresAt,
        bool candidateExpiryIsDefaultDerived,
        DateTimeOffset now) =>
        existing.TryGetValue("session", out BsonValue existingPayload) &&
        JsonPayload.SameContent(existingPayload, candidatePayload.Stored) &&
        ExpiresAtEquals(existing, candidateExpiresAt, candidateExpiryIsDefaultDerived, now);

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

    private static long? ParseVersionOrNull(string? version)
    {
        if (version is null)
        {
            return null;
        }

        if (!long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed) ||
            parsed < 1)
        {
            throw new MongoDBConfigurationException(
                $"'{version}' is not a valid Session Store version token.");
        }

        return parsed;
    }

    private static bool IsDuplicateKey(MongoException exception) =>
        exception is MongoWriteException { WriteError.Category: ServerErrorCategory.DuplicateKey } ||
        exception is MongoCommandException { Code: 11000 or 11001 };

    private static string ScopedId(BsonDocument scope) =>
        Hash($"session|{scope["scope_discriminator"].AsString}|{scope["session_id"].AsString}");

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static BsonDocument ValidateIndex(
        IReadOnlyList<BsonDocument> indexes,
        string name,
        IReadOnlyList<string> expectedKeys,
        bool expectedUnique,
        BsonValue expectedPartial)
    {
        BsonDocument? index = indexes.FirstOrDefault(
            candidate => candidate.GetValue("name", "") == name);
        if (index is null)
        {
            throw new MongoDBIndexMissingException(
                $"Required regular index '{name}' is missing; run EnsureIndexesAsync.");
        }

        if (!index.TryGetValue("key", out BsonValue keys) ||
            !keys.IsBsonDocument ||
            !keys.AsBsonDocument.Names.SequenceEqual(expectedKeys, StringComparer.Ordinal) ||
            keys.AsBsonDocument.Values.Any(value => value.ToInt32() != 1) ||
            index.GetValue("unique", false).ToBoolean() != expectedUnique ||
            index.GetValue("partialFilterExpression", BsonNull.Value) != expectedPartial)
        {
            throw new MongoDBIndexMismatchException(
                $"Regular index '{name}' does not match the required Session Store definition.");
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
}
