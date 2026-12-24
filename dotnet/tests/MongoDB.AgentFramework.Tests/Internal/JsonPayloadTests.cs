using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Tests.History;
using MongoDB.Bson;
using System.Text;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.Internal;

/// <summary>
/// A payload is stored as a document that people can read and query, and as its JSON text when a document could not give
/// the same JSON back (R-052).
/// </summary>
public sealed class JsonPayloadTests
{
    [Fact]
    public void AnObjectIsStoredAsADocumentWithNaturalTypes()
    {
        BsonValue stored = Stored(
            """{"text":"héllo","flag":true,"none":null,"list":[1,"two",{"deep":[]}],"int":42,"long":9007199254740993,"amount":489.00}""");

        Assert.Equal(
            new BsonDocument
            {
                { "text", "héllo" },
                { "flag", true },
                { "none", BsonNull.Value },
                { "list", new BsonArray { 1, "two", new BsonDocument("deep", new BsonArray()) } },
                { "int", 42 },
                { "long", 9007199254740993L },
                { "amount", Decimal128.Parse("489.00") },
            },
            stored);
        Assert.Equal(BsonType.Int32, stored["int"].BsonType);
        Assert.Equal(BsonType.Int64, stored["long"].BsonType);
        Assert.Equal(BsonType.Decimal128, stored["amount"].BsonType);
    }

    [Theory]
    [InlineData("0", BsonType.Int32)]
    [InlineData("-2147483648", BsonType.Int32)]
    [InlineData("2147483648", BsonType.Int64)]
    [InlineData("-9223372036854775808", BsonType.Int64)]
    [InlineData("18446744073709551615", BsonType.Decimal128)]
    [InlineData("1.0", BsonType.Decimal128)]
    [InlineData("1.50000", BsonType.Decimal128)]
    [InlineData("-0", BsonType.Decimal128)]
    [InlineData("-0.0", BsonType.Decimal128)]
    [InlineData("0.1", BsonType.Decimal128)]
    [InlineData("0.30000000000000004", BsonType.Decimal128)]
    [InlineData("12345678901234567890.123456789", BsonType.Decimal128)]
    [InlineData("1E+300", BsonType.Decimal128)]
    [InlineData("5E-324", BsonType.Decimal128)]
    [InlineData("0.0001", BsonType.Decimal128)]
    [InlineData("1E-05", BsonType.Decimal128)]                   // how .NET writes a small double
    [InlineData("-1.5E-06", BsonType.Decimal128)]
    [InlineData("2.455E-06", BsonType.Decimal128)]               // .NET Framework spells this double differently
    [InlineData("1.0674369748281221E-06", BsonType.Decimal128)]
    [InlineData("9.999E-07", BsonType.Decimal128)]
    [InlineData("0.000000", BsonType.Decimal128)]
    [InlineData("1.5E+16", BsonType.Decimal128)]
    public void ANumberKeepsItsExactSpelling(string number, BsonType type)
    {
        string json = $$"""{"n":{{number}}}""";

        BsonValue stored = Stored(json);

        Assert.Equal(type, Assert.IsType<BsonDocument>(stored)["n"].BsonType);
        Assert.Equal(json, Read(stored));
    }

    // Whatever double the framework writes reads back exactly, and none of them costs a payload its readable form.
    [Fact]
    public void EveryDoubleTheFrameworkWritesReadsBackExactly()
    {
        var random = new Random(52);
        for (int i = 0; i < 20_000; i++)
        {
            double value = (random.NextDouble() - 0.5) * Math.Pow(10, random.Next(-320, 300));
            string json = JsonSerializer.Serialize(new { n = value });

            BsonValue stored = Stored(json);

            Assert.Equal(json, Read(stored));
            Assert.True(stored.IsBsonDocument, json);
        }
    }

    // Written out, not made by the code under test, so every runtime must read what any other one stored.
    [Theory]
    [InlineData("0.00001", "1E-05")]
    [InlineData("-0.0000024550", "-2.4550E-06")]
    [InlineData("1.0333E-5", "1.0333E-05")]
    [InlineData("1E-7", "1E-07")]
    [InlineData("5E-324", "5E-324")]
    [InlineData("0.00012", "0.00012")]
    [InlineData("0.00000", "0.00000")]
    [InlineData("489.00", "489.00")]
    public void AStoredNumberIsSpelledTheSameOnEveryRuntime(string stored, string json) =>
        Assert.Equal($$"""{"n":{{json}}}""", Read(new BsonDocument("n", Decimal128.Parse(stored))));

    // Someone may edit a document in mongosh, which writes numbers as doubles.
    [Fact]
    public void ADoubleSomeoneElseStoredCanBeRead() =>
        Assert.Equal("""{"a":5,"b":0.5}""", Read(new BsonDocument { { "a", 5.0 }, { "b", 0.5 } }));

    // No escape or number shrinks this much, so it is over the limit in any form; converting it would only take memory.
    [Fact]
    public void JsonFarOverTheLimitIsNotConverted()
    {
        byte[] json = new byte[(6 * BsonDocumentLimits.MaxDocumentBytes) + 1];
        json.AsSpan().Fill((byte)' ');
        json[0] = (byte)'{';
        json[^1] = (byte)'}';

        Assert.IsType<BsonString>(JsonPayload.FromUtf8Json(json).Stored);
    }

