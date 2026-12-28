using System.Globalization;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Bson.IO;

namespace BehindTheScenes;

/// <summary>Writes a document as someone wants to read it: indented, with embeddings, files and long texts cut short.</summary>
internal static partial class ReadableJson
{
    private const int LongestText = 300;
    private const int LongestVector = 16;
    private const int LongestDocument = 20_000;

    private static readonly JsonWriterSettings Settings = new() { Indent = true, OutputMode = JsonOutputMode.RelaxedExtendedJson };

    public static string Write(BsonValue value)
    {
        // The driver escapes both halves of an emoji.
        string json = EscapedPair().Replace(Shorten(value).ToJson(Settings), static pair => $"{pair.Groups[1].Value}{Half(pair, 2)}{Half(pair, 3)}");
        return json.Length <= LongestDocument ? json : json[..LongestDocument] + "\n… (cut short)";
    }

    private static BsonValue Shorten(BsonValue value) => value switch
    {
        BsonDocument document => new BsonDocument(document.Select(static element => new BsonElement(element.Name, Shorten(element.Value)))),
        BsonArray { Count: > LongestVector } array when array.All(static item => item.IsNumeric) => $"[{array.Count} numbers]",
        BsonArray array => new BsonArray(array.Select(Shorten)),
        BsonBinaryData { SubType: not (BsonBinarySubType.UuidStandard or BsonBinarySubType.UuidLegacy) } data => $"[{data.Bytes.Length} bytes]",
        BsonString { Value.Length: > LongestText } text => $"{Start(text.Value)}… ({text.Value.Length} characters)",
        _ => value,
    };

    private static string Start(string text) => text[..(char.IsHighSurrogate(text[LongestText - 1]) ? LongestText - 1 : LongestText)];

    private static char Half(Match pair, int group) => (char)int.Parse(pair.Groups[group].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    // Not after an escaped backslash: then the text itself has these letters.
    [GeneratedRegex(@"(?<!\\)((?:\\\\)*)\\u(d[89ab][0-9a-f]{2})\\u(d[c-f][0-9a-f]{2})", RegexOptions.IgnoreCase)]
    private static partial Regex EscapedPair();
}
