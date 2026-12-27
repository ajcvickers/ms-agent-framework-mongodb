#pragma warning disable MAAI001 // Agent framework evaluation-purposes-only APIs in this package version.

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace MongoDB.AgentFramework;

/// <summary>
/// Tool calls that wait for an approval. History is saved before the session, so a lost session save leaves a call in
/// History that the framework no longer takes an answer to, and replaying it fails every later turn. So the session
/// remembers the calls History stored unanswered, and a call that nothing answers and the session does not remember is
/// left out of what the model is sent. The transcript keeps it. Only function calls: the framework runs those, while a
/// service that runs a tool itself takes its answer without the session.
/// </summary>
internal static class UnansweredCalls
{
    /// <summary>The session state key of the calls still waiting.</summary>
    internal const string StateKey = "mongodb_history_unanswered";

    /// <summary>
    /// The messages of a turn without an answer to a request the session does not remember. The framework ignores such an
    /// answer, and stored it would pass for the answer the request never got.
    /// </summary>
    internal static ChatMessage[] ToStore(AIAgent agent, AgentSession session, IEnumerable<ChatMessage> messages)
    {
        ChatMessage[] turn = [.. messages];
        if (CheckedAgent(agent) is null)
        {
            return turn;
        }

        List<string> waiting = Read(session);
        HashSet<string> asked = new(
            turn.SelectMany(static message => message.Contents).OfType<ToolApprovalRequestContent>().Select(static r => r.RequestId),
            StringComparer.Ordinal);
        var late = new HashSet<AIContent>(turn.SelectMany(static message => message.Contents)
            .OfType<ToolApprovalResponseContent>()
            .Where(response => response.ToolCall is FunctionCallContent &&
                !asked.Contains(response.RequestId) &&
                !waiting.Exists(key => IsOf(key, response.ToolCall.CallId))));
        return [.. Without(turn, late)];
    }

    /// <summary>The waiting calls whose results a turn brings.</summary>
    internal static List<string> Resolving(AIAgent agent, AgentSession session, IEnumerable<ChatMessage> turn)
    {
        if (CheckedAgent(agent) is null)
        {
            return [];
        }

        var results = new HashSet<string>(
            turn.SelectMany(static message => message.Contents).OfType<FunctionResultContent>().Select(static r => r.CallId),
            StringComparer.Ordinal);
        return [.. Read(session).Where(key => results.Contains(CallIdOf(key)))];
    }

    /// <summary>
    /// The turn without a call that the History already holds a result for, and without what goes with it. Two windows that
    /// answer one request both run the tool, and a model service may refuse a history with the same call id twice.
    /// </summary>
    internal static ChatMessage[] WithoutAnswered(
        ChatMessage[] turn, IReadOnlyList<ChatMessage> history, IReadOnlyList<string> resolving)
    {
        var answered = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in resolving)
        {
            string callId = CallIdOf(key);
            // Only a result after the message that asked counts: some model services use the same call id again.
            for (int i = history.Count - 1; i >= 0; i--)
            {
                if (Asked(history[i], key, callId))
                {
                    if (history.Skip(i + 1).SelectMany(static message => message.Contents)
                        .Any(content => content is FunctionResultContent result && result.CallId == callId))
                    {
                        answered.Add(callId);
                    }

                    break;
                }
            }
        }

        if (answered.Count == 0)
        {
            return turn;
        }

