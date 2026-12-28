#pragma warning disable MAAI001 // AgentSessionStoreKey is an evaluation-purposes-only API in this package version.

using Microsoft.Agents.AI;
using MongoDB.AgentFramework.Internal;

namespace MongoDB.AgentFramework;

/// <summary>
/// Authorization scope and TTL/deadline options for <see cref="MongoDBAgentSessionStore"/>. The user and tenant
/// are not here: every call takes them.
/// </summary>
public sealed class MongoDBAgentSessionStoreOptions
{
    /// <summary>Gets or sets the collection that holds the sessions.</summary>
    public string CollectionName { get; set; } = "agent_sessions";

    /// <summary>Gets or sets the required application authorization identifier.</summary>
    public string? ApplicationId { get; set; }

    /// <summary>
    /// Gets or sets the required agent authorization identifier. In a web host of the framework, it is the name the agent is hosted
    /// by, and every agent needs a store of its own: the store refuses a session of another agent.
    /// </summary>
    public string? AgentId { get; set; }

    /// <summary>
    /// Gets or sets the default TTL applied when a caller does not pass an explicit <c>expiresAt</c> to
    /// <see cref="MongoDBAgentSessionStore.CreateAsync"/> or <see cref="MongoDBAgentSessionStore.SetAsync"/>.
    /// Sessions written without any expiration (neither this default nor an explicit value) never expire.
    /// </summary>
    public TimeSpan? Retention { get; set; }

    /// <summary>
    /// Gets or sets the deadline of a whole read, one minute by default. Set it to <see langword="null"/> for none.
    /// </summary>
    public TimeSpan? RetrievalTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Gets or sets the deadline of a whole write, one minute by default. Set it to <see langword="null"/> for none. A write
    /// that passes it may still have been committed.
    /// </summary>
    public TimeSpan? PersistenceTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Gets or sets a function that says whose session an Agent Framework host's key means, or <see langword="null"/> for the
    /// default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only the methods of <see cref="AgentSessionStore"/> use it. By default the key's <c>isolation</c> partition, the
    /// caller's isolation key, is the user, and there is no tenant. An <c>agentId</c> partition must be equal to
    /// <see cref="AgentId"/>, and any other partition is an error. A key with no <c>isolation</c> partition is an error
    /// too, unless <see cref="AllowSessionsWithoutUser"/> is set.
    /// </para>
    /// <para>
    /// Set it when an isolation key says more than the user, a tenant for example, or when the host adds partitions of its
    /// own. It replaces the default completely: two keys that must not share a session have to give different identities.
    /// </para>
    /// </remarks>
    public Func<AgentSessionStoreKey, MongoDBSessionIdentity>? MapSessionKey { get; set; }

    /// <summary>
    /// Gets or sets whether a host's key without an <c>isolation</c> partition is accepted as a session with no user.
    /// </summary>
    /// <remarks>
    /// Set it only when the application has one user, or when session ids can't be guessed or chosen by callers: everyone
    /// who gives the same session id gets the same session. It is off by default because a host that does not apply its
    /// session isolation settings sends such keys. <see cref="MapSessionKey"/> replaces this check.
    /// </remarks>
    public bool AllowSessionsWithoutUser { get; set; }

    /// <summary>
    /// Gets or sets where large files in a session are kept, such as <c>new MongoDBGridFSAttachments(database)</c>.
    /// <see langword="null"/> by default: a session with all its files is one document of at most 16 MiB.
    /// </summary>
    /// <remarks>
    /// A file is a base64 data URI anywhere in the session's JSON, which is how Agent Framework writes the files of messages.
    /// A loaded session is the session that was saved. A file that is no longer in the
    /// store is replaced by a text that says so.
    /// </remarks>
    public MongoDBAttachmentStore? Attachments { get; set; }

    /// <summary>
    /// Gets or sets the size up to which a file stays in the session when <see cref="Attachments"/> is set, 1 MiB by
    /// default. Smaller files are moved too when there are so many that the session would not fit its document.
    /// </summary>
    public int MaxInlineAttachmentBytes { get; set; } = 1024 * 1024;

    /// <summary>Validates configuration without contacting MongoDB.</summary>
    internal void Validate()
    {
        OptionChecks.RequireText(ApplicationId, nameof(ApplicationId));
        OptionChecks.RequireText(AgentId, nameof(AgentId));
        if (MaxInlineAttachmentBytes < 0)
        {
            throw new MongoDBConfigurationException("MaxInlineAttachmentBytes cannot be negative.");
        }

        OptionChecks.RequirePositive(Retention, nameof(Retention));
        OptionChecks.RequirePositive(RetrievalTimeout, nameof(RetrievalTimeout));
        OptionChecks.RequirePositive(PersistenceTimeout, nameof(PersistenceTimeout));
    }

    /// <summary>Validates the options and takes a snapshot, so that later changes have no effect.</summary>
    internal MongoDBAgentSessionStoreOptions Copy()
    {
        Validate();
        return new MongoDBAgentSessionStoreOptions
        {
            CollectionName = CollectionName,
            ApplicationId = ApplicationId!.Trim(),
            AgentId = AgentId!.Trim(),
            Retention = Retention,
            RetrievalTimeout = RetrievalTimeout,
            PersistenceTimeout = PersistenceTimeout,
            Attachments = Attachments,
            MaxInlineAttachmentBytes = MaxInlineAttachmentBytes,
            MapSessionKey = MapSessionKey,
            AllowSessionsWithoutUser = AllowSessionsWithoutUser,
        };
    }
}
