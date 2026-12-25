using MongoDB.Bson;
using MongoDB.Bson.IO;

namespace MongoDB.AgentFramework.Tests.StoredFormat;

/// <summary>
/// Documents as this library stores them, kept in <c>Fixtures/stored</c> as canonical extended JSON, in which an Int32 and
/// an Int64 look different. Databases hold documents like these: when a test over them fails, the stored format has
/// changed, and the change must either still read these files or raise <c>schema_version</c>.
/// </summary>
internal static class StoredFixture
{
    private static readonly JsonWriterSettings Canonical =
        new() { OutputMode = JsonOutputMode.CanonicalExtendedJson, Indent = true, NewLineChars = "\n" };

    public static BsonDocument Read(string name) =>
        BsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "stored", name + ".json")));

    /// <summary>
    /// Compares names, BSON types and values with the file's. A field in <paramref name="varying"/> has another value each
    /// time (a date, a new id), so only its type counts. The order of the outermost fields does not: an upsert leaves it to
    /// the server.
    /// </summary>
    public static void AssertStoredAs(string name, BsonDocument stored, params string[] varying)
    {
        BsonDocument expected = Read(name);
        BsonDocument actual = stored.DeepClone().AsBsonDocument;
        foreach (string field in varying)
        {
            Assert.Equal(expected[field].BsonType, actual[field].BsonType);
            actual[field] = expected[field];
        }

        Assert.Equal(Text(expected), Text(actual));
    }

    private static string Text(BsonDocument document) =>
        new BsonDocument(document.OrderBy(static element => element.Name, StringComparer.Ordinal)).ToJson(Canonical);
}
