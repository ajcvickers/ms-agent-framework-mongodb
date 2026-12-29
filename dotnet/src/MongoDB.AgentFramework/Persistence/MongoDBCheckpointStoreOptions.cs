using MongoDB.AgentFramework.Internal;

namespace MongoDB.AgentFramework;

/// <summary>
/// Authorization scope and TTL/deadline options for <see cref="MongoDBCheckpointStore"/>. One
/// instance scopes every operation to exactly one workflow definition (and, if configured, one tenant and application); the
/// <c>sessionId</c> parameter threaded through every <see cref="MongoDBCheckpointStore"/> method is the
/// workflow run/session partition within that scope.
/// </summary>
public sealed class MongoDBCheckpointStoreOptions
{
    /// <summary>Gets or sets the collection that holds the checkpoints.</summary>
    public string CollectionName { get; set; } = "workflow_checkpoints";

    /// <summary>Gets or sets the optional tenant isolation identifier.</summary>
    public string? TenantId { get; set; }

    /// <summary>
    /// Gets or sets the application whose checkpoints these are. Set it when applications share a database: without it, two
    /// that use the same <see cref="WorkflowId"/> read and delete each other's checkpoints. A store with an application
    /// does not see checkpoints saved without one, nor the other way round.
    /// </summary>
    public string? ApplicationId { get; set; }

    /// <summary>Gets or sets the required workflow definition identifier.</summary>
    public string? WorkflowId { get; set; }

    /// <summary>
    /// Gets or sets how long a checkpoint is kept after it was saved, through the TTL index. Without it checkpoints never
    /// expire. A workflow hosted as an agent goes on from its session's latest checkpoint, and fails for good without it.
    /// So let checkpoints live longer than the session can: longer than the <c>Retention</c> of its session store, if it
    /// has one, and otherwise longer than a user may stay away. Older checkpoints of a session can expire before it does.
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
    /// Gets or sets where large files in a checkpoint are kept, such as <c>new MongoDBGridFSAttachments(database)</c>.
    /// <see langword="null"/> by default: a checkpoint with all its files is one document of at most 16 MiB.
    /// </summary>
    /// <remarks>
    /// A file is a base64 data URI anywhere in the checkpoint's JSON, which is how Agent Framework writes the files of messages.
    /// A loaded checkpoint is the checkpoint that was saved. One that has lost a file
    /// cannot be loaded, because the workflow would go on from a state it was never in.
    /// </remarks>
    public MongoDBAttachmentStore? Attachments { get; set; }

    /// <summary>
    /// Gets or sets the size up to which a file stays in the checkpoint when <see cref="Attachments"/> is set, 1 MiB by
    /// default. Smaller files are moved too when there are so many that the checkpoint would not fit its document.
    /// </summary>
    public int MaxInlineAttachmentBytes { get; set; } = 1024 * 1024;

    /// <summary>Validates configuration without contacting MongoDB.</summary>
    internal void Validate()
    {
        OptionChecks.RequireText(WorkflowId, nameof(WorkflowId));
        if (TenantId is not null)
        {
            OptionChecks.RequireText(TenantId, nameof(TenantId));
        }

        if (ApplicationId is not null)
        {
            OptionChecks.RequireText(ApplicationId, nameof(ApplicationId));
        }

        if (MaxInlineAttachmentBytes < 0)
        {
            throw new MongoDBConfigurationException("MaxInlineAttachmentBytes cannot be negative.");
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
            ApplicationId = ApplicationId?.Trim(),
            WorkflowId = WorkflowId!.Trim(),
            Retention = Retention,
            RetrievalTimeout = RetrievalTimeout,
            PersistenceTimeout = PersistenceTimeout,
            Attachments = Attachments,
            MaxInlineAttachmentBytes = MaxInlineAttachmentBytes,
        };
    }
}
