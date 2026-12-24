#pragma warning disable MAAI001 // AgentSessionStoreKey is an evaluation-purposes-only API in this package version.

using Microsoft.Agents.AI;

namespace MongoDB.AgentFramework;

/// <summary>
/// Immutable authorization scope and TTL/deadline options for <see cref="MongoDBAgentSessionStore"/>. The user and tenant
/// are not here: every call takes them.
/// </summary>
public sealed record MongoDBAgentSessionStoreOptions
{
    /// <summary>Gets the required application authorization identifier.</summary>
    public required string ApplicationId { get; init; }

    /// <summary>
    /// Gets the required agent authorization identifier. In a web host of the framework, it is the name the agent is hosted
    /// by, and every agent needs a store of its own: the hosts of Agent Framework 1.28 do not say which agent a session
    /// belongs to, so agents that share a store there would share sessions. Later ones do, and the store then refuses a session
    /// of another agent.
    /// </summary>
    public required string AgentId { get; init; }

    /// <summary>
    /// Gets the default TTL applied when a caller does not pass an explicit <c>expiresAt</c> to
    /// <see cref="MongoDBAgentSessionStore.CreateAsync"/> or <see cref="MongoDBAgentSessionStore.SetAsync"/>.
    /// Sessions written without any expiration (neither this default nor an explicit value) never expire.
    /// </summary>
    public TimeSpan? DefaultExpiration { get; init; }

    /// <summary>Gets the optional complete retrieval/list deadline.</summary>
    public TimeSpan? RetrievalTimeout { get; init; }

    /// <summary>Gets the optional complete create/set/delete deadline.</summary>
    public TimeSpan? PersistenceTimeout { get; init; }

    /// <summary>
    /// Gets a function that says whose session an Agent Framework host's key means, or <see langword="null"/> for the
    /// default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only the methods of <see cref="AgentSessionStore"/> use it. By default the key's <c>isolation</c> partition, the
    /// caller's isolation key, is the user, and there is no tenant. An <c>agentId</c> partition must be equal to
    /// <see cref="AgentId"/>, and any other partition is an error.
    /// </para>
    /// <para>
    /// Set it when an isolation key says more than the user, a tenant for example, or when the host adds partitions of its
    /// own. It replaces the default completely: two keys that must not share a session have to give different identities.
    /// </para>
    /// </remarks>
    public Func<AgentSessionStoreKey, MongoDBSessionIdentity>? MapSessionKey { get; init; }

    /// <summary>Validates configuration without contacting MongoDB.</summary>
    public void Validate()
    {
        RequireText(ApplicationId, nameof(ApplicationId));
        RequireText(AgentId, nameof(AgentId));
        ValidateDuration(DefaultExpiration, nameof(DefaultExpiration));
        ValidateDuration(RetrievalTimeout, nameof(RetrievalTimeout));
        ValidateDuration(PersistenceTimeout, nameof(PersistenceTimeout));
    }

    internal static string RequireText(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new MongoDBConfigurationException($"{name} must not be empty.");
        }

        return value;
    }

    private static void ValidateDuration(TimeSpan? value, string name)
    {
        if (value is { } duration && duration <= TimeSpan.Zero)
        {
            throw new MongoDBConfigurationException($"{name} must be positive when configured.");
        }
    }
}
