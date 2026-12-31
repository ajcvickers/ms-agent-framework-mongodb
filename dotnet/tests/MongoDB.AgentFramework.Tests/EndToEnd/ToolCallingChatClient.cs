using Microsoft.Extensions.AI;
using System.Runtime.CompilerServices;

namespace MongoDB.AgentFramework.Tests.EndToEnd;

/// <summary>A scripted model that calls one tool, and answers once it has the result.</summary>
internal sealed class ToolCallingChatClient(string toolName, string reply) : IChatClient
{
    public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Requests.Add([.. messages]);
        AIContent content = Requests[^1][^1].Role == ChatRole.Tool
            ? new TextContent(reply)
            : new FunctionCallContent("call-1", toolName, new Dictionary<string, object?> { ["userQuestion"] = "blue widgets" });
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [content])));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (ChatResponseUpdate update in
            (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
