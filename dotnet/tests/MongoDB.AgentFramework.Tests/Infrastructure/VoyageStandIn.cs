using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// Stands in for Voyage AI, the paid service that MongoDB's search service gets embeddings from for an <c>autoEmbed</c>
/// index. Everything else in such a test is real: the server, the index and the search. Each word of a text adds to one
/// dimension, so texts that share words are close, and the same text always has the same embedding.
/// </summary>
/// <remarks>
/// A socket and a few lines of HTTP, because the container calls it by a name that <c>HttpListener</c> would refuse. Also
/// compiled into IngestionSamples.Tests, with <see cref="AtlasLocalFixture"/>, so keep it self-contained.
/// </remarks>
internal sealed class VoyageStandIn : IDisposable
{
    /// <summary>The name a container calls this machine by.</summary>
    public const string HostName = "host.docker.internal";

    private const int DefaultDimensions = 1024;

    private readonly TcpListener _listener;

    public VoyageStandIn()
    {
        // Docker Desktop passes a container's calls on to loopback. On Linux they come in over Docker's own network.
        _listener = new TcpListener(
            RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? IPAddress.Any : IPAddress.Loopback, port: 0);
        _listener.Start();
        _ = AcceptAsync();
    }

    public string Endpoint => $"http://{HostName}:{((IPEndPoint)_listener.LocalEndpoint).Port}/v1/embeddings";

    public void Dispose() => _listener.Stop();

    /// <summary>The embedding of a text: of length 1, with a dimension for each of its words.</summary>
    internal static float[] Embed(string text, int dimensions)
    {
        // Not all zeros, which has no direction, when a text has no words.
        float[] vector = [.. Enumerable.Repeat(0.001f, dimensions)];
        foreach (string word in text.ToLowerInvariant().Split(
            [' ', '\r', '\n', '\t', '.', ',', '?', '!', ':', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            // string.GetHashCode differs between processes.
            uint hash = 2166136261;
            foreach (char letter in word)
            {
                hash = unchecked((hash ^ letter) * 16777619);
            }

            vector[hash % (uint)dimensions] += 1;
        }

        float length = (float)Math.Sqrt(vector.Sum(static value => value * value));
        return [.. vector.Select(value => value / length)];
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is ObjectDisposedException or SocketException or InvalidOperationException)
            {
                return;
            }

            _ = AnswerAsync(client);
        }
    }

    private static async Task AnswerAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var stream = new BufferedStream(client.GetStream());
                while (await ReadBodyAsync(stream).ConfigureAwait(false) is { } request)
                {
                    byte[] body = Respond(request);
                    byte[] head = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n");
                    await stream.WriteAsync(head, 0, head.Length).ConfigureAwait(false);
                    await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                // The search service closed the connection.
            }
            catch (Exception exception)
            {
                // Nobody awaits this, and the test would only see an index that never becomes ready.
                Console.Error.WriteLine($"The Voyage stand-in could not answer: {exception}");
            }
        }
    }

    /// <summary>The body of the next request, or null when the caller has closed the connection.</summary>
    private static async Task<byte[]?> ReadBodyAsync(Stream stream)
    {
        var head = new StringBuilder();
        var one = new byte[1];
        while (!EndsHead(head))
        {
            if (await stream.ReadAsync(one, 0, 1).ConfigureAwait(false) == 0)
            {
                return null;
            }

            head.Append((char)one[0]);
        }

        const string lengthHeader = "content-length:";
        string length = head.ToString().Split('\n')
            .Single(static line => line.StartsWith(lengthHeader, StringComparison.OrdinalIgnoreCase));
        var body = new byte[int.Parse(length.Substring(lengthHeader.Length).Trim())];
        for (int read = 0; read < body.Length;)
        {
            int count = await stream.ReadAsync(body, read, body.Length - read).ConfigureAwait(false);
            if (count == 0)
            {
                return null;
            }

            read += count;
        }

        return body;

        static bool EndsHead(StringBuilder head) =>
            head.Length >= 4 && head[head.Length - 1] == '\n' && head[head.Length - 2] == '\r' && head[head.Length - 3] == '\n';
    }

    private static byte[] Respond(byte[] request)
    {
        using JsonDocument document = JsonDocument.Parse(request);
        JsonElement asked = document.RootElement;
        int dimensions = asked.TryGetProperty("output_dimension", out JsonElement size) && size.ValueKind == JsonValueKind.Number
            ? size.GetInt32()
            : DefaultDimensions;
        bool base64 = asked.TryGetProperty("encoding_format", out JsonElement format) && format.ValueEquals("base64");
        JsonElement input = asked.GetProperty("input");
        string[] texts = input.ValueKind == JsonValueKind.Array
            ? [.. input.EnumerateArray().Select(static text => text.GetString()!)]
            : [input.GetString()!];
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            @object = "list",
            data = texts.Select((text, index) =>
            {
                float[] vector = Embed(text, dimensions);
                return new { @object = "embedding", embedding = base64 ? Bytes(vector) : (object)vector, index };
            }),
            model = asked.GetProperty("model").GetString(),
            usage = new { total_tokens = texts.Length },
        });

        static string Bytes(float[] vector)
        {
            var bytes = new byte[vector.Length * sizeof(float)];
            Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
            return Convert.ToBase64String(bytes);
        }
    }
}
