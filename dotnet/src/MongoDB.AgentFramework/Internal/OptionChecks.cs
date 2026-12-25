using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Internal;

/// <summary>Checks that every options type and constructor shares.</summary>
internal static class OptionChecks
{
    public static string RequireText(string? value, string name) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new MongoDBConfigurationException($"{name} must not be empty.")
            : value!;

    public static void RequirePositive(TimeSpan? value, string name)
    {
        if (value is { } duration && duration <= TimeSpan.Zero)
        {
            throw new MongoDBConfigurationException($"{name} must be positive when configured.");
        }
    }

    public static IMongoCollection<BsonDocument> GetCollection(IMongoDatabase database, string? collectionName)
    {
        ArgumentNullException.ThrowIfNull(database);
        return database.GetCollection<BsonDocument>(RequireText(collectionName, "CollectionName"));
    }
}
