using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using MongoDB.AgentFramework.Tests.Infrastructure;

namespace MongoDB.AgentFramework.Samples.Ingestion.Tests;

/// <summary>
/// Stands in for the server of the chat and embedding models that the samples call: the part of OpenAI's HTTP API that they
/// use, with answers from a script. The samples run as they are, in a process of their own, and everything else is real.
/// </summary>
internal sealed class ModelStandIn : IDisposable
{
    private readonly HttpListener _listener;
    private readonly Func<ModelRequest, ModelReply> _script;

    public ModelStandIn(Func<ModelRequest, ModelReply> script)
    {
        _script = script;
        (_listener, Endpoint) = Listen();
        _ = AcceptAsync();
    }

    public string Endpoint { get; }

    /// <summary>What the chat model was sent, in order.</summary>
    public ConcurrentQueue<ModelRequest> Requests { get; } = new();

    /// <summary>The texts that the embedding model was sent.</summary>
    public ConcurrentQueue<string> Embedded { get; } = new();

    public void Dispose() => _listener.Close();

    // HttpListener cannot choose a free port itself, and another process can take the one found here first.
    private static (HttpListener Listener, string Endpoint) Listen()
    {
        for (int attempt = 0; ; attempt++)
        {
            var probe = new TcpListener(IPAddress.Loopback, port: 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var listener = new HttpListener { Prefixes = { $"http://127.0.0.1:{port}/" } };
            try
            {
                listener.Start();
                return (listener, $"http://127.0.0.1:{port}/v1");
            }
            catch (HttpListenerException) when (attempt < 10)
            {
            }
        }
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            _ = AnswerAsync(context);
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        object body;
        try
        {
            using JsonDocument request = await JsonDocument.ParseAsync(context.Request.InputStream);
            body = context.Request.Url!.AbsolutePath.EndsWith("/embeddings", StringComparison.Ordinal)
                ? Embed(request.RootElement)
                : Complete(ModelRequest.Parse(request.RootElement));
        }
        catch (Exception exception)
        {
            // 400, because the client tries again after a 500. The sample then fails and prints this.
            context.Response.StatusCode = 400;
            body = new { error = new { message = exception.ToString() } };
        }

        context.Response.ContentType = "application/json";
        await using Stream output = context.Response.OutputStream;
        await JsonSerializer.SerializeAsync(output, body);
    }

    private object Complete(ModelRequest request)
    {
        Requests.Enqueue(request);
        ModelReply reply = _script(request);
        object? calls = reply.ToolName is null ? null : new[]
        {
            new
            {
                id = $"call_{Guid.NewGuid():N}",
                type = "function",
                function = new { name = reply.ToolName, arguments = JsonSerializer.Serialize(reply.Arguments) },
            },
        };
        return new
        {
            id = "stand-in",
            @object = "chat.completion",
            created = 1,
            model = "stand-in",
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = calls is null
                        ? (object)new { role = "assistant", content = reply.Text }
                        : new { role = "assistant", tool_calls = calls },
                    finish_reason = calls is null ? "stop" : "tool_calls",
                },
            },
        };
    }

    private object Embed(JsonElement request)
    {
        JsonElement input = request.GetProperty("input");
        string[] texts = input.ValueKind == JsonValueKind.Array
            ? [.. input.EnumerateArray().Select(static text => text.GetString()!)]
            : [input.GetString()!];
        foreach (string text in texts)
        {
            Embedded.Enqueue(text);
        }

        return new
        {
            @object = "list",
            model = "stand-in",
            data = texts.Select(static (text, index) => new
            {
                @object = "embedding",
                index,
                embedding = Convert.ToBase64String(
                    System.Runtime.InteropServices.MemoryMarshal.AsBytes<float>(VoyageStandIn.Embed(text, SampleRun.Dimensions))),
            }),
            usage = new { prompt_tokens = 1, total_tokens = 1 },
        };
    }
}

/// <summary>One request to the chat model.</summary>
internal sealed record ModelRequest(IReadOnlyList<(string Role, string Text)> Messages, IReadOnlyList<string> Tools, string Json)
{
    public (string Role, string Text) Last => Messages[^1];

    /// <summary>Everything the model can read.</summary>
    public string AllText => string.Join('\n', Messages.Select(static message => message.Text));

    public static ModelRequest Parse(JsonElement request) => new(
        [.. request.GetProperty("messages").EnumerateArray().Select(static message => (message.GetProperty("role").GetString()!, TextOf(message)))],
        request.TryGetProperty("tools", out JsonElement tools)
            ? [.. tools.EnumerateArray().Select(static tool => tool.GetProperty("function").GetProperty("name").GetString()!)]
            : [],
        request.GetRawText());

    private static string TextOf(JsonElement message) =>
        !message.TryGetProperty("content", out JsonElement content) ? "" : content.ValueKind switch
        {
            JsonValueKind.String => content.GetString()!,
            JsonValueKind.Array => string.Join('\n', content.EnumerateArray()
                .Select(static part => part.TryGetProperty("text", out JsonElement text) ? text.GetString() : null)),
            _ => "",
        };
}

/// <summary>What the chat model answers: a text or a tool call.</summary>
internal sealed record ModelReply(string? Text, string? ToolName = null, object? Arguments = null)
{
    public static implicit operator ModelReply(string text) => new(text);

    public static ModelReply Call(string tool, object arguments) => new(null, tool, arguments);
}
