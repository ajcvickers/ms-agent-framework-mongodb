using MongoDB.AgentFramework.Internal;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.Internal;

public sealed class BsonDocumentLimitsTests
{
    [Fact]
    public void TheLimitIs16MiB() => Assert.Equal(16_777_216, BsonDocumentLimits.MaxDocumentBytes);

    [Fact]
    public void MeasureIsTheSerializedSize()
    {
        var document = new BsonDocument { { "_id", "x" }, { "n", 1L }, { "when", DateTime.UtcNow }, { "s", "\U0001F600" } };

        Assert.Equal(document.ToBson().Length, BsonDocumentLimits.Measure(document));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(127)]
    [InlineData(70_000)]
    public void MeasureWithPayloadIsExactAndLeavesTheDocumentUnchanged(int payloadLength)
    {
        var document = new BsonDocument
        {
            { "_id", new string('f', 64) },
            { "message", new BsonBinaryData(new byte[payloadLength], BsonBinarySubType.Binary) },
            { "sequence", 7L },
            { "session_id", "s" },
        };
        BsonDocument before = document.DeepClone().AsBsonDocument;
        BsonElement[] tail =
        [
            new("sequence", 0L),                           // replaces the element of the same name
            new("created_at", DateTime.UtcNow),
            new("expires_at", DateTime.UtcNow.AddDays(1)),
        ];

        long measured = BsonDocumentLimits.MeasureWithPayload(document, "message", tail);

        BsonDocument expected = document.DeepClone().AsBsonDocument;
        foreach (BsonElement element in tail)
        {
            expected.Set(element.Name, element.Value);
        }

        Assert.Equal(expected.ToBson().Length, measured);
        Assert.Equal(before, document);
    }

    [Fact]
    public void MeasureWithPayloadRejectsANonGenericBinaryPayload()
    {
        var document = new BsonDocument("message", new BsonBinaryData(Guid.NewGuid(), GuidRepresentation.Standard));

        Assert.Throws<ArgumentException>(() => BsonDocumentLimits.MeasureWithPayload(document, "message", []));
    }

    [Fact]
    public void OversizedNamesTheSizeAndTheLimitAndExplainsEscaping()
    {
        var cause = new FormatException("driver");

        MongoDBPersistenceException exception = BsonDocumentLimits.Oversized("A thing", 16_777_217, cause);

        Assert.StartsWith("A thing would be a 16,777,217-byte document", exception.Message, StringComparison.Ordinal);
        Assert.Contains("16,777,216 bytes", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was written", exception.Message, StringComparison.Ordinal);
        Assert.Contains("escaped character", exception.Message, StringComparison.Ordinal);
        Assert.Same(cause, exception.InnerException);
        Assert.Null(BsonDocumentLimits.Oversized("A thing", 1).InnerException);
    }
}
