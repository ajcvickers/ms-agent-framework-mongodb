namespace MongoDB.AgentFramework;

/// <summary>
/// Whose conversation a session is: the conversation's id and, when the application has them, its user and tenant.
/// </summary>
/// <remarks>
/// Set it once on the session with <see cref="MongoDBAgentSessionExtensions.SetMongoDBIdentity"/>, or load the session
/// through <see cref="MongoDBAgentSessionStore"/>, which sets it. The History and Memory providers read it from there,
/// so one provider and one agent serve every conversation. The values decide whose data is read and written: take them
/// from the authenticated caller, never from the model or from message content.
/// </remarks>
public sealed record MongoDBSessionIdentity
{
    /// <summary>Creates an identity.</summary>
    /// <param name="sessionId">
    /// The conversation's id. It is opaque and used exactly as given, whitespace and case included.
    /// </param>
    /// <param name="userId">The user the conversation belongs to, or <see langword="null"/>. Trimmed.</param>
    /// <param name="tenantId">The tenant the user belongs to, or <see langword="null"/>. Trimmed.</param>
    /// <exception cref="MongoDBConfigurationException">
    /// A value is empty or only whitespace. A missing user or tenant is <see langword="null"/>, never blank.
    /// </exception>
    public MongoDBSessionIdentity(string sessionId, string? userId = null, string? tenantId = null)
    {
        SessionId = RequireText(sessionId, nameof(sessionId));
        UserId = OptionalText(userId, nameof(userId));
        TenantId = OptionalText(tenantId, nameof(tenantId));
    }

    /// <summary>Gets the conversation's id.</summary>
    public string SessionId { get; }

    /// <summary>Gets the user the conversation belongs to, or <see langword="null"/> when there is none.</summary>
    public string? UserId { get; }

    /// <summary>Gets the tenant the user belongs to, or <see langword="null"/> when there is none.</summary>
    public string? TenantId { get; }

    /// <summary>A user or tenant as it is stored: trimmed, or null when there is none. Blank is a mistake.</summary>
    internal static string? OptionalText(string? value, string name) =>
        value is null ? null : RequireText(value, name).Trim();

    private static string RequireText(string value, string name) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new MongoDBConfigurationException($"{name} must not be empty.")
            : value;
}
