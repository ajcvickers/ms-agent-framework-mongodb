namespace CustomerSupport;

public sealed record Customer(string Id, string Name);

public sealed record OrderLine(string Sku, string Name, int Quantity, decimal UnitPrice);

public sealed record Order(
    string Number,
    string CustomerId,
    DateTimeOffset PlacedAt,
    string Status,
    IReadOnlyList<OrderLine> Lines)
{
    public decimal Total => Lines.Sum(static line => line.Quantity * line.UnitPrice);
}

public sealed record HelpArticle(string Id, string Title, string Url, string Text);

public enum RefundStatus
{
    /// <summary>Saved, but its workflow has not reached a decision or a pause yet.</summary>
    Requested,
    AwaitingApproval,

    /// <summary>Decided, and not paid yet.</summary>
    Approved,
    Refunded,
    Rejected,
}

public sealed record Refund(
    string Id,
    string CustomerId,
    string OrderNumber,
    decimal Amount,
    string Reason,
    RefundStatus Status,
    DateTimeOffset RequestedAt,
    string? DecidedBy = null,
    string? WorkflowSessionId = null,
    string? CheckpointId = null,
    DateTimeOffset? DecidedAt = null)
{
    /// <summary>What <see cref="DecidedBy"/> is for a refund that was small enough to be paid at once.</summary>
    public const string Automatic = "automatic";

    public bool IsDecidedByManager => DecidedBy is not (null or Automatic);
}
