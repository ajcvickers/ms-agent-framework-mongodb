using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Microsoft.Extensions.AI;

namespace CustomerSupport;

/// <summary>
/// Everything the app keeps in a database. Each store (MongoDB, Postgres) implements this once, so the agent, the refund
/// workflow and the UI are the same code whichever one is configured.
/// </summary>
public interface ISupportStore
{
    /// <summary>Creates collections or tables and indexes, and loads the demo data. Safe to run on every start.</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes every conversation, memory and refund, and dates the demo orders from today again, so the demo can be repeated.
    /// </summary>
    Task ResetAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Customer>> GetCustomersAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Order>> GetOrdersAsync(string customerId, CancellationToken cancellationToken = default);

    /// <summary>Returns the order only when it belongs to <paramref name="customerId"/>.</summary>
    Task<Order?> GetOrderAsync(string customerId, string orderNumber, CancellationToken cancellationToken = default);

    /// <summary>Saves a new refund. Returns false when the order already has one that was not rejected.</summary>
    Task<bool> TryAddRefundAsync(Refund refund, CancellationToken cancellationToken = default);

    Task<Refund?> GetRefundAsync(string refundId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Refund>> GetRefundsAsync(RefundStatus status, CancellationToken cancellationToken = default);

    /// <summary>The customer's refunds, newest first.</summary>
    Task<IReadOnlyList<Refund>> GetCustomerRefundsAsync(string customerId, CancellationToken cancellationToken = default);

    /// <summary>Records where the refund's workflow paused. Does nothing once the refund has been decided.</summary>
    Task PauseRefundAsync(
        string refundId, string workflowSessionId, string checkpointId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Approves or rejects an undecided refund. Returns false when it was already decided: only the caller that gets true for
    /// an approval may pay.
    /// </summary>
    Task<bool> TryDecideRefundAsync(
        string refundId, bool approved, string decidedBy, DateTimeOffset decidedAt, CancellationToken cancellationToken = default);

    /// <summary>Records that an approved refund has been paid.</summary>
    Task CompleteRefundAsync(string refundId, CancellationToken cancellationToken = default);

    /// <summary>Holds paused refund workflows.</summary>
    ICheckpointStore<JsonElement> RefundCheckpoints { get; }

    /// <summary>
    /// The messages of each conversation, replayed to the model on every turn. One provider serves every conversation: the
    /// session says which one it is.
    /// </summary>
    ChatHistoryProvider History { get; }

    /// <summary>What each customer said in any conversation, recalled by meaning.</summary>
    AIContextProvider Memory { get; }

    /// <summary>Reads a part of a message to the model back as a memory, if <see cref="Memory"/> put it there.</summary>
    RecalledMemory? AsRecalledMemory(AIContent content);

    /// <summary>
    /// Gives the model the tool <c>search_help</c>, which finds help-centre passages by meaning and by keyword.
    /// </summary>
    AIContextProvider Help { get; }

    /// <summary>The saved state of each conversation. In its keys, the partition <c>isolation</c> is the customer's id.</summary>
    AgentSessionStore Sessions { get; }

    /// <summary>
    /// Saves a session loaded from <see cref="Sessions"/>. Returns false when someone else saved it since. What they saved is
    /// then kept, or replaced if <paramref name="replace"/> is true.
    /// </summary>
    Task<bool> TrySaveSessionAsync(
        AIAgent agent, AgentSessionStoreKey key, AgentSession session, bool replace, CancellationToken cancellationToken = default);

    /// <summary>What was said in one of the customer's conversations.</summary>
    Task<IReadOnlyList<ChatMessage>> GetTranscriptAsync(
        string customerId, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>The customer's conversations, newest first.</summary>
    Task<IReadOnlyList<ConversationSummary>> GetConversationsAsync(
        string customerId, CancellationToken cancellationToken = default);
}

/// <summary>Something the customer said earlier, as the model read it, and how close it is to what they just said.</summary>
public sealed record RecalledMemory(string Text, double Score);

public sealed record ConversationSummary(string Id, DateTimeOffset UpdatedAt);
