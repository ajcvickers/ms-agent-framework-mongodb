using Microsoft.Agents.AI;
using MongoDB.Bson;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MongoDB.AgentFramework.Internal;

/// <summary>
/// The framework's JSON (a chat message, a session, a workflow checkpoint) in the form it is stored in (R-052): a
/// document, which people can read and query, when it gives exactly the same JSON back, and otherwise the JSON text as a
/// string. A document holds the same names in the same order, the same text and the same spelling of every number;
/// only whitespace and the choice of escapes may differ, which are not content.
/// </summary>
internal sealed class JsonPayload
{
    /// <summary>
    /// The deepest nesting stored as a document, the payload itself included. MongoDB and the driver stop at 100 levels,
    /// which include the envelope and any command or pipeline stage around it.
    /// </summary>
    internal const int MaxDocumentDepth = 64;

    // JSON longer than this is over the size limit in any form, so converting it would only take memory: an escape such as
    // \u0001 is six bytes for one, and nothing shrinks more.
    private const int MaxConvertedBytes = 6 * BsonDocumentLimits.MaxDocumentBytes;

    // What Utf8JsonWriter allows by default. JsonDocument's default is 64, which would refuse to read back what was saved.
    internal static readonly JsonDocumentOptions ReadOptions = new() { MaxDepth = 1000 };

    // The framework's own escaping, so a message reads back as the bytes its serializer wrote.
    internal static readonly JsonWriterOptions WriteOptions =
        new() { Encoder = AgentAbstractionsJsonUtilities.DefaultOptions.Encoder };

    private BsonString? _text;

    private JsonPayload(byte[] json, BsonDocument? document)
    {
        Json = json;
        Stored = document ?? (BsonValue)Text;
    }

    /// <summary>The UTF-8 JSON this payload was made from.</summary>
    public byte[] Json { get; }

    /// <summary>The value to store: a <see cref="BsonDocument"/>, or <see cref="Text"/>.</summary>
    public BsonValue Stored { get; }

    /// <summary>The JSON text as a string, the form used when a document can't hold the payload.</summary>
    public BsonString Text => _text ??= new BsonString(Encoding.UTF8.GetString(Json));

    /// <exception cref="JsonException">The bytes are not JSON, or are nested too deeply to be read back.</exception>
    public static JsonPayload FromUtf8Json(byte[] json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (json.Length > MaxConvertedBytes)
        {
            return new JsonPayload(json, document: null);   // too large to store, which Fit reports
        }

        using JsonDocument parsed = JsonDocument.Parse(json, ReadOptions);
        try
        {
            // Converting back and comparing is the guarantee; ToBson only has to give up on what BSON can't hold.
            if (parsed.RootElement.ValueKind == JsonValueKind.Object &&
                ToBson(parsed.RootElement, depth: 1) is BsonDocument document &&
                Write(document).AsSpan().SequenceEqual(Write(parsed.RootElement)))
            {
                return new JsonPayload(json, document);
            }
        }
        catch (InvalidOperationException)
        {
            // A repeated name, or half of a surrogate pair (which only an escape can spell).
        }

        return new JsonPayload(json, document: null);
    }

    /// <summary>The UTF-8 JSON of a stored value.</summary>
    /// <exception cref="FormatException">The value is not one that <see cref="Stored"/> can hold.</exception>
    public static byte[] ReadUtf8Json(BsonValue stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        return stored switch
        {
            BsonString text => Encoding.UTF8.GetBytes(text.Value),
            BsonDocument document => Write(document),
            _ => throw new FormatException($"A stored payload is a document or JSON text, not {stored.BsonType}."),
        };
    }

    /// <summary>The JSON of a stored value, detached from it.</summary>
    /// <exception cref="FormatException">The value is not one that <see cref="Stored"/> can hold.</exception>
    /// <exception cref="JsonException">The stored text is not JSON.</exception>
    public static JsonElement ReadElement(BsonValue stored) => ReadElement(ReadUtf8Json(stored));

    /// <summary>The element that UTF-8 JSON holds.</summary>
    /// <exception cref="JsonException">The bytes are not JSON.</exception>
    public static JsonElement ReadElement(byte[] json)
    {
        using JsonDocument parsed = JsonDocument.Parse(json, ReadOptions);
        return parsed.RootElement.Clone();
    }

    /// <summary>
    /// Whether two stored values hold the same content, in either form. Compared as JSON, because BSON compares numbers
    /// by value (<c>1.5</c> equals <c>1.50</c>). A value that can't be read is not the same as any other.
    /// </summary>
    public static bool SameContent(BsonValue first, BsonValue second)
    {
        try
        {
            return SameContent(first, ReadUtf8Json(second));
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return false;
        }
    }

    /// <summary>Whether a stored value holds the content of the JSON.</summary>
    public static bool SameContent(BsonValue stored, byte[] json)
    {
        try
        {
            return Normalize(ReadUtf8Json(stored)).AsSpan().SequenceEqual(Normalize(json));
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return false;
        }
    }

    /// <summary>A hash that JSON of the same content has too (see <see cref="SameContent(BsonValue, byte[])"/>).</summary>
    public static string ContentHash(byte[] json) =>
        Convert.ToHexString(SHA256.HashData(Normalize(json))).ToLowerInvariant();

