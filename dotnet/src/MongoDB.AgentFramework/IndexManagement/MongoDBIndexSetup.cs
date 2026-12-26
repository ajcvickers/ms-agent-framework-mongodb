namespace MongoDB.AgentFramework;

/// <summary>Sets up or checks the indexes of several components at once.</summary>
public static class MongoDBIndexSetup
{
    /// <summary>
    /// Calls <see cref="IMongoDBIndexSetup.EnsureIndexesAsync"/> on every component at the same time.
    /// </summary>
    /// <exception cref="AggregateException">More than one component failed. A single failure is thrown as it is.</exception>
    public static Task EnsureIndexesAsync(
        IEnumerable<IMongoDBIndexSetup> components,
        MongoDBIndexSetupOptions? options = null,
        CancellationToken cancellationToken = default) =>
        AllAsync(components, component => component.EnsureIndexesAsync(options, cancellationToken));

    /// <summary>
    /// Calls <see cref="IMongoDBIndexSetup.ValidateIndexesAsync"/> on every component at the same time.
    /// </summary>
    /// <exception cref="AggregateException">More than one component failed. A single failure is thrown as it is.</exception>
    public static Task ValidateIndexesAsync(
        IEnumerable<IMongoDBIndexSetup> components,
        CancellationToken cancellationToken = default) =>
        AllAsync(components, component => component.ValidateIndexesAsync(cancellationToken));

    private static async Task AllAsync(IEnumerable<IMongoDBIndexSetup> components, Func<IMongoDBIndexSetup, Task> call)
    {
        ArgumentNullException.ThrowIfNull(components);
        Task[] calls = [.. components.Select(call)];
        Task all = Task.WhenAll(calls);
        try
        {
            await all.ConfigureAwait(false);
        }
        catch when (all.Exception is { InnerExceptions.Count: > 1 })
        {
            throw all.Exception;
        }
    }
}
