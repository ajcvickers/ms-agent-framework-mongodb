namespace MongoDB.AgentFramework;

/// <summary>
/// Something that needs indexes in MongoDB before it works. Nothing creates them on its own: an application calls
/// <see cref="EnsureIndexesAsync"/> when it is set up, with an identity that may create indexes.
/// </summary>
public interface IMongoDBIndexSetup
{
    /// <summary>
    /// Creates every index this component needs that is missing, ordinary and search, and the collection if that is
    /// missing too. By default it waits until the search indexes answer queries. It never changes an index that exists:
    /// one that differs from what the options need is an error that says how.
    /// </summary>
    /// <param name="options">How long to wait, and who is told about it. The default waits up to five minutes.</param>
    /// <param name="cancellationToken">Cancels the calls and the wait.</param>
    /// <exception cref="MongoDBIndexException">
    /// An index exists with another definition, or has failed to build. Without a wait also when a search index of that name
    /// is still being deleted (<see cref="MongoDBIndexErrorReason.NotReady"/>).
    /// </exception>
    /// <exception cref="MongoDBUnavailableException">A search index was not ready in time.</exception>
    Task EnsureIndexesAsync(MongoDBIndexSetupOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks that every index this component needs exists, has its definition and answers queries. It changes nothing.
    /// </summary>
    /// <param name="cancellationToken">Cancels the calls.</param>
    /// <exception cref="MongoDBIndexException">An index is missing, differs, has failed or is not ready.</exception>
    Task ValidateIndexesAsync(CancellationToken cancellationToken = default);
}