    /// <summary>
    /// Measures <paramref name="document"/>, which holds <see cref="Stored"/> in <paramref name="field"/>, with the
    /// <paramref name="tail"/> elements set on it (they are not left on it). A payload can be larger as a document than
    /// as text (arrays of numbers are), so one that doesn't fit is replaced by <see cref="Text"/> when that is smaller.
    /// </summary>
    /// <returns>The size in bytes, which is over the limit when the payload fits in neither form.</returns>
    public long Fit(BsonDocument document, string field, IReadOnlyCollection<BsonElement> tail)
    {
        long size = BsonDocumentLimits.MeasureWith(document, tail);
        if (size <= BsonDocumentLimits.MaxDocumentBytes || !document[field].IsBsonDocument)
        {
            return size;
        }

        long textSize = BsonDocumentLimits.MeasureWith(document, [.. tail, new BsonElement(field, Text)]);
        if (textSize >= size)
        {
            return size;
        }

        document[field] = Text;
        return textSize;
    }

    // Null when BSON can't hold the value.
    private static BsonValue? ToBson(JsonElement element, int depth)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object when depth <= MaxDocumentDepth:
                var document = new BsonDocument();
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (property.Name.Contains('\0') || ToBson(property.Value, depth + 1) is not { } value)
                    {
                        return null;
                    }

                    document.Add(property.Name, value);   // throws for a repeated name
                }

                return document;
            case JsonValueKind.Array when depth <= MaxDocumentDepth:
                var array = new BsonArray(element.GetArrayLength());
                foreach (JsonElement item in element.EnumerateArray())
                {
                    if (ToBson(item, depth + 1) is not { } value)
                    {
                        return null;
                    }

                    array.Add(value);
                }

                return array;
            case JsonValueKind.String:
                return new BsonString(element.GetString()!);
            case JsonValueKind.Number:
                return ToNumber(element.GetRawText());
            case JsonValueKind.True:
                return BsonBoolean.True;
            case JsonValueKind.False:
                return BsonBoolean.False;
            case JsonValueKind.Null:
                return BsonNull.Value;
            default:
                return null;
        }
    }

    // The type whose own spelling is the number's. Never a double: how one is spelled depends on the .NET runtime, and a
    // Decimal128 keeps the digits and trailing zeros of the JSON.
    private static BsonValue? ToNumber(string number)
    {
        CultureInfo invariant = CultureInfo.InvariantCulture;
        if (int.TryParse(number, NumberStyles.AllowLeadingSign, invariant, out int int32) &&
            int32.ToString(invariant) == number)
        {
            return new BsonInt32(int32);
        }

        if (long.TryParse(number, NumberStyles.AllowLeadingSign, invariant, out long int64) &&
            int64.ToString(invariant) == number)
        {
            return new BsonInt64(int64);
        }

        return Decimal128.TryParse(number, out Decimal128 decimal128) && Spell(decimal128) == number
            ? new BsonDecimal128(decimal128)
            : null;
    }

    // Numbers below 0.0001 are spelled the way .NET writes a double (1E-05, 2.5E-07), because that is where such numbers
    // come from; Decimal128 itself writes 0.00001 and 2.5E-7. The rest are spelled the same by both.
    private static string Spell(Decimal128 value)
    {
        const string SmallPrefix = "0.0000";
        string text = value.ToString();
        int exponent = text.IndexOf("E-", StringComparison.Ordinal);
        if (exponent >= 0)
        {
            return text.Length == exponent + 3 ? text.Insert(exponent + 2, "0") : text;
        }

        string sign = text[0] == '-' ? "-" : string.Empty;
        string unsigned = text[sign.Length..];
        string digits = unsigned.StartsWith(SmallPrefix, StringComparison.Ordinal) ? unsigned[2..].TrimStart('0') : string.Empty;
        if (digits.Length == 0)
        {
            return text;   // not small, or a zero with decimals
        }

        int places = unsigned.Length - 2 - digits.Length + 1;
        string fraction = digits.Length > 1 ? "." + digits[1..] : string.Empty;
        return $"{sign}{digits[0]}{fraction}E-{places.ToString("00", CultureInfo.InvariantCulture)}";
    }

    private static byte[] Normalize(byte[] json)
    {
        using JsonDocument parsed = JsonDocument.Parse(json, ReadOptions);
        try
        {
            return Write(parsed.RootElement);
        }
        catch (InvalidOperationException)
        {
            return json;   // half of a surrogate pair: compare it as it is spelled
        }
    }

    private static byte[] Write(JsonElement element) => Write(element.WriteTo);

    private static byte[] Write(BsonDocument document) => Write(writer => Write(writer, document));

    private static byte[] Write(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriteOptions))
        {
            write(writer);
        }

        return stream.ToArray();
    }

    private static void Write(Utf8JsonWriter writer, BsonValue value)
    {
        switch (value)
        {
            case BsonDocument document:
                writer.WriteStartObject();
                foreach (BsonElement element in document)
                {
                    writer.WritePropertyName(element.Name);
                    Write(writer, element.Value);
                }

                writer.WriteEndObject();
                break;
            case BsonArray array:
                writer.WriteStartArray();
                foreach (BsonValue item in array)
                {
                    Write(writer, item);
                }

                writer.WriteEndArray();
                break;
            case BsonString text:
                writer.WriteStringValue(text.Value);
                break;
            case BsonInt32 number:
                writer.WriteNumberValue(number.Value);
                break;
            case BsonInt64 number:
                writer.WriteNumberValue(number.Value);
                break;
            case BsonDecimal128 { Value: var number } when !Decimal128.IsNaN(number) && !Decimal128.IsInfinity(number):
                writer.WriteRawValue(Spell(number));
                break;
            case BsonDouble { Value: var number } when !double.IsNaN(number) && !double.IsInfinity(number):
                writer.WriteNumberValue(number);   // never stored by this class, but by someone who edits the document
                break;
            case BsonBoolean flag:
                writer.WriteBooleanValue(flag.Value);
                break;
            case BsonNull:
                writer.WriteNullValue();
                break;
            default:
                throw new FormatException($"A stored payload contains a value that is not JSON ({value.BsonType}).");
        }
    }
}
