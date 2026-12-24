namespace MongoDB.AgentFramework.Internal;

/// <summary>How many candidates an approximate vector search considers when the application does not say.</summary>
internal static class AnnCandidates
{
    /// <summary>The most <c>$vectorSearch</c> accepts.</summary>
    public const int Max = 10_000;

    /// <summary>
    /// Twenty for each result, as MongoDB recommends: with fewer, the search can miss some of the closest documents.
    /// </summary>
    /// <param name="limit">The <c>limit</c> of the <c>$vectorSearch</c> stage itself.</param>
    public static int Default(int limit) => Math.Min(Max, Math.Max(limit * 20, 100));
}
