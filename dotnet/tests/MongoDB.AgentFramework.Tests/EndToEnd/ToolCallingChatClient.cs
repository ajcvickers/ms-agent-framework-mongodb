using Microsoft.Extensions.AI;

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

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
