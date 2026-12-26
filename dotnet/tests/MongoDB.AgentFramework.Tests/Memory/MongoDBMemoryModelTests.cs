namespace MongoDB.AgentFramework.Tests.Memory;

public sealed class MongoDBMemoryModelTests
{
    // A positional record's constructor and Deconstruct change when a property is added, which breaks compiled callers.
    [Theory]
    [InlineData(typeof(MongoDBMemorySearchResult))]
    [InlineData(typeof(MongoDBMemoryMetadata))]
    [InlineData(typeof(MongoDBMemoryMetadataPage))]
    public void AResultCanGainAPropertyWithoutBreakingItsCallers(Type type)
    {
        Assert.NotNull(type.GetConstructor(Type.EmptyTypes));
        Assert.Null(type.GetMethod("Deconstruct"));
    }
}
