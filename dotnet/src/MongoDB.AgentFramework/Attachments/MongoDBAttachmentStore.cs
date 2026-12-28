namespace MongoDB.AgentFramework;

/// <summary>
/// Keeps the large files of Chat History messages, sessions and workflow checkpoints outside their documents
/// (<see cref="MongoDBChatHistoryProviderOptions.Attachments"/>,
/// <see cref="MongoDBAgentSessionStoreOptions.Attachments"/> and
/// <see cref="MongoDBCheckpointStoreOptions.Attachments"/>). <see cref="MongoDBGridFSAttachments"/> keeps them in GridFS.
/// Derive from this class to keep them elsewhere, such as in a blob service. Several components can share a store.
/// </summary>
/// <remarks>
/// A key is made by the library and names one file. It holds only lowercase hexadecimal digits and one <c>/</c>. All keys
/// of one collection start with the same text, which is what <see cref="ListAsync"/> is asked for.
/// </remarks>
public abstract class MongoDBAttachmentStore
{
    /// <summary>Stores a file under a new key.</summary>
    /// <param name="key">The file's key.</param>
    /// <param name="content">The file.</param>
    /// <param name="mediaType">What the file was said to be, such as <c>image/png</c>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public abstract Task SaveAsync(
        string key, ReadOnlyMemory<byte> content, string mediaType, CancellationToken cancellationToken = default);

    /// <summary>Opens a file to read, or returns <see langword="null"/> when there is none under the key.</summary>
    public abstract Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Deletes a file. Deleting one that is not there is not an error.</summary>
    public abstract Task DeleteAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>The keys that start with <paramref name="keyPrefix"/> of the files stored before <paramref name="savedBefore"/>.</summary>
    public abstract IAsyncEnumerable<string> ListAsync(
        string keyPrefix, DateTimeOffset savedBefore, CancellationToken cancellationToken = default);

    /// <summary>Creates what the store needs before its first file, for the setup call of its component.</summary>
    internal virtual Task EnsureAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Checks what <see cref="EnsureAsync"/> creates, without changing anything.</summary>
    internal virtual Task ValidateAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Removes what uploads that never finished left behind, if the store can tell.</summary>
    internal virtual Task DeleteIncompleteAsync(DateTimeOffset startedBefore, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}
