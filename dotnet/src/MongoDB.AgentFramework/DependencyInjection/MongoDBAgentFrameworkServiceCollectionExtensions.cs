using MongoDB.AgentFramework;
using MongoDB.AgentFramework.Internal;
using MongoDB.Driver;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the MongoDB integrations for Agent Framework.</summary>
public static class MongoDBAgentFrameworkServiceCollectionExtensions
{
    /// <summary>
    /// Starts registering MongoDB components that keep their data in <paramref name="databaseName"/> of the registered
    /// <see cref="IMongoClient"/>.
    /// </summary>
    /// <param name="services">The services to add to.</param>
    /// <param name="databaseName">The database the components use.</param>
    /// <returns>A builder that adds the components.</returns>
    public static MongoDBAgentFrameworkBuilder AddMongoDBAgentFramework(
        this IServiceCollection services, string databaseName)
    {
        ArgumentNullException.ThrowIfNull(services);
        OptionChecks.RequireArgument(databaseName, nameof(databaseName));
        return services.AddMongoDBAgentFramework(
            provider => provider.GetRequiredService<IMongoClient>().GetDatabase(databaseName));
    }

    /// <summary>Starts registering MongoDB components that use the database <paramref name="database"/> returns.</summary>
    /// <param name="services">The services to add to.</param>
    /// <param name="database">Gives the database, once for each component.</param>
    /// <returns>A builder that adds the components.</returns>
    public static MongoDBAgentFrameworkBuilder AddMongoDBAgentFramework(
        this IServiceCollection services, Func<IServiceProvider, IMongoDatabase> database)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(database);
        services.AddOptions();
        return new MongoDBAgentFrameworkBuilder(services, database);
    }
}
