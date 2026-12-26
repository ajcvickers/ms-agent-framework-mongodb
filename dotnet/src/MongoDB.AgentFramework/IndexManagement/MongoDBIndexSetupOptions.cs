namespace MongoDB.AgentFramework;

/// <summary>How <see cref="IMongoDBIndexSetup.EnsureIndexesAsync"/> waits for search indexes.</summary>
public sealed class MongoDBIndexSetupOptions
{
    /// <summary>Whether to return only when the search indexes answer queries.</summary>
    public bool WaitUntilReady { get; set; } = true;

    /// <summary>
    /// How long one component waits for all its search indexes. A first index on a small cluster or a new container can
    /// take minutes.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Told when a wait for a search index starts and each time its state changes. Components set up together call it
    /// from several threads.
    /// </summary>
    public IProgress<MongoDBIndexSetupProgress>? Progress { get; set; }
}
