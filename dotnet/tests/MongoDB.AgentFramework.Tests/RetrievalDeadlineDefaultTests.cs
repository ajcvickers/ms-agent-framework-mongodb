namespace MongoDB.AgentFramework.Tests;

/// <summary>A search runs inside an agent's turn, so it has a deadline unless the application removes it.</summary>
public sealed class RetrievalDeadlineDefaultTests
{
    [Fact]
    public void MemoryAndRetrievalSearchesStopAfterFiveSecondsByDefault()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), new MongoDBMemoryProviderOptions().RetrievalTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), new MongoDBRetrieverOptions().RetrievalTimeout);
    }
}
