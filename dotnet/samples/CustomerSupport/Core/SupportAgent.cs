using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;

namespace CustomerSupport;

/// <summary>The support agent. What it remembers is in MongoDB, so any process can open any conversation.</summary>
public sealed class SupportAgent(
    IChatClient chatClient,
    MongoDBChatHistoryProvider history,
    MongoDBMemoryProvider memory,
    TextSearchProvider help,
    MongoDBAgentSessionStore sessions,
    Shop shop,
    RefundService refunds)
{
    internal const string ApplicationId = "customer-support";
    internal const string Id = "support";

    private const string Instructions =
        """
        You are the support assistant of Spokewright, an online shop for bicycle parts and workshop tools.
        Answer questions about policy, shipping, warranty and fitting only from search_help, and cite each passage you use by its
        source in square brackets. If the articles do not answer the question, say so.
        Look orders and their refunds up with the order tools; never guess an order's contents or the status of either.
        To refund an order call request_refund. Report the outcome it returns, and never promise a refund it did not confirm.
        Be brief and friendly.
        """;

    /// <summary>Opens a new conversation, or one the customer had earlier.</summary>
    public SupportConversation Open(Customer customer, string conversationId)
    {
        var agent = new ChatClientAgent(chatClient, new ChatClientAgentOptions
        {
            Id = Id,
            Name = "Support",
            ChatOptions = new ChatOptions
            {
                Instructions = $"{Instructions}\nYou are talking to {customer.Name}.",
                Tools = Tools(customer.Id),
            },
            // The messages of the conversation, sent to the model on every turn.
            ChatHistoryProvider = history,
            // What the customer said in any conversation, recalled by meaning, and the tool that searches the help centre.
            AIContextProviders = [memory, help],
        });
        return new SupportConversation(agent, history, sessions, new MongoDBSessionIdentity(conversationId, customer.Id));
    }

    // The customer id is captured here and is never a tool argument, so the model cannot reach another customer's data.
    private List<AITool> Tools(string customerId) =>
    [
        AIFunctionFactory.Create(
            async (CancellationToken cancellationToken) =>
            {
                IReadOnlyList<Refund> refunded = await shop.GetCustomerRefundsAsync(customerId, cancellationToken).ConfigureAwait(false);
                return (await shop.GetOrdersAsync(customerId, cancellationToken).ConfigureAwait(false)).Select(order => WithRefund(order, refunded));
            },
            "list_orders", "Lists the customer's orders and what happened to their refunds."),
        AIFunctionFactory.Create(
            async ([Description("The order number, for example SW-1001.")] string orderNumber, CancellationToken cancellationToken) =>
                await shop.GetOrderAsync(customerId, orderNumber, cancellationToken).ConfigureAwait(false) is { } order
                    ? (object)WithRefund(order, await shop.GetCustomerRefundsAsync(customerId, cancellationToken).ConfigureAwait(false))
                    : "There is no such order on this account.",
            "get_order", "Gets one of the customer's orders and what happened to its refund."),
        new ApprovalRequiredAIFunction(AIFunctionFactory.Create(
            async (string orderNumber, [Description("Why the customer wants the refund.")] string reason, CancellationToken cancellationToken) =>
                (await refunds.RequestAsync(customerId, orderNumber, reason, cancellationToken).ConfigureAwait(false)).Message,
            "request_refund", "Requests a refund of a whole order. The customer confirms it before it runs.")),
    ];

    private static OrderDetails WithRefund(Order order, IReadOnlyList<Refund> newestFirst) =>
        new(order, newestFirst.FirstOrDefault(refund => refund.OrderNumber == order.Number) is { } refund ? RefundService.Describe(refund) : null);

    private sealed record OrderDetails(Order Order, string? Refund);
}

/// <summary>One customer's conversation with the support agent. It can be reopened later, in this process or another.</summary>
public sealed class SupportConversation
{
    private readonly AIAgent _agent;
    private readonly MongoDBChatHistoryProvider _history;
    private readonly MongoDBAgentSessionStore _sessions;
    private readonly MongoDBSessionIdentity _identity;
    private readonly AgentSessionStoreKey _key;

    internal SupportConversation(
        AIAgent agent, MongoDBChatHistoryProvider history, MongoDBAgentSessionStore sessions, MongoDBSessionIdentity identity)
    {
        _agent = agent;
        _history = history;
        _sessions = sessions;
        _identity = identity;
        // The same key a web host of the framework makes for a signed-in caller.
        _key = new AgentSessionStoreKey(identity.SessionId).WithPartition("isolation", identity.UserId!);
    }

    /// <summary>
    /// Whether the conversation was also continued elsewhere, in a second window for example, during the latest turn. The
    /// transcript has both turns.
    /// </summary>
    public bool ContinuedElsewhere { get; private set; }

    /// <summary>Whether the messages of the latest turn are stored. When a turn fails or is stopped, usually none are.</summary>
    public bool Stored { get; private set; }

    public Task<IReadOnlyList<ChatMessage>> GetTranscriptAsync(CancellationToken cancellationToken = default) =>
        _history.GetMessagesAsync(_identity, cancellationToken);

