using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace CustomerSupport;

/// <summary>One customer's conversation with the support agent. It can be reopened later, in this process or another.</summary>
public sealed class SupportConversation
{
    private const string Instructions =
        """
        You are the support assistant of Spokewright, an online shop for bicycle parts and workshop tools.
        Answer questions about policy, shipping, warranty and fitting only from search_help, and cite each passage you use by its
        article title in square brackets. If the articles do not answer the question, say so.
        Look orders and their refunds up with the order tools; never guess an order's contents or the status of either.
        To refund an order call request_refund. Report the outcome it returns, and never promise a refund it did not confirm.
        Be brief and friendly.
        """;

    private readonly ISupportStore _store;
    private readonly string _customerId;
    private readonly AgentSessionStoreKey _key;
    private readonly AIAgent _agent;

    public SupportConversation(
        IChatClient chatClient, ISupportStore store, RefundService refunds, Customer customer, string conversationId)
    {
        _store = store;
        _customerId = customer.Id;
        // The same key a web host of the framework makes for a signed-in caller.
        _key = new AgentSessionStoreKey(conversationId).WithPartition("isolation", customer.Id);
        // Reads the memories from what is sent to the model, so the app shows exactly what the model saw.
        IChatClient observed = chatClient.AsBuilder().Use(async (messages, options, next, token) =>
        {
            ChatMessage[] sent = [.. messages];
            Recalled = [.. sent.SelectMany(static message => message.Contents).Select(store.AsRecalledMemory).OfType<RecalledMemory>()];
            await next(sent, options, token).ConfigureAwait(false);
        }).Build();
        _agent = new ChatClientAgent(observed, new ChatClientAgentOptions
        {
            Id = "support",
            Name = "Support",
            ChatOptions = new ChatOptions
            {
                Instructions = $"{Instructions}\nYou are talking to {customer.Name}.",
                Tools = Tools(store, refunds, customer.Id),
            },
            ChatHistoryProvider = store.History,
            AIContextProviders = [store.Memory, store.Help],
        });
    }

    /// <summary>
    /// Whether the conversation was also continued elsewhere, in a second window for example, during the latest turn. The
    /// transcript has both turns.
    /// </summary>
    public bool ContinuedElsewhere { get; private set; }

    /// <summary>Whether the messages of the latest turn are stored. When a turn fails or is stopped, usually none are.</summary>
    public bool Stored { get; private set; }

    /// <summary>What the latest turn recalled from the customer's other conversations.</summary>
    public IReadOnlyList<RecalledMemory> Recalled { get; private set; } = [];

    public Task<IReadOnlyList<ChatMessage>> GetTranscriptAsync(CancellationToken cancellationToken = default) =>
        _store.GetTranscriptAsync(_customerId, _key.SessionId, cancellationToken);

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
        AgentSession session = await _store.Sessions.GetOrCreateSessionAsync(_agent, _key, cancellationToken).ConfigureAwait(false);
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

        var message = new ChatMessage(ChatRole.User, [.. pending.Select(request => request.CreateResponse(answers[request.RequestId]))]);
        await foreach (AgentResponseUpdate update in RunAsync(message, cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }
    }

    private async IAsyncEnumerable<AgentResponseUpdate> RunAsync(
        ChatMessage message, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Recalled = [];
        ContinuedElsewhere = Stored = false;
        // Loaded for each turn, as a web host does: another window may have continued the conversation since the last one.
        AgentSession session = await _store.Sessions.GetOrCreateSessionAsync(_agent, _key, cancellationToken).ConfigureAwait(false);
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
        bool saved = await _store.TrySaveSessionAsync(_agent, _key, session, replace: asked, CancellationToken.None).ConfigureAwait(false);
        // Two windows usually save the same session, which is no conflict, so the History is what tells of another one.
        ContinuedElsewhere = !saved || (await GetTranscriptAsync(CancellationToken.None).ConfigureAwait(false))
            .Any(m => m.Role == ChatRole.User && m.MessageId != message.MessageId && !before.Contains(m.MessageId));
    }

    // The customer id is captured here and is never a tool argument, so the model cannot reach another customer's data.
    private static List<AITool> Tools(ISupportStore store, RefundService refunds, string customerId) =>
    [
        AIFunctionFactory.Create(
            async (CancellationToken cancellationToken) =>
            {
                IReadOnlyList<Refund> refunded = await store.GetCustomerRefundsAsync(customerId, cancellationToken).ConfigureAwait(false);
                return (await store.GetOrdersAsync(customerId, cancellationToken).ConfigureAwait(false)).Select(order => WithRefund(order, refunded));
            },
            "list_orders", "Lists the customer's orders and what happened to their refunds."),
        AIFunctionFactory.Create(
            async ([Description("The order number, for example SW-1001.")] string orderNumber, CancellationToken cancellationToken) =>
                await store.GetOrderAsync(customerId, orderNumber, cancellationToken).ConfigureAwait(false) is { } order
                    ? (object)WithRefund(order, await store.GetCustomerRefundsAsync(customerId, cancellationToken).ConfigureAwait(false))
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
