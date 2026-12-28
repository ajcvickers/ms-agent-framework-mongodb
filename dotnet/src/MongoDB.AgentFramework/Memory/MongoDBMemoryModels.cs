using Microsoft.Extensions.AI;

namespace MongoDB.AgentFramework;

/// <summary>A scored semantic Memory search result.</summary>
public sealed record MongoDBMemorySearchResult
{
    /// <summary>Gets the identifier of the memory.</summary>
    public required string MemoryId { get; init; }

    /// <summary>Gets the remembered message.</summary>
    public required ChatMessage Message { get; init; }

    /// <summary>Gets the MongoDB-native similarity score; comparable only within one query.</summary>
    public required double Score { get; init; }

    /// <summary>Gets the session the memory was stored under, if any.</summary>
    public string? SessionId { get; init; }
}

/// <summary>One stored memory: what it says and whose it is.</summary>
public sealed record MongoDBMemoryEntry
{
    /// <summary>Gets the identifier of the memory.</summary>
    public required string MemoryId { get; init; }

    /// <summary>Gets the role of the remembered message, or an empty string for a document that has none.</summary>
    public required string Role { get; init; }

    /// <summary>Gets what was remembered, or an empty string for a document that has no text.</summary>
    public required string Text { get; init; }

    /// <summary>Gets the id of the message the memory was stored from, if it had one.</summary>
    public string? MessageId { get; init; }

    /// <summary>Gets when the memory was stored, or the earliest time for a document that does not say.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets the application of the memory's scope, if any.</summary>
    public string? ApplicationId { get; init; }

    /// <summary>Gets the agent of the memory's scope, if any.</summary>
    public string? AgentId { get; init; }

    /// <summary>Gets the user of the memory's scope, if any.</summary>
    public string? UserId { get; init; }

    /// <summary>Gets the session of the memory's scope, if any.</summary>
    public string? SessionId { get; init; }

    /// <summary>Gets the tenant of the memory's scope, if any.</summary>
    public string? TenantId { get; init; }

    /// <summary>Gets when the memory expires, if it does.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }
}

/// <summary>A bounded keyset-paginated page of memories.</summary>
public sealed record MongoDBMemoryPage
{
    /// <summary>Gets the memories of this page.</summary>
    public required IReadOnlyList<MongoDBMemoryEntry> Items { get; init; }

    /// <summary>Gets the token for the next page, or <see langword="null"/> when this is the last page.</summary>
    public string? ContinuationToken { get; init; }
}