    [Theory]
    [InlineData("""{"n":1e300}""")]                              // no BSON number gives this spelling back
    [InlineData("""{"n":0.0000001}""")]
    [InlineData("""{"n":0.00001}""")]                            // a double spells this 1E-05, which is what is read back
    [InlineData("""{"n":1.2345678901234567890123456789012345678}""")]   // more digits than a Decimal128 holds
    [InlineData("""{"n":1E+7000}""")]                            // out of a Decimal128's range
    [InlineData("""{"a":1,"a":2}""")]                            // a document has each name once
    [InlineData("""{"a":{"b":[{"c":1,"c":1}]}}""")]
    [InlineData("""{"a\u0000b":1}""")]                           // a BSON name can't contain a null character
    [InlineData("""{"a":"\ud83d"}""")]                           // half of a surrogate pair has no UTF-8 form
    [InlineData("""{"\ud83d":1}""")]
    [InlineData("[1,2]")]                                        // only an object is a document
    [InlineData("\"text\"")]
    [InlineData("42")]
    [InlineData("null")]
    public void WhatADocumentCannotGiveBackIsStoredAsItsText(string json)
    {
        BsonValue stored = Stored(json);

        Assert.Equal(json, Assert.IsType<BsonString>(stored).Value);
        Assert.Equal(json, Read(stored));
    }

    [Theory]
    [InlineData(64, true)]
    [InlineData(65, false)]
    [InlineData(1000, false)]
    public void DeeplyNestedJsonIsStoredAsItsText(int depth, bool document)
    {
        string json = Nested(depth);

        BsonValue stored = Stored(json);

        Assert.Equal(document, stored.IsBsonDocument);
        Assert.Equal(json, Read(stored));
    }

    [Fact]
    public void ArraysCountTowardsTheDepth()
    {
        string json = """{"a":""" + new string('[', 64) + new string(']', 64) + "}";

        Assert.IsType<BsonString>(Stored(json));
    }

    [Fact]
    public void JsonThatCouldNotBeReadBackIsRejectedWhenItIsSaved()
    {
        Assert.ThrowsAny<JsonException>(() => Stored(Nested(1001)));
        Assert.ThrowsAny<JsonException>(() => Stored("{not json"));
    }

