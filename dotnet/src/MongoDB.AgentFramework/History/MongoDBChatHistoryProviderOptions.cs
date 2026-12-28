using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Internal;

namespace MongoDB.AgentFramework;

/// <summary>
/// Authorization, filtering, loading, and retention options of <see cref="MongoDBChatHistoryProvider"/>. The session, its user and its tenant are not here:
/// they come from the <see cref="MongoDBSessionIdentity"/> on the session.
/// </summary>
public sealed class MongoDBChatHistoryProviderOptions
{
    /// <summary>Gets or sets the collection that holds the messages.</summary>
    public string CollectionName { get; set; } = "agent_chat_history";

    /// <summary>Gets or sets the required application authorization identifier.</summary>
    public string? ApplicationId { get; set; }

    /// <summary>Gets or sets the required agent authorization identifier.</summary>
    public string? AgentId { get; set; }

    /// <summary>Gets or sets the maximum number of latest messages loaded.</summary>
    public int MaxMessages { get; set; } = 100;

    /// <summary>Gets or sets the optional maximum age of loaded messages.</summary>
    public TimeSpan? MaxAge { get; set; }

    /// <summary>Gets or sets optional physical retention applied through a TTL index.</summary>
    public TimeSpan? Retention { get; set; }

    /// <summary>
    /// Gets or sets the deadline of a whole read, one minute by default. Set it to <see langword="null"/> for none.
    /// </summary>
    public TimeSpan? RetrievalTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Gets or sets the deadline of a whole save or clear, one minute by default. Set it to <see langword="null"/> for none.
    /// A save that passes it may still have been committed. Clearing a very large session can take longer: it deletes in
    /// batches, and running it again finishes it.
    /// </summary>
    public TimeSpan? PersistenceTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Gets or sets the base-provider filter applied to loaded history.</summary>
    public Func<IEnumerable<ChatMessage>, IEnumerable<ChatMessage>>? ProvideOutputMessageFilter { get; set; }

    /// <summary>
    /// Gets or sets the base-provider filter applied to request messages before storage. When <see langword="null"/>, only
    /// messages whose source type is <c>External</c> are stored. Any other source type is left out: messages
    /// injected by AI context providers (RAG chunks, recalled memories), messages replayed from history, and
    /// messages stamped with a custom source type. A filter set here replaces that default; use
    /// <c>static messages => messages</c> to store everything. Direct <c>SaveMessagesAsync</c> calls are not
    /// filtered.
    /// </summary>
    public Func<IEnumerable<ChatMessage>, IEnumerable<ChatMessage>>? StorageInputRequestMessageFilter { get; set; }

    /// <summary>Gets or sets the base-provider filter applied to response messages before storage.</summary>
    public Func<IEnumerable<ChatMessage>, IEnumerable<ChatMessage>>? StorageInputResponseMessageFilter { get; set; }

    /// <summary>
    /// Gets or sets whether to act on the identity of a session that was restored from stored state, without the
    /// application setting it again. <see langword="false"/> by default: whoever wrote that state chose the user and tenant,
    /// so the run is refused. Turn it on only when nobody else can write where your sessions and workflow checkpoints are
    /// kept. A session that <see cref="MongoDBAgentSessionStore"/> loads needs no setting.
    /// </summary>
    public bool TrustStoredIdentity { get; set; }

    /// <summary>
    /// Gets or sets where large files of messages are kept, such as <c>new MongoDBGridFSAttachments(database)</c>.
    /// <see langword="null"/> by default: a file stays in its message, a message is one document of at most 16 MiB, and a
    /// run whose request holds more than that fails before the model is called.
    /// </summary>
    /// <remarks>
    /// A loaded message is the message that was saved, so the application and the model see no difference. A file that
    /// is no longer in the store is replaced by a text that says so.
    /// </remarks>
    public MongoDBAttachmentStore? Attachments { get; set; }

    /// <summary>
    /// Gets or sets the size up to which a file stays in its message when <see cref="Attachments"/> is set, 1 MiB by
    /// default. Smaller files are moved too when a message holds so many that it would not fit its document.
    /// </summary>
    public int MaxInlineAttachmentBytes { get; set; } = 1024 * 1024;

    /// <summary>Validates configuration without contacting MongoDB.</summary>
    internal void Validate()
    {
        OptionChecks.RequireText(ApplicationId, nameof(ApplicationId));
        OptionChecks.RequireText(AgentId, nameof(AgentId));
        if (MaxMessages is < 1 or > 10_000)
        {
            throw new MongoDBConfigurationException("MaxMessages must be between 1 and 10000.");
        }

        if (MaxInlineAttachmentBytes < 0)
        {
            throw new MongoDBConfigurationException("MaxInlineAttachmentBytes cannot be negative.");
        }

        OptionChecks.RequirePositive(MaxAge, nameof(MaxAge));
        OptionChecks.RequirePositive(Retention, nameof(Retention));
        OptionChecks.RequirePositive(RetrievalTimeout, nameof(RetrievalTimeout));
        OptionChecks.RequirePositive(PersistenceTimeout, nameof(PersistenceTimeout));
    }

    /// <summary>Validates the options and takes a snapshot, so that later changes have no effect.</summary>
    internal MongoDBChatHistoryProviderOptions Copy()
    {
        Validate();
        return new MongoDBChatHistoryProviderOptions
        {
            CollectionName = CollectionName,
            ApplicationId = ApplicationId!.Trim(),
            AgentId = AgentId!.Trim(),
            MaxMessages = MaxMessages,
            MaxAge = MaxAge,
            Retention = Retention,
            RetrievalTimeout = RetrievalTimeout,
            PersistenceTimeout = PersistenceTimeout,
            ProvideOutputMessageFilter = ProvideOutputMessageFilter,
            StorageInputRequestMessageFilter = StorageInputRequestMessageFilter,
            StorageInputResponseMessageFilter = StorageInputResponseMessageFilter,
            TrustStoredIdentity = TrustStoredIdentity,
            Attachments = Attachments,
            MaxInlineAttachmentBytes = MaxInlineAttachmentBytes,
        };
    }
}
