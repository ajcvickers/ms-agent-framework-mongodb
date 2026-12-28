using MongoDB.Bson;
using MongoDB.Bson.IO;

namespace BehindTheScenes;

/// <summary>Writes a document as someone wants to read it: indented, with embeddings, files and long texts cut short.</summary>
internal static class ReadableJson
{
    private const int LongestText = 300;
    private const int LongestVector = 16;
    private const int LongestDocument = 20_000;

    private static readonly JsonWriterSettings Settings = new() { Indent = true, OutputMode = JsonOutputMode.RelaxedExtendedJson };

    public static string Write(BsonValue value)
    {
        string json = Shorten(value).ToJson(Settings);
        return json.Length <= LongestDocument ? json : json[..LongestDocument] + "\n… (cut short)";
    }

    private static BsonValue Shorten(BsonValue value) => value switch
    {
        BsonDocument document => new BsonDocument(document.Select(static element => new BsonElement(element.Name, Shorten(element.Value)))),
        BsonArray { Count: > LongestVector } array when array.All(static item => item.IsNumeric) => $"[{array.Count} numbers]",
        BsonArray array => new BsonArray(array.Select(Shorten)),
        BsonBinaryData { SubType: not (BsonBinarySubType.UuidStandard or BsonBinarySubType.UuidLegacy) } data => $"[{data.Bytes.Length} bytes]",
        BsonString { Value.Length: > LongestText } text => $"{text.Value[..LongestText]}… ({text.Value.Length} characters)",
        _ => value,
    };
}