    /// <summary>
    /// Refund confirmations the customer can still answer, including ones asked before a restart. One whose session was not
    /// saved is left out: the framework takes no answer to it, and the model is not sent it again.
    /// </summary>
    public async Task<IReadOnlyList<ToolApprovalRequestContent>> GetPendingConfirmationsAsync(CancellationToken cancellationToken = default)
    {
        List<AIContent> contents = [.. (await GetTranscriptAsync(cancellationToken).ConfigureAwait(false)).SelectMany(static message => message.Contents)];
        HashSet<string> answered = [.. contents.OfType<ToolApprovalResponseContent>().Select(static response => response.RequestId)];
        ToolApprovalRequestContent[] unanswered =
            [.. contents.OfType<ToolApprovalRequestContent>().Where(request => !answered.Contains(request.RequestId))];
        if (unanswered.Length == 0)
        {
            return unanswered;
        }

        // The framework accepts an answer only with a session that remembers the question, so that is where to look.
        AgentSession session = await _sessions.GetOrCreateSessionAsync(_agent, _key, cancellationToken).ConfigureAwait(false);
        string remembered = session.StateBag.Serialize().GetRawText();
        return [.. unanswered.Where(request => remembered.Contains($"\"{request.RequestId}\"", StringComparison.Ordinal))];
    }

    /// <exception cref="InvalidOperationException">
    /// A confirmation is waiting for an answer. The framework would take the message for a refusal.
    /// </exception>
    public async IAsyncEnumerable<AgentResponseUpdate> SendAsync(
        string text, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Stored = false;
        if ((await GetPendingConfirmationsAsync(cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            throw new InvalidOperationException("Answer the pending confirmations first.");
        }

        await foreach (AgentResponseUpdate update in RunAsync(new ChatMessage(ChatRole.User, text), cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }
    }

    /// <summary>
    /// Answers every confirmation the agent is waiting for, in one turn. Does nothing when they were answered elsewhere.
    /// </summary>
    /// <param name="answers">Whether the customer confirms, by the request's id.</param>
    /// <param name="cancellationToken">Cancels the turn.</param>
    /// <exception cref="InvalidOperationException">An answer is missing. The framework would take that for a refusal.</exception>
    public async IAsyncEnumerable<AgentResponseUpdate> ConfirmAsync(
        IReadOnlyDictionary<string, bool> answers, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ToolApprovalRequestContent> pending = await GetPendingConfirmationsAsync(cancellationToken).ConfigureAwait(false);
        if (pending.Count == 0)
        {
            yield break;
        }

        if (pending.Any(request => !answers.ContainsKey(request.RequestId)))
        {
            throw new InvalidOperationException("Every pending confirmation needs an answer.");
        }

        // The model reads the reason. Without one, it tells the customer that the shop cannot do it, or asks again.
        var message = new ChatMessage(ChatRole.User, [.. pending.Select(request => answers[request.RequestId]
            ? request.CreateResponse(true)
            : request.CreateResponse(false, "The customer cancelled this request. Do not ask again unless they bring it up."))]);
        await foreach (AgentResponseUpdate update in RunAsync(message, cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }
    }

    private async IAsyncEnumerable<AgentResponseUpdate> RunAsync(
        ChatMessage message, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ContinuedElsewhere = Stored = false;
        // Loaded for each turn, as a web host does: another window may have continued the conversation since the last one.
        AgentSession session = await _sessions.GetOrCreateSessionAsync(_agent, _key, cancellationToken).ConfigureAwait(false);
        HashSet<string?> before = [.. (await GetTranscriptAsync(cancellationToken).ConfigureAwait(false)).Select(static m => m.MessageId)];
        message.MessageId ??= Guid.NewGuid().ToString("N");
        bool asked = false;
        await foreach (AgentResponseUpdate update in _agent
            .RunStreamingAsync([message], session, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            asked |= update.Contents.OfType<ToolApprovalRequestContent>().Any();
            yield return update;
        }

        Stored = true;
        // Not cancelled, because the messages are stored by now. When another window saved another session first, that one
        // stays, unless this turn asked for a confirmation: the framework accepts an answer only with the session that
        // remembers the question.
        bool saved = await TrySaveAsync(session, replace: asked).ConfigureAwait(false);
        // Two windows usually save the same session, which is no conflict, so the History is what tells of another one.
        ContinuedElsewhere = !saved || (await GetTranscriptAsync(CancellationToken.None).ConfigureAwait(false))
            .Any(m => m.Role == ChatRole.User && m.MessageId != message.MessageId && !before.Contains(m.MessageId));
    }

    /// <summary>
    /// Saves the session that this turn loaded. Returns false when someone else saved it since. What they saved is then kept,
    /// or replaced if <paramref name="replace"/> is true.
    /// </summary>
    private async Task<bool> TrySaveAsync(AgentSession session, bool replace)
    {
        try
        {
            await _sessions.SaveSessionAsync(_agent, _key, session, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (MongoDBConcurrencyException)
        {
            if (replace)
            {
                await _sessions.SetAsync(_identity, session, _agent, cancellationToken: CancellationToken.None).ConfigureAwait(false);
            }

            return false;
        }
    }
}
