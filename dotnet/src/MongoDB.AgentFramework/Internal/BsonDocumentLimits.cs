using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using System.Globalization;

namespace MongoDB.AgentFramework.Internal;

/// <summary>
/// MongoDB's limit on the size of one stored document, and exact measurement of a document against it, so that a write
/// the driver or the server would refuse fails before any server call with a <see cref="MongoDBPersistenceException"/>
/// instead of the driver's raw <see cref="FormatException"/> (R-049).
/// </summary>
internal static class BsonDocumentLimits
{
    /// <summary>
    /// The largest document MongoDB stores, 16 MiB. The limit is inclusive: the driver and the server reject only a
    /// larger document.
    /// </summary>
    public const int MaxDocumentBytes = 16 * 1024 * 1024;

    /// <summary>
    /// The exact size, in bytes, of <paramref name="document"/> serialized as BSON, which is what the driver sends and
    /// the server stores. It does not depend on <see cref="BsonDefaults.MaxDocumentSize"/>.
    /// </summary>
    public static int Measure(BsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        using var stream = new MemoryStream();
        using var writer = new BsonBinaryWriter(
            stream,
            new BsonBinaryWriterSettings { MaxDocumentSize = int.MaxValue });
        BsonDocumentSerializer.Instance.Serialize(BsonSerializationContext.CreateRoot(writer), document);
        writer.Flush();
        return checked((int)stream.Length);
    }

    /// <summary>
    /// The exact size, in bytes, of <paramref name="document"/> with the <paramref name="tail"/> elements set on it (added,
    /// or replacing an element of the same name). The document is not modified. Use it to measure a document before
    /// fields that are set later (fixed-width ones, such as an Int64 or a DateTime) have their real values, by passing
    /// placeholders of the same BSON types.
    /// </summary>
    public static int MeasureWith(BsonDocument document, IEnumerable<BsonElement> tail)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(tail);
        var probe = new BsonDocument(document.Elements);
        foreach (BsonElement element in tail)
        {
            probe.Set(element.Name, element.Value);
        }

        return Measure(probe);
    }

    /// <summary>
    /// The exception for a document over <see cref="MaxDocumentBytes"/>. Its message names the measured size and the
    /// limit and never the content.
    /// </summary>
    /// <param name="what">What would have been stored, as the start of a sentence ("A History message").</param>
    /// <param name="size">The measured size of the document, in bytes.</param>
    /// <param name="innerException">The driver's failure, when the driver rejected the document.</param>
    /// <param name="remedy">What the application can do about it, as whole sentences.</param>
    public static MongoDBPersistenceException Oversized(
        string what, long size, Exception? innerException = null, string? remedy = null)
    {
        string message = string.Format(
            CultureInfo.InvariantCulture,
            "{0} would be a {1:N0}-byte document, over MongoDB's document size limit of {2:N0} bytes (16 MiB). " +
            "Nothing was written. Sizes are serialized document bytes, not characters: a character can take more than " +
            "one byte (an emoji takes at least 4).",
            what,
            size,
            MaxDocumentBytes);
        message = remedy is null ? message : message + " " + remedy;
        return innerException is null
            ? new MongoDBPersistenceException(message)
            : new MongoDBPersistenceException(message, innerException);
    }
}
