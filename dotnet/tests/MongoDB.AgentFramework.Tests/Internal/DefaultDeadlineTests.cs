namespace MongoDB.AgentFramework.Tests.Internal;

/// <summary>
/// Every read and write has a deadline unless the application removes it: none hangs for ever by default. Searches, which
/// an agent's turn waits for, have a shorter one.
/// </summary>
public sealed class DefaultDeadlineTests
{
    private static readonly TimeSpan? Minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan? Search = TimeSpan.FromSeconds(5);

    [Fact]
    public void ChatHistory()
    {
        var options = new MongoDBChatHistoryProviderOptions();

        Assert.Equal(Minute, options.RetrievalTimeout);
        Assert.Equal(Minute, options.PersistenceTimeout);
    }

    [Fact]
    public void SessionStore()
    {
        var options = new MongoDBAgentSessionStoreOptions();

        Assert.Equal(Minute, options.RetrievalTimeout);
        Assert.Equal(Minute, options.PersistenceTimeout);
    }

    [Fact]
    public void CheckpointStore()
    {
        var options = new MongoDBCheckpointStoreOptions();

        Assert.Equal(Minute, options.RetrievalTimeout);
        Assert.Equal(Minute, options.PersistenceTimeout);
    }

    [Fact]
    public void Memory()
    {
        var options = new MongoDBMemoryProviderOptions();

        Assert.Equal(Search, options.RetrievalTimeout);
        Assert.Equal(Minute, options.PersistenceTimeout);
    }

    [Fact]
    public void Retriever()
    {
        var options = new MongoDBRetrieverOptions();

        Assert.Equal(Search, options.RetrievalTimeout);
        Assert.Equal(Minute, options.PersistenceTimeout);
    }
}
