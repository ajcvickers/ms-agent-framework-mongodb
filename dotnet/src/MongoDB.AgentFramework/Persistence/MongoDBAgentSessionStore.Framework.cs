#pragma warning disable MAAI001 // AgentSessionStore is an evaluation-purposes-only API in this package version.

using Microsoft.Agents.AI;
using MongoDB.Bson;
using System.Runtime.CompilerServices;

namespace MongoDB.AgentFramework;

// The framework's session store contract, which its web hosts load and save sessions through.
public sealed partial class MongoDBAgentSessionStore : AgentSessionStore
{
    // The names Agent Framework's hosts give the partitions of a key. AgentSessionStoreKey has a constant for the first
    // from 1.29 on; the second is internal there. If either changes, IdentityOf refuses the new name.
    private const string AgentPartition = "agentId";
    private const string CallerPartition = "isolation";

    // What a save is checked against: how the session was when this store handed it out or last saved it. Kept beside the
    // session and not in its state, so it is never stored, and it goes when the session does.
    private readonly ConditionalWeakTable<AgentSession, StrongBox<KnownSession>> _known = new();

    /// <summary>
    /// Loads the session stored for the key, or <see langword="null"/> when there is none or it has expired.
    /// </summary>
    /// <remarks>
    /// The session has its <see cref="MongoDBSessionIdentity"/> set, with the user and tenant the key gives. Its
    /// conversation id stays the one the conversation started with, because a host may save a session by another id than it
    /// loaded it by. Sessions that continue the same one therefore share its History: each sees the messages of the others.
    /// </remarks>
    /// <param name="agent">The agent that owns the session.</param>
    /// <param name="key">Which session. See <see cref="MongoDBAgentSessionStoreOptions.MapSessionKey"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="MongoDBConfigurationException">
    /// The key is for another agent, or has a partition that the store cannot map to a user.
    /// </exception>
    public override async ValueTask<AgentSession?> GetSessionAsync(
        AIAgent agent,
        AgentSessionStoreKey key,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return await GetKnownAsync(agent, IdentityOf(key), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Loads the session stored for the key, or creates one with its <see cref="MongoDBSessionIdentity"/> set. A new
    /// session is not stored until it is saved.
    /// </summary>
    /// <param name="agent">The agent that owns the session.</param>
    /// <param name="key">Which session. See <see cref="MongoDBAgentSessionStoreOptions.MapSessionKey"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="MongoDBConfigurationException">
    /// The key is for another agent, or has a partition that the store cannot map to a user.
    /// </exception>
    public override async ValueTask<AgentSession> GetOrCreateSessionAsync(
        AIAgent agent,
        AgentSessionStoreKey key,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        MongoDBSessionIdentity identity = IdentityOf(key);
        AgentSession? session = await GetKnownAsync(agent, identity, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            session = await agent.CreateSessionAsync(cancellationToken).ConfigureAwait(false);
            session.SetMongoDBIdentity(identity);
            Remember(session, new KnownSession(identity, Saves: [], ExpiresAt: null, IsNew: true));
        }

        return session;
    }

    /// <summary>Stores the session for the key, with the store's default expiration.</summary>
    /// <remarks>
    /// A session that this store loaded or created is stored only if nobody else has stored or deleted the session of the
    /// same key since. If someone else stored exactly what this call would store, it succeeds and writes nothing: two
    /// runs at once that change nothing in the session, as with History and Memory in MongoDB, do not conflict. A change
    /// that both made in the same way, such as a counter that each one increased, is then stored once. After any other
    /// failure, saving it again is safe. One that comes from elsewhere, or that is saved by
    /// another key than it was loaded by, replaces whatever is stored.
    /// </remarks>
    /// <param name="agent">The agent that owns the session.</param>
    /// <param name="key">Which session. See <see cref="MongoDBAgentSessionStoreOptions.MapSessionKey"/>.</param>
    /// <param name="session">The session to store.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="MongoDBConcurrencyException">
    /// Someone else stored a different session, or deleted it, after it was loaded. Nothing was stored: load it again.
    /// </exception>
    /// <exception cref="MongoDBConfigurationException">
    /// The key is for another agent, or has a partition that the store cannot map to a user.
    /// </exception>
    public override async ValueTask SaveSessionAsync(
        AIAgent agent,
        AgentSessionStoreKey key,
        AgentSession session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(session);
        MongoDBSessionIdentity identity = IdentityOf(key);
        if (!_known.TryGetValue(session, out StrongBox<KnownSession>? box) ||
            box.Value is not { } known ||
            known.Identity != identity)
        {
            await SetAsync(identity, session, agent, cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        // Remembered before the write: if its reply is lost, the next save still knows the stored session as its own.
        string saveId = NewSaveId();
        box.Value = known with { Saves = [.. known.Saves, saveId] };
        MongoDBAgentSessionRecord saved;
        if (known.Saves.Count == 0)
        {
            saved = await CreateTrackedAsync(
                identity, session, agent, saveId, expiresAt: null, serializerOptions: null,
                cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            try
            {
                saved = await SetTrackedAsync(
                    identity, session, agent, saveId, expectedVersion: null, known.Saves, expiresAt: null,
                    serializerOptions: null, cancellationToken).ConfigureAwait(false);
            }
            catch (MongoDBConcurrencyException) when (known.IsNew || known.ExpiresAt <= _clock())
            {
                // Nothing of this session is stored: no save of a new one arrived, or it expired. A create stores it, and
                // fails if somebody else's session is there.
                saved = await CreateTrackedAsync(
                    identity, session, agent, saveId, expiresAt: null, serializerOptions: null,
                    cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        box.Value = new KnownSession(identity, [saved.SaveId], saved.ExpiresAt);
    }

    /// <summary>Deletes the session stored for the key, if there is one. Its History and Memory are not deleted.</summary>
    /// <param name="agent">The agent that owns the session.</param>
    /// <param name="key">Which session. See <see cref="MongoDBAgentSessionStoreOptions.MapSessionKey"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="MongoDBConfigurationException">
    /// The key is for another agent, or has a partition that the store cannot map to a user.
    /// </exception>
    public override async ValueTask DeleteSessionAsync(
        AIAgent agent,
        AgentSessionStoreKey key,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        await DeleteAsync(IdentityOf(key), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<AgentSession?> GetKnownAsync(
        AIAgent agent,
        MongoDBSessionIdentity identity,
        CancellationToken cancellationToken)
    {
        MongoDBAgentSessionRecord? record = await LoadAsync(
            identity, agent, serializerOptions: null, keepConversation: true, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return null;
        }

        Remember(record.Session, new KnownSession(identity, [record.SaveId], record.ExpiresAt));
        return record.Session;
    }

    private void Remember(AgentSession session, KnownSession known) =>
        _known.GetValue(session, static _ => new StrongBox<KnownSession>()).Value = known;

    private MongoDBSessionIdentity IdentityOf(AgentSessionStoreKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (_options.MapSessionKey is { } map)
        {
            return map(key) ??
                throw new MongoDBConfigurationException("MapSessionKey returned no identity for a session key.");
        }

        string? user = null;
        foreach (KeyValuePair<string, string> partition in key.Partitions ?? new Dictionary<string, string>())
        {
            switch (partition.Key)
            {
                case AgentPartition when partition.Value == _options.AgentId:
                    break;
                case AgentPartition:
                    throw new MongoDBConfigurationException(
                        $"The session key is for agent '{partition.Value}', but this store's AgentId is " +
                        $"'{_options.AgentId}'. Use the name the agent is hosted by as AgentId, with one store for each " +
                        "agent, or set MapSessionKey.");
                case CallerPartition when partition.Value.Trim() != partition.Value:
                    // An identity trims its user, so this caller would share the sessions of the one without the spaces.
                    throw new MongoDBConfigurationException(
                        "The session key's 'isolation' partition starts or ends with whitespace. Correct it where the " +
                        "caller's key comes from, or set MapSessionKey.");
                case CallerPartition:
                    user = partition.Value;
                    break;
                default:
                    throw new MongoDBConfigurationException(
                        $"The session key has a partition '{partition.Key}' that this store cannot map to a user. Set " +
                        "MapSessionKey to say whose session such a key means.");
            }
        }

        if (user is null && !_options.AllowSessionsWithoutUser)
        {
            throw new MongoDBConfigurationException(
                "The session key has no 'isolation' partition, so it names no user, and everyone who gives the same " +
                "session id would share the session. Give the host's session store an isolation key, set MapSessionKey, " +
                "or, for an application with one user, set AllowSessionsWithoutUser.");
        }

        return new MongoDBSessionIdentity(key.SessionId, user);
    }

    // A loaded session keeps the conversation it belongs to when that is the same user's; anything else in the stored
    // identity gives way to the caller's.
    private static MongoDBSessionIdentity ConversationOf(AgentSession session, MongoDBSessionIdentity caller)
    {
        MongoDBSessionIdentity? stored;
        try
        {
            stored = session.GetMongoDBIdentity();
        }
        catch (InvalidOperationException)
        {
            return caller;
        }

        return stored is not null && stored.UserId == caller.UserId && stored.TenantId == caller.TenantId
            ? stored
            : caller;
    }

    /// <param name="Identity">What the session was loaded or created by.</param>
    /// <param name="Saves">The saves the stored session may come from: the known one, and any with an unknown outcome.</param>
    /// <param name="ExpiresAt">When the stored session expires.</param>
    /// <param name="IsNew">Whether the session was created here, and no save of it is known to have succeeded.</param>
    private sealed record KnownSession(
        MongoDBSessionIdentity Identity, IReadOnlyList<BsonValue> Saves, DateTimeOffset? ExpiresAt, bool IsNew = false);
}
