using MongoDB.AgentFramework;

namespace CustomerSupport;

/// <summary>What the agent keeps about a customer, for the customer to see and delete.</summary>
/// <remarks>A real app takes the customer from its authentication, never from the request.</remarks>
public sealed class CustomerData(
    MongoDBMemoryProvider memory,
    MongoDBChatHistoryProvider history,
    MongoDBAgentSessionStore sessions,
    MongoDBCheckpointStore checkpoints,
    Shop shop)
{
    /// <summary>What is remembered about the customer, newest first.</summary>
    public async Task<IReadOnlyList<MongoDBMemoryEntry>> GetMemoriesAsync(string customerId, CancellationToken cancellationToken = default)
    {
        List<MongoDBMemoryEntry> memories = [];
        string? next = null;
        do
        {
            MongoDBMemoryPage page = await memory.ListAsync(
                Memories(customerId), limit: 100, continuationToken: next, cancellationToken: cancellationToken).ConfigureAwait(false);
            memories.AddRange(page.Items);
            next = page.ContinuationToken;
        }
        while (next is not null);

        return [.. memories.OrderByDescending(static entry => entry.CreatedAt)];
    }

    /// <summary>
    /// Deletes one memory. Returns false when the customer has none with that id. The conversation it is from keeps the message.
    /// </summary>
    public Task<bool> DeleteMemoryAsync(string customerId, string memoryId, CancellationToken cancellationToken = default) =>
        memory.DeleteByIdAsync(memoryId, Memories(customerId), cancellationToken);

    /// <summary>
    /// Deletes the customer's memories, conversations and refund workflows. Orders and refunds stay: they are the shop's
    /// records. When it fails part way, calling it again deletes the rest.
    /// </summary>
    /// <remarks>
    /// Call it when nothing of the customer's is running: a turn or a refund that is still going can store again. A refund that
    /// is requested during the deletion can lose its paused workflow; <see cref="RefundService.DecideAsync"/> starts it again.
    /// </remarks>
    /// <returns>False, and nothing is deleted, while a refund is unfinished: its paused workflow is still needed.</returns>
    public async Task<bool> TryDeleteAllAsync(string customerId, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<Refund> refunds = await shop.GetCustomerRefundsAsync(customerId, cancellationToken).ConfigureAwait(false);
        if (refunds.Any(static refund => refund.Status is not (RefundStatus.Refunded or RefundStatus.Rejected)))
        {
            return false;
        }

        // First, so that a refund requested in the meantime has the least time to lose its workflow.
        await checkpoints.ForUser(customerId).DeleteAllCheckpointsAsync(cancellationToken).ConfigureAwait(false);
        await memory.ClearAsync(Memories(customerId), cancellationToken: cancellationToken).ConfigureAwait(false);
        await history.ClearUserMessagesAsync(customerId, cancellationToken: cancellationToken).ConfigureAwait(false);

        string? next = null;
        do
        {
            MongoDBAgentSessionPage page = await sessions.ListAsync(
                customerId, continuationToken: next, cancellationToken: cancellationToken).ConfigureAwait(false);
            foreach (MongoDBAgentSessionSummary session in page.Items)
            {
                await sessions.DeleteAsync(
                    new MongoDBSessionIdentity(session.SessionId, customerId), cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            next = page.ContinuationToken;
        }
        while (next is not null);

        return true;
    }

    // AnyAgent also reaches memories that an agent keeps for itself, should the app get a second one.
    private static MongoDBMemoryScope Memories(string customerId) => new() { ApplicationId = SupportAgent.ApplicationId, UserId = customerId, AnyAgent = true };
}