    [Theory]
    [InlineData("""{"$type":"text","$ref":"x","$id":1,"$db":"d","$set":{"a.b":1},"":"empty","_id":7,"_t":"T"}""")]
    [InlineData("""{"z":1,"a":2,"m":{"z":1,"a":2}}""")]
    [InlineData("""{"control":"\u0000 tab\t newline\n quote\u0022 backslash\\"}""")]
    [InlineData("{}")]
    public void NamesOrderAndTextAreKept(string json)
    {
        BsonValue stored = Stored(json);

        Assert.IsType<BsonDocument>(stored);
        using JsonDocument expected = JsonDocument.Parse(json);
        using JsonDocument actual = JsonDocument.Parse(Read(stored));
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement));
        Assert.Equal(
            expected.RootElement.EnumerateObject().Select(p => p.Name),
            actual.RootElement.EnumerateObject().Select(p => p.Name));
    }

    // Whitespace and the choice of escapes are not content, so they don't cost a payload its readable form.
    [Fact]
    public void FormattingAloneDoesNotMakeAPayloadText()
    {
        const string Json = """{ "a" : "\u0041\/\ud83d\ude00" , "b" : [ 1 ] }""";

        BsonValue stored = Stored(Json);

        Assert.Equal(new BsonDocument { { "a", "A/\U0001F600" }, { "b", new BsonArray { 1 } } }, stored);
        Assert.True(JsonPayload.SameContent(stored, Json));
    }

    [Fact]
    public void AMessageReadsBackAsTheFrameworksExactBytes()
    {
        foreach (ChatMessage message in LosslessMessageFixtures.Create())
        {
            byte[] json = LosslessMessageFixtures.ExpectedBytes(message);

            JsonPayload payload = JsonPayload.FromUtf8Json(json);

            Assert.Same(json, payload.Json);
            Assert.Equal(json, JsonPayload.ReadUtf8Json(payload.Stored));
            // "numbers" holds a 28-place decimal, whose spelling no BSON number gives back.
            Assert.Equal(message.MessageId != "numbers", payload.Stored.IsBsonDocument);
        }
    }

    [Fact]
    public void SameContentComparesTheJsonWhateverTheStoredForm()
    {
        JsonPayload payload = Payload("""{"n":1.50,"s":"x"}""");

        Assert.True(JsonPayload.SameContent(payload.Stored, payload.Stored));
        Assert.True(JsonPayload.SameContent(payload.Stored, payload.Text));
        Assert.True(JsonPayload.SameContent(payload.Stored, """{ "n": 1.50, "s": "\u0078" }"""));
        Assert.False(JsonPayload.SameContent(payload.Stored, """{"n":1.5,"s":"x"}"""));
        Assert.False(JsonPayload.SameContent(payload.Stored, new BsonDocument { { "n", Decimal128.Parse("1.5") }, { "s", "x" } }));
        Assert.False(JsonPayload.SameContent(payload.Stored, new BsonDocument { { "n", 1.5 }, { "s", "x" } }));
        Assert.False(JsonPayload.SameContent(payload.Stored, new BsonDocument { { "s", "x" }, { "n", Decimal128.Parse("1.50") } }));
    }

    [Fact]
    public void AnUnreadableValueHasNoSameContent()
    {
        JsonPayload payload = Payload("""{"a":1}""");

        Assert.False(JsonPayload.SameContent(payload.Stored, BsonNull.Value));
        Assert.False(JsonPayload.SameContent(payload.Stored, "{not json"));
        Assert.False(JsonPayload.SameContent(payload.Stored, new BsonBinaryData("""{"a":1}"""u8.ToArray(), BsonBinarySubType.Binary)));
        Assert.False(JsonPayload.SameContent(payload.Stored, new BsonDocument("a", ObjectId.GenerateNewId())));
        Assert.True(JsonPayload.SameContent("""{"a":"\ud83d"}""", """{"a":"\ud83d"}"""));
        Assert.False(JsonPayload.SameContent("""{"a":"\ud83d"}""", """{"a":"\ud83e"}"""));
    }

    public static TheoryData<BsonValue> NotPayloads() =>
    [
        BsonNull.Value,
        new BsonInt32(1),
        new BsonArray { 1 },
        new BsonBinaryData("{}"u8.ToArray(), BsonBinarySubType.Binary),
        new BsonDocument("a", new BsonDateTime(0)),
        new BsonDocument("a", new BsonArray { ObjectId.Empty }),
        new BsonDocument("a", double.NaN),
        new BsonDocument("a", Decimal128.PositiveInfinity),
    ];

    [Theory]
    [MemberData(nameof(NotPayloads), DisableDiscoveryEnumeration = true)]
    public void AStoredValueThatIsNotJsonIsAFormatException(BsonValue stored) =>
        Assert.Throws<FormatException>(() => JsonPayload.ReadUtf8Json(stored));

    [Fact]
    public void FitMeasuresTheDocumentWithItsTailAndLeavesTheTailOut()
    {
        JsonPayload payload = Payload("""{"text":"hello"}""");
        var document = new BsonDocument { { "_id", "x" }, { "message", payload.Stored }, { "sequence", 7L } };
        BsonDocument before = document.DeepClone().AsBsonDocument;
        BsonElement[] tail = [new("sequence", 0L), new("created_at", DateTime.UtcNow)];

        long size = payload.Fit(document, "message", tail);

        BsonDocument expected = before.DeepClone().AsBsonDocument;
        expected["sequence"] = 0L;
        expected["created_at"] = DateTime.UtcNow;
        Assert.Equal(expected.ToBson().Length, size);
        Assert.Equal(before, document);
    }

    // An array of small numbers takes several times more room as a document than as text.
    [Fact]
    public void AnObjectTooLargeAsADocumentIsStoredAsItsTextWhenThatFits()
    {
        string json = """{"v":[""" + string.Join(",", Enumerable.Repeat("1", 2_000_000)) + "]}";
        JsonPayload payload = Payload(json);
        var document = new BsonDocument { { "_id", "x" }, { "message", payload.Stored } };
        Assert.True(BsonDocumentLimits.Measure(document) > BsonDocumentLimits.MaxDocumentBytes);

        long size = payload.Fit(document, "message", []);

        Assert.Equal(json, Assert.IsType<BsonString>(document["message"]).Value);
        Assert.Equal(BsonDocumentLimits.Measure(document), size);
        Assert.True(size <= BsonDocumentLimits.MaxDocumentBytes);
    }

    [Fact]
    public void AnObjectThatFitsInNeitherFormReportsTheSmallerSize()
    {
        string json = """{"text":""" + "\"" + new string('a', BsonDocumentLimits.MaxDocumentBytes) + "\"}";
        JsonPayload payload = Payload(json);
        var document = new BsonDocument { { "_id", "x" }, { "message", payload.Stored } };
        int asDocument = BsonDocumentLimits.Measure(document);
        int asText = BsonDocumentLimits.Measure(new BsonDocument { { "_id", "x" }, { "message", payload.Text } });

        long size = payload.Fit(document, "message", []);

        Assert.Equal(Math.Min(asDocument, asText), size);
        Assert.True(size > BsonDocumentLimits.MaxDocumentBytes);
    }

    private static JsonPayload Payload(string json) => JsonPayload.FromUtf8Json(Encoding.UTF8.GetBytes(json));

    private static BsonValue Stored(string json) => Payload(json).Stored;

    private static string Read(BsonValue stored) => Encoding.UTF8.GetString(JsonPayload.ReadUtf8Json(stored));

    private static string Nested(int depth) =>
        string.Concat(Enumerable.Repeat("""{"a":""", depth - 1)) + "{}" + new string('}', depth - 1);
}
