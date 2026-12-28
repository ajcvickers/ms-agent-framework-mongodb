namespace CustomerSupport.Web;

/// <summary>What the pages say about each collection next to the documents a turn wrote to it.</summary>
public static class Collections
{
    public static IReadOnlyDictionary<string, string> Notes { get; } = new Dictionary<string, string>
    {
        ["chat_history"] = "The conversation, word for word, and a counter that keeps it in order. The latest 100 messages go back to the model on the next turn.",
        ["memories"] = "What the customer said, with an embedding, to be found by meaning in later conversations.",
        ["agent_sessions"] = "The agent's own state for this conversation. One document, replaced after each turn.",
        ["workflow_checkpoints"] = "The refund workflow after each step. A new process can go on from any of them.",
        ["refunds"] = "The shop's own record of the refund.",
    };
}
