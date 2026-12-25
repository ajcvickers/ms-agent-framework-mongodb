using MongoDB.AgentFramework.Internal;

namespace MongoDB.AgentFramework.Tests.Internal;

public sealed class StoredIdTests
{
    // Computed by another program. If one changes, the ids in existing databases no longer match.
    [Theory]
    [InlineData("a94113bd7a6bcebe8f0038f1e29fd90dc2a275f3936f982c64a9af9a349649eb", "message", "scope", "session", "m#1")]
    [InlineData("37786bdd01bd328d64c6b3d1c14c1b85d2e2a65fd23d80ae3293169e19beea18", "\u00e9\U0001F600", "")]
    public void AnIdIsAHashOfTheValuesAndTheirLengths(string expected, params string[] values) =>
        Assert.Equal(expected, StoredId.Create(values));

    [Fact]
    public void WhereOneValueEndsMakesADifference()
    {
        Assert.NotEqual(StoredId.Create("a", "bc"), StoredId.Create("ab", "c"));
        Assert.NotEqual(StoredId.Create("a"), StoredId.Create("a", ""));
    }
}
