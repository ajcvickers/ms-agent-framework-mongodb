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
        Look orders up with the order tools; never guess an order's contents or status.
        To refund an order call request_refund. Report the outcome it returns, and never promise a refund it did not confirm.
        Be brief and friendly.
        """;

    private readonly ISupportStore _store;
    private readonly string _customerId;
    private readonly AgentSessionStoreKey _key;
    private readonly AIAgent _agent;
    private readonly AgentSession _session;

    private SupportConversation(ISupportStore store, string customerId, AgentSessionStoreKey key, AIAgent agent, AgentSession session)
    {
        _store = store;
        _customerId = customerId;
        _key = key;
        _agent = agent;
        _session = session;
    }

    public static async Task<SupportConversation> OpenAsync(
        IChatClient chatClient,
        ISupportStore store,
        RefundService refunds,
        Customer customer,
        string conversationId,
        CancellationToken cancellationToken = default)
    {
        SupportConversation? conversation = null;
        // Reads the memories from what is sent to the model, so the app shows exactly what the model saw.
        IChatClient observed = chatClient.AsBuilder().Use(async (messages, options, next, token) =>
        {
            ChatMessage[] sent = [.. messages];
            conversation!.Recalled = [.. sent.SelectMany(static message => message.Contents).Select(store.AsRecalledMemory).OfType<RecalledMemory>()];
            await next(sent, options, token).ConfigureAwait(false);
        }).Build();
        var agent = new ChatClientAgent(observed, new ChatClientAgentOptions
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
        // The same key a web host of the framework makes for a signed-in caller.
        AgentSessionStoreKey key = new AgentSessionStoreKey(conversationId).WithPartition("isolation", customer.Id);
        AgentSession session = await store.Sessions.GetOrCreateSessionAsync(agent, key, cancellationToken).ConfigureAwait(false);
        return conversation = new SupportConversation(store, customer.Id, key, agent, session);
    }

    /// <summary>What the latest turn recalled from the customer's other conversations.</summary>
    public IReadOnlyList<RecalledMemory> Recalled { get; private set; } = [];

    public Task<IReadOnlyList<ChatMessage>> GetTranscriptAsync(CancellationToken cancellationToken = default) =>
        _store.GetTranscriptAsync(_customerId, _key.SessionId, cancellationToken);

    /// <summary>Refund confirmations the customer has not answered yet, including ones asked before a restart.</summary>
    public async Task<IReadOnlyList<ToolApprovalRequestContent>> GetPendingConfirmationsAsync(CancellationToken cancellationToken = default)
    {
        List<AIContent> contents = [.. (await GetTranscriptAsync(cancellationToken).ConfigureAwait(false)).SelectMany(static message => message.Contents)];
        HashSet<string> answered = [.. contents.OfType<ToolApprovalResponseContent>().Select(static response => response.RequestId)];
        return [.. contents.OfType<ToolApprovalRequestContent>().Where(request => !answered.Contains(request.RequestId))];
    }

    public IAsyncEnumerable<AgentResponseUpdate> SendAsync(string text, CancellationToken cancellationToken = default) =>
        RunAsync(new ChatMessage(ChatRole.User, text), cancellationToken);

    /// <summary>Answers the confirmation the agent asked for before it requests a refund.</summary>
    public IAsyncEnumerable<AgentResponseUpdate> ConfirmAsync(
        ToolApprovalRequestContent request, bool confirmed, CancellationToken cancellationToken = default) =>
        RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(confirmed)]), cancellationToken);

    private async IAsyncEnumerable<AgentResponseUpdate> RunAsync(
        ChatMessage message, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Recalled = [];
        await foreach (AgentResponseUpdate update in _agent
            .RunStreamingAsync([message], _session, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }

        // Fails if the conversation was continued elsewhere, in a second tab for example, instead of losing that turn's state.
        await _store.Sessions.SaveSessionAsync(_agent, _key, _session, cancellationToken).ConfigureAwait(false);
    }

    // The customer id is captured here and is never a tool argument, so the model cannot reach another customer's data.
    private static List<AITool> Tools(ISupportStore store, RefundService refunds, string customerId) =>
    [
        AIFunctionFactory.Create(
            (CancellationToken cancellationToken) => store.GetOrdersAsync(customerId, cancellationToken),
            "list_orders", "Lists the customer's orders."),
        AIFunctionFactory.Create(
            async ([Description("The order number, for example SW-1001.")] string orderNumber, CancellationToken cancellationToken) =>
                (object?)await store.GetOrderAsync(customerId, orderNumber, cancellationToken).ConfigureAwait(false)
                    ?? "There is no such order on this account.",
            "get_order", "Gets one of the customer's orders."),
        new ApprovalRequiredAIFunction(AIFunctionFactory.Create(
            async (string orderNumber, [Description("Why the customer wants the refund.")] string reason, CancellationToken cancellationToken) =>
                (await refunds.RequestAsync(customerId, orderNumber, reason, cancellationToken).ConfigureAwait(false)).Message,
            "request_refund", "Requests a refund of a whole order. The customer confirms it before it runs.")),
    ];
}
