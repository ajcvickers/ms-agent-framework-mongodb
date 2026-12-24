namespace MongoDB.AgentFramework;

/// <summary>Immutable authorization scope for MongoDB semantic Memory.</summary>
/// <remarks>
/// A value that is <see langword="null"/> does not restrict anything: a scope without a tenant reaches the memories of
/// every tenant, and one without a user those of every user. Like <see cref="MongoDBSessionIdentity"/>, a scope removes the
/// white space around every value except the session id.
/// </remarks>
public sealed class MongoDBMemoryScope
{
    /// <summary>
    /// Creates a scope with at least one durable application, agent, or user identity. A tenant or session alone is not
    /// enough.
    /// </summary>
    public MongoDBMemoryScope(
        string? applicationId = null,
        string? agentId = null,
        string? userId = null,
        string? sessionId = null,
        string? tenantId = null)
    {
        ApplicationId = Normalize(applicationId, nameof(applicationId));
        AgentId = Normalize(agentId, nameof(agentId));
        UserId = Normalize(userId, nameof(userId));
        SessionId = NotBlank(sessionId, nameof(sessionId));
        TenantId = Normalize(tenantId, nameof(tenantId));
        if (ApplicationId is null && AgentId is null && UserId is null)
        {
            throw new MongoDBConfigurationException(
                "At least one of applicationId, agentId, or userId is required.");
        }
    }

    /// <summary>Gets the application identity.</summary>
    public string? ApplicationId { get; }

    /// <summary>Gets the agent identity.</summary>
    public string? AgentId { get; }

    /// <summary>Gets the user identity.</summary>
    public string? UserId { get; }

    /// <summary>Gets the optional session restriction.</summary>
    public string? SessionId { get; }

    /// <summary>Gets the tenant the other identities belong to.</summary>
    public string? TenantId { get; }

    /// <summary>
    /// True to match only memories stored without a tenant, or without an agent, when this scope has none. The default scopes
    /// set it: an application that forgets a tenant finds nothing of any tenant's instead of everything, and an agent that
    /// shares its memories does not read those another agent keeps to itself.
    /// </summary>
    internal bool MissingMatchesOnlyMissing { get; init; }

    /// <summary>Creates this scope with a different session restriction.</summary>
    public MongoDBMemoryScope WithSession(string? sessionId) =>
        new(ApplicationId, AgentId, UserId, sessionId, TenantId) { MissingMatchesOnlyMissing = MissingMatchesOnlyMissing };

    internal IReadOnlyDictionary<string, string> ToFields()
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        Add(fields, "tenant_id", TenantId);
        Add(fields, "application_id", ApplicationId);
        Add(fields, "agent_id", AgentId);
        Add(fields, "user_id", UserId);
        Add(fields, "session_id", SessionId);
        return fields;
    }

    private static void Add(Dictionary<string, string> fields, string name, string? value)
    {
        if (value is not null)
        {
            fields.Add(name, value);
        }
    }

    private static string? Normalize(string? value, string name) => NotBlank(value, name)?.Trim();

    private static string? NotBlank(string? value, string name)
    {
        if (value is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new MongoDBConfigurationException($"{name} must not be empty.");
        }

        return value;
    }
}
