using System.Globalization;
using System.Text.Json;

namespace MongoDB.AgentFramework.Internal;

/// <summary>
/// Takes the large files out of a message's JSON and puts them back. A file there is a base64 data URI in some string, at
/// whatever depth: a message's content, a tool's result. The string is emptied, and where it was is kept beside the
/// message, not in it, so nothing a user or a model writes can pass for a reference to a file.
/// </summary>
internal static class AttachmentPayload
{
    // Files under the inline size that together would still not fit a document are taken out too, largest first, until
    // what stays is no longer than this.
    private const int MaxInlineCharacters = 8 * 1024 * 1024;

    private const string Prefix = "data:";
    private const string Marker = ";base64,";

    /// <summary>A file taken out of a message.</summary>
    /// <param name="Path">Where it was, as a JSON pointer.</param>
    /// <param name="MediaType">What the data URI says it is.</param>
    /// <param name="Content">The file.</param>
    internal sealed record Attachment(string Path, string MediaType, byte[] Content);

    /// <summary>A file to put back; <see cref="Content"/> is null when it is gone.</summary>
    internal sealed record Restored(string MediaType, byte[]? Content);

    public static (byte[] Json, IReadOnlyList<Attachment> Files) TakeOut(byte[] json, int maxInlineBytes)
    {
        try
        {
            using JsonDocument parsed = JsonDocument.Parse(json, JsonPayload.ReadOptions);
            var uris = new List<(string Path, string Uri, int Start)>();
            // With a name twice in one object a path would not say which value it means.
            if (!Find(parsed.RootElement, string.Empty, uris))
            {
                return (json, []);
            }

            long inline = uris.Sum(static found => (long)found.Uri.Length);
            var files = new Dictionary<string, Attachment>(StringComparer.Ordinal);
            foreach ((string path, string uri, int start) in uris.OrderByDescending(static found => found.Uri.Length))
            {
                if (DecodedLength(uri, start) <= maxInlineBytes && inline <= MaxInlineCharacters)
                {
                    continue;
                }

                if (Decode(uri, start) is { } content)
                {
                    files[path] = new Attachment(path, uri.Substring(Prefix.Length, start - Marker.Length - Prefix.Length), content);
                    inline -= uri.Length;
                }
            }

            if (files.Count == 0)
            {
                return (json, []);
            }

            byte[] stripped = Rewrite(parsed.RootElement, (writer, element, path) =>
            {
                if (element.ValueKind != JsonValueKind.String || !files.ContainsKey(path))
                {
                    return false;
                }

                writer.WriteStringValue(string.Empty);
                return true;
            });
            return (stripped, [.. files.Values]);
        }
        catch (InvalidOperationException)
        {
            // Half of a surrogate pair somewhere: the message is stored as it is.
            return (json, []);
        }
    }

    /// <exception cref="FormatException">The message has no string at one of the paths.</exception>
    public static byte[] PutBack(byte[] json, IReadOnlyDictionary<string, Restored> files)
    {
        using JsonDocument parsed = JsonDocument.Parse(json, JsonPayload.ReadOptions);
        var used = new HashSet<string>(StringComparer.Ordinal);
        byte[] restored = Rewrite(parsed.RootElement, (writer, element, path) =>
        {
            // A data content whose file is gone cannot stay: it would be a content without any.
            if (element.ValueKind == JsonValueKind.Object &&
                files.TryGetValue(path + "/uri", out Restored? inside) &&
                inside.Content is null &&
                element.TryGetProperty("$type", out JsonElement type) &&
                type.ValueKind == JsonValueKind.String &&
                type.ValueEquals("data"))
            {
                // The note takes the place of the whole content, and so of any other file in it.
                used.UnionWith(files.Keys.Where(file => file.StartsWith(path + "/", StringComparison.Ordinal)));
                writer.WriteStartObject();
                writer.WriteString("$type", "text");
                writer.WriteString("text", Gone(inside.MediaType));
                writer.WriteEndObject();
                return true;
            }

            if (element.ValueKind != JsonValueKind.String || !files.TryGetValue(path, out Restored? file))
            {
                return false;
            }

            used.Add(path);
            writer.WriteStringValue(file.Content is null
                ? Gone(file.MediaType)
                : Prefix + file.MediaType + Marker + Convert.ToBase64String(file.Content));
            return true;
        });
        return used.Count == files.Count
            ? restored
            : throw new FormatException("A stored message does not have the places its attached files belong to.");
    }

    private static string Gone(string mediaType) =>
        $"[A file ({mediaType}) that was attached here is no longer available.]";

    /// <summary>Collects the data URIs; false when an object repeats a name.</summary>
    private static bool Find(JsonElement element, string path, List<(string, string, int)> found)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name) || !Find(property.Value, Child(path, property.Name), found))
                    {
                        return false;
                    }
                }

                break;
            case JsonValueKind.Array:
                int index = 0;
                foreach (JsonElement item in element.EnumerateArray())
                {
                    if (!Find(item, Child(path, index++), found))
                    {
                        return false;
                    }
                }

                break;
            case JsonValueKind.String:
                string text = element.GetString()!;
                if (text.StartsWith(Prefix, StringComparison.Ordinal) &&
                    text.IndexOf(Marker, StringComparison.Ordinal) is var marker and >= 0)
                {
                    found.Add((path, text, marker + Marker.Length));
                }

                break;
        }

        return true;
    }

    private static long DecodedLength(string uri, int start)
    {
        long length = (uri.Length - start) / 4 * 3L;
        for (int i = uri.Length - 1; i >= start && uri[i] == '='; i--)
        {
            length--;
        }

        return length;
    }

    // Null unless encoding the bytes again gives the very same text, so that a message reads back as it was saved.
    private static byte[]? Decode(string uri, int start)
    {
        string encoded = uri.Substring(start);
        try
        {
            byte[] content = Convert.FromBase64String(encoded);
            return string.Equals(Convert.ToBase64String(content), encoded, StringComparison.Ordinal) ? content : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string Child(string path, string name) =>
        path + "/" + name.Replace("~", "~0").Replace("/", "~1");

    private static string Child(string path, int index) => path + "/" + index.ToString(CultureInfo.InvariantCulture);

    private static byte[] Rewrite(JsonElement root, Func<Utf8JsonWriter, JsonElement, string, bool> replace)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, JsonPayload.WriteOptions))
        {
            Write(writer, root, string.Empty, replace);
        }

        return stream.ToArray();
    }

    private static void Write(
        Utf8JsonWriter writer,
        JsonElement element,
        string path,
        Func<Utf8JsonWriter, JsonElement, string, bool> replace)
    {
        if (replace(writer, element, path))
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value, Child(path, property.Name), replace);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                int index = 0;
                foreach (JsonElement item in element.EnumerateArray())
                {
                    Write(writer, item, Child(path, index++), replace);
                }

                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}
