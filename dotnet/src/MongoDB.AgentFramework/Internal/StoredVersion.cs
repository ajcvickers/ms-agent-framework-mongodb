using System.Globalization;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Internal;

/// <summary>
/// The rule for <c>schema_version</c>. It is raised only when older packages can no longer read a document correctly; a new
/// field does not need it, because readers ignore fields they do not know. A document of another version is not read, but
/// it can be deleted, cleared and replaced.
/// </summary>
internal static class StoredVersion
{
    private const string Field = "schema_version";

    public static bool IsSupported(BsonDocument document, int supported) => Read(document) == supported;

    /// <param name="document">The stored document.</param>
    /// <param name="supported">The version this package reads.</param>
    /// <param name="subject">What was stored, to start the message with.</param>
    /// <param name="remedy">What to do about a document that no package can read any more.</param>
    public static void Require(BsonDocument document, int supported, string subject, string remedy)
    {
        if (!IsSupported(document, supported))
        {
            throw Unsupported(document, supported, subject, remedy);
        }
    }

    public static MongoDBMappingException Unsupported(BsonDocument document, int supported, string subject, string remedy)
    {
        string reads = $"this version of MongoDB.AgentFramework reads {supported.ToString(CultureInfo.InvariantCulture)}";
        if (Read(document) is not { } stored)
        {
            return new($"{subject} has no valid {Field}; {reads}. {remedy}");
        }

        string found = $"{subject} has {Field} {stored.ToString(CultureInfo.InvariantCulture)}, but {reads}.";
        return stored > supported
            ? new($"{found} A newer version of the package wrote it: update the package.")
            : new($"{found} An older version of the package wrote it, and there is no migration. {remedy}");
    }

    private static int? Read(BsonDocument document) =>
        document.TryGetValue(Field, out BsonValue version) && version.IsInt32 ? version.AsInt32 : null;
}
