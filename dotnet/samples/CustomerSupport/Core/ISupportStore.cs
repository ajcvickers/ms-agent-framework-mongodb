using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows.Checkpointing;

namespace CustomerSupport;

/// <summary>
/// Everything the app keeps in a database. Each store (MongoDB, Postgres) implements this once, so the agent, the refund
/// workflow and the UI are the same code whichever one is configured.
/// </summary>
public interface ISupportStore : IAsyncDisposable
{
    /// <summary>Creates collections or tables and indexes, and loads the demo data. Safe to run on every start.</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Customer>> GetCustomersAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Order>> GetOrdersAsync(string customerId, CancellationToken cancellationToken = default);

    /// <summary>Returns the order only when it belongs to <paramref name="customerId"/>.</summary>
    Task<Order?> GetOrderAsync(string customerId, string orderNumber, CancellationToken cancellationToken = default);

    /// <summary>Finds help-centre passages by meaning and by keyword.</summary>
    Task<IReadOnlyList<HelpPassage>> SearchHelpAsync(string query, CancellationToken cancellationToken = default);

    /// <summary>Saves a new refund. Returns false when the order already has one that was not rejected.</summary>
    Task<bool> TryAddRefundAsync(Refund refund, CancellationToken cancellationToken = default);

    Task<Refund?> GetRefundAsync(string refundId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Refund>> GetRefundsAsync(RefundStatus status, CancellationToken cancellationToken = default);

    /// <summary>Records where the refund's workflow paused. Does nothing once the refund has been decided.</summary>
    Task PauseRefundAsync(
        string refundId, string workflowSessionId, string checkpointId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves an undecided refund to its final status. Returns false when it was already decided, so two managers, or a
    /// workflow step that runs twice, cannot pay a refund twice.
    /// </summary>
    Task<bool> TryDecideRefundAsync(
        string refundId, bool approved, string decidedBy, CancellationToken cancellationToken = default);

    /// <summary>Holds paused refund workflows.</summary>
    ICheckpointStore<JsonElement> RefundCheckpoints { get; }

    /// <summary>
    /// The messages of each conversation, replayed to the model on every turn. One provider serves every conversation: the
    /// session says which one it is.
    /// </summary>
    ChatHistoryProvider History { get; }

    /// <summary>What each customer said in any conversation, recalled by meaning.</summary>
    AIContextProvider Memory { get; }

    /// <summary>The saved state of one conversation.</summary>
    IConversationState OpenConversation(string customerId, string conversationId);

    /// <summary>The customer's conversations, newest first.</summary>
    Task<IReadOnlyList<ConversationSummary>> GetConversationsAsync(
        string customerId, CancellationToken cancellationToken = default);
}

public sealed record ConversationSummary(string Id, DateTimeOffset UpdatedAt);

public interface IConversationState
{
    /// <summary>The saved session, or a new one, that belongs to this customer and conversation.</summary>
    Task<AgentSession> OpenSessionAsync(AIAgent agent, CancellationToken cancellationToken = default);

    Task SaveSessionAsync(AIAgent agent, AgentSession session, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>> GetTranscriptAsync(CancellationToken cancellationToken = default);
}
