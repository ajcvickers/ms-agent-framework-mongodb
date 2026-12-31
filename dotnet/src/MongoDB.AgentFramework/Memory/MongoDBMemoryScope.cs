using MongoDB.Bson;

namespace MongoDB.AgentFramework;

/// <summary>Immutable authorization scope for MongoDB semantic Memory.</summary>
/// <remarks>
/// A scope reaches only what it names. Without a user it matches the memories stored without one, not those of every user,
/// and the same goes for the application, the agent and the tenant. <see cref="AnyUser"/>, <see cref="AnyAgent"/> and
/// <see cref="AnyTenant"/> ask for more. The session is different: a scope without one covers every session. Like
/// <see cref="MongoDBSessionIdentity"/>, a scope removes the white space around every value except the session id.
/// A scope has to name an application, an agent or a user before it can be used. A tenant or a session alone is not enough.
/// </remarks>
public sealed class MongoDBMemoryScope
{
    /// <summary>Gets the application identity.</summary>
    public string? ApplicationId
    {
        get;
        init => field = Normalize(value, nameof(ApplicationId));
    }

    /// <summary>Gets the agent identity.</summary>
    public string? AgentId
    {
        get;
        init => field = OnlyWithoutAny(Normalize(value, nameof(AgentId)), AnyAgent, nameof(AnyAgent));
    }

    /// <summary>Gets the user identity.</summary>
    public string? UserId
    {
        get;
        init => field = OnlyWithoutAny(Normalize(value, nameof(UserId)), AnyUser, nameof(AnyUser));
    }

    /// <summary>Gets the optional session restriction.</summary>
    public string? SessionId
    {
        get;
        init => field = NotBlank(value, nameof(SessionId));
    }

    /// <summary>Gets the tenant the other identities belong to.</summary>
    public string? TenantId
    {
        get;
        init => field = OnlyWithoutAny(Normalize(value, nameof(TenantId)), AnyTenant, nameof(AnyTenant));
    }

    /// <summary>
    /// Gets whether the scope covers the memories of every user, and those stored without one. It is for administration, or
    /// memories that users share: nothing can be stored under it.
    /// </summary>
    public bool AnyUser
    {
        get;
        init => field = OnlyWithout(UserId, value, nameof(AnyUser));
    }

    /// <summary>
    /// Gets whether the scope covers the memories of every agent, and those that agents share. Set it to delete everything
    /// about a user when some agents keep their memories to themselves. Nothing can be stored under it.
    /// </summary>
    public bool AnyAgent
    {
        get;
        init => field = OnlyWithout(AgentId, value, nameof(AnyAgent));
    }

    /// <summary>
    /// Gets whether the scope covers the memories of every tenant, and those stored without one. Two tenants can have a user
    /// of the same name, and this reaches both. Nothing can be stored under it.
    /// </summary>
    public bool AnyTenant
    {
        get;
        init => field = OnlyWithout(TenantId, value, nameof(AnyTenant));
    }

    /// <summary>Creates this scope with a different session restriction.</summary>
    public MongoDBMemoryScope WithSession(string? sessionId) =>
        new()
        {
            ApplicationId = ApplicationId,
            AgentId = AgentId,
            UserId = UserId,
            SessionId = sessionId,
            TenantId = TenantId,
            AnyUser = AnyUser,
            AnyAgent = AnyAgent,
            AnyTenant = AnyTenant,
        };

    /// <summary>What a constructor would check if the scope had one that takes the identities.</summary>
    internal void RequireNamed()
    {
        if (ApplicationId is null && AgentId is null && UserId is null)
        {
            throw new ArgumentException(
                $"A {nameof(MongoDBMemoryScope)} needs at least one of {nameof(ApplicationId)}, {nameof(AgentId)} and {nameof(UserId)}.");
        }
    }

    /// <summary>A memory belongs to someone, so it cannot be stored under a scope that covers any of them.</summary>
    internal void RequireStorable()
    {
        RequireNamed();
        string? any = AnyUser ? nameof(AnyUser) : AnyAgent ? nameof(AnyAgent) : AnyTenant ? nameof(AnyTenant) : null;
        if (any is not null)
        {
            throw new ArgumentException($"Memories cannot be stored under a scope with {any}: it only searches, lists and deletes.");
        }
    }

    /// <summary>The filter for the memories this scope reaches.</summary>
    internal BsonDocument ToFilter()
    {
        RequireNamed();
        var filter = new BsonDocument();
        AddIdentity("tenant_id", TenantId, AnyTenant);
        AddIdentity("application_id", ApplicationId, any: false);
        AddIdentity("agent_id", AgentId, AnyAgent);
        AddIdentity("user_id", UserId, AnyUser);
        if (SessionId is not null)
        {
            filter.Add("session_id", SessionId);
        }

        return filter;

        void AddIdentity(string name, string? value, bool any)
        {
            if (value is not null)
            {
                filter.Add(name, value);
            }
            else if (!any)
            {
                filter.Add(name, new BsonDocument("$exists", false));
            }
        }
    }

    /// <summary>The fields a memory stored under this scope has.</summary>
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

    private static bool OnlyWithout(string? identity, bool any, string name) =>
        any && identity is not null
            ? throw new ArgumentException($"{name} contradicts the one the scope names.", name)
            : any;

    // The same check for an initializer that sets them in the other order.
    private static string? OnlyWithoutAny(string? identity, bool any, string name)
    {
        OnlyWithout(identity, any, name);
        return identity;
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
            throw new ArgumentException($"{name} must not be empty.", name);
        }

        return value;
    }
}
