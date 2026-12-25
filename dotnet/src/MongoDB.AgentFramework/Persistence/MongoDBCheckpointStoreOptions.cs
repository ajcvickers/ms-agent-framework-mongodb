using MongoDB.AgentFramework.Internal;

namespace MongoDB.AgentFramework;

/// <summary>
/// Authorization scope and TTL/deadline options for <see cref="MongoDBCheckpointStore"/>. One
/// instance scopes every operation to exactly one workflow definition (and, if configured, one tenant); the
/// <c>sessionId</c> parameter threaded through every <see cref="MongoDBCheckpointStore"/> method is the
/// workflow run/session partition within that scope.
/// </summary>
public sealed class MongoDBCheckpointStoreOptions
{
    /// <summary>Gets or sets the collection that holds the checkpoints.</summary>
    public string CollectionName { get; set; } = "workflow_checkpoints";

    /// <summary>Gets or sets the optional tenant isolation identifier.</summary>
    public string? TenantId { get; set; }

    /// <summary>Gets or sets the required workflow definition identifier.</summary>
    public string? WorkflowId { get; set; }

    /// <summary>
    /// Gets or sets the default TTL applied when a caller does not pass an explicit <c>expiresAt</c> to
    /// <see cref="MongoDBCheckpointStore.SaveCheckpointAsync"/> or when the framework's own
    /// <see cref="MongoDBCheckpointStore.CreateCheckpointAsync"/> hook is invoked (which accepts no expiry
    /// parameter at all). Checkpoints written without any expiration (neither this default nor an explicit
    /// value) never expire. Expiring a checkpoint that is a lineage parent of a still-live checkpoint leaves a
    /// lineage gap; see docs/spec/features/persistence.md.
    /// </summary>
    public TimeSpan? Retention { get; set; }

    /// <summary>Gets or sets the optional complete retrieval/list deadline.</summary>
    public TimeSpan? RetrievalTimeout { get; set; }

    /// <summary>Gets or sets the optional complete save/delete deadline.</summary>
    public TimeSpan? PersistenceTimeout { get; set; }

    /// <summary>Validates configuration without contacting MongoDB.</summary>
    internal void Validate()
    {
        OptionChecks.RequireText(WorkflowId, nameof(WorkflowId));
        if (TenantId is not null)
        {
            OptionChecks.RequireText(TenantId, nameof(TenantId));
        }

        OptionChecks.RequirePositive(Retention, nameof(Retention));
        OptionChecks.RequirePositive(RetrievalTimeout, nameof(RetrievalTimeout));
        OptionChecks.RequirePositive(PersistenceTimeout, nameof(PersistenceTimeout));
    }

    /// <summary>Validates the options and takes a snapshot, so that later changes have no effect.</summary>
    internal MongoDBCheckpointStoreOptions Copy()
    {
        Validate();
        return new MongoDBCheckpointStoreOptions
        {
            CollectionName = CollectionName,
            TenantId = TenantId?.Trim(),
            WorkflowId = WorkflowId!.Trim(),
            Retention = Retention,
            RetrievalTimeout = RetrievalTimeout,
            PersistenceTimeout = PersistenceTimeout,
        };
    }
}
