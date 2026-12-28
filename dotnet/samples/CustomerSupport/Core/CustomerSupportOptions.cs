namespace CustomerSupport;

public sealed record CustomerSupportOptions
{
    public string DatabaseName { get; init; } = "customer_support";

    /// <summary>
    /// The embedding model's name. When it or the dimensions change, <see cref="DatabaseSetup.InitializeAsync"/> embeds the
    /// articles and the memories again: vectors of two models cannot be compared.
    /// </summary>
    public required string EmbeddingModel { get; init; }

    public required int EmbeddingDimensions { get; init; }

    public TimeSpan ConversationRetention { get; init; } = TimeSpan.FromDays(90);

    /// <summary>
    /// How close, from 0 to 1, what a customer said earlier must be to what they say now to be recalled. It depends on the
    /// embedding model. Null recalls the closest ones however far they are.
    /// </summary>
    public double? MinMemoryScore { get; init; }
}