        var copies = new HashSet<AIContent>(turn.SelectMany(static message => message.Contents).Where(content => content switch
        {
            FunctionCallContent call => answered.Contains(call.CallId),
            FunctionResultContent result => answered.Contains(result.CallId),
            ToolApprovalResponseContent { ToolCall: FunctionCallContent call } => answered.Contains(call.CallId),
            _ => false,
        }));
        return [.. Without(turn, copies)];
    }

    // Whether this is the message the key was made from. Without a message id, the latest one with the call.
    private static bool Asked(ChatMessage message, string key, string callId) =>
        message.Contents.Any(content =>
            content is FunctionCallContent call && call.CallId == callId ||
            content is ToolApprovalRequestContent request && request.ToolCall.CallId == callId) &&
        (key.Length == callId.Length + 1 || key == Key(message, callId));

    /// <summary>Records in the session which calls of a stored turn still wait, and forgets those that got a result.</summary>
    internal static void Remember(AIAgent agent, AgentSession session, IEnumerable<ChatMessage> stored)
    {
        if (CheckedAgent(agent) is not { } options)
        {
            return;
        }

        List<string> waiting = Read(session);
        bool changed = false;
        foreach (ChatMessage message in stored)
        {
            foreach (AIContent content in message.Contents)
            {
                switch (content)
                {
                    case ToolApprovalRequestContent { ToolCall: FunctionCallContent } request:
                        changed |= Add(waiting, Key(message, request.ToolCall.CallId));
                        break;

                    // Saved per service call, the call arrives before the framework turns it into a request.
                    case FunctionCallContent { InformationalOnly: false } call
                        when options.RequirePerServiceCallChatHistoryPersistence:
                        changed |= Add(waiting, Key(message, call.CallId));
                        break;

                    case FunctionResultContent result:
                        changed |= waiting.RemoveAll(key => IsOf(key, result.CallId)) > 0;
                        break;
                }
            }
        }

        // An ordinary turn must leave the session as it was: the Session Store accepts a save that changes nothing.
        if (!changed)
        {
            return;
        }

        if (waiting.Count == 0)
        {
            session.StateBag.TryRemoveValue(StateKey);
        }
        else
        {
            session.StateBag.SetValue(StateKey, waiting.ToArray());
        }
    }

    /// <summary>The history without the calls nobody can answer any more, and how many there were.</summary>
    internal static (IReadOnlyList<ChatMessage> Messages, int LeftOut) WithoutLost(
        AIAgent agent,
        AgentSession session,
        IReadOnlyList<ChatMessage> history,
        IEnumerable<ChatMessage> incoming)
    {
        if (CheckedAgent(agent) is not { } options)
        {
            return (history, 0);
        }

        List<string> waiting = Read(session);
        // A tool that only the caller can run gets its result from the next turn's messages.
        var results = new HashSet<string>(
            incoming.SelectMany(static message => message.Contents).OfType<FunctionResultContent>().Select(static r => r.CallId),
            StringComparer.Ordinal);
        var responses = new HashSet<string>(StringComparer.Ordinal);
        var lost = new HashSet<AIContent>();

        // Backwards, so that an answer is seen before what it answers, and answers only the latest call with its id: some
        // model services use the same call id again.
        for (int i = history.Count - 1; i >= 0; i--)
        {
            ChatMessage message = history[i];
            for (int j = message.Contents.Count - 1; j >= 0; j--)
            {
                switch (message.Contents[j])
                {
                    case FunctionResultContent result:
                        results.Add(result.CallId);
                        break;
                    case ToolApprovalResponseContent response:
                        responses.Add(response.RequestId);
                        break;
                    case ToolApprovalRequestContent { ToolCall: FunctionCallContent } request
                        when !responses.Remove(request.RequestId) &&
                            !waiting.Contains(Key(message, request.ToolCall.CallId)):
                        lost.Add(request);
                        break;
                    case FunctionCallContent { InformationalOnly: false } call
                        when options.RequirePerServiceCallChatHistoryPersistence &&
                            !results.Remove(call.CallId) &&
                            !waiting.Contains(Key(message, call.CallId)):
                        lost.Add(call);
                        break;
                }
            }
        }

        return lost.Count == 0 ? (history, 0) : ([.. Without(history, lost)], lost.Count);
    }

    /// <summary>The messages without the contents, and without a message that then says nothing.</summary>
    private static IEnumerable<ChatMessage> Without(IEnumerable<ChatMessage> messages, HashSet<AIContent> contents)
    {
        foreach (ChatMessage message in messages)
        {
            if (!message.Contents.Any(contents.Contains))
            {
                yield return message;
                continue;
            }

            List<AIContent> rest = [.. message.Contents.Where(content => !contents.Contains(content))];
            // Reasoning alone says nothing, and a model service may refuse it without the call it led to.
            if (rest.All(static content => content is TextReasoningContent))
            {
                continue;
            }

            ChatMessage copy = message.Clone();
            copy.Contents = rest;
            yield return copy;
        }
    }

    // The options of an agent that takes an approval only with the session that remembers the request. With that check
    // turned off an answer needs no session, so nothing gets lost; another kind of agent may keep its requests anywhere.
    private static ChatClientAgentOptions? CheckedAgent(AIAgent agent) =>
        agent.GetService<ChatClientAgentOptions>() is { DisableApprovalResponseBinding: false } options ? options : null;

    // The message id tells apart two calls that have the same call id.
    private static string Key(ChatMessage message, string callId) => $"{callId}\n{message.MessageId}";

    private static string CallIdOf(string key) => key.Substring(0, key.LastIndexOf('\n'));

    private static bool IsOf(string key, string callId) =>
        key.StartsWith(callId + "\n", StringComparison.Ordinal);

    private static bool Add(List<string> waiting, string key)
    {
        if (waiting.Contains(key))
        {
            return false;
        }

        waiting.Add(key);
        return true;
    }

    private static List<string> Read(AgentSession session) =>
        session.StateBag.TryGetValue(StateKey, out string[]? waiting) && waiting is not null ? [.. waiting] : [];
}
