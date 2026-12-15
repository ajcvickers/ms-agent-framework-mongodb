namespace MongoDB.AgentFramework.Tests.Infrastructure;

// Docker-free: only the classification of the image reference.
public sealed class AtlasLocalFixtureTests
{
    [Theory]
    [InlineData("mongodb/mongodb-atlas-local:latest", false)]
    [InlineData("mongodb/mongodb-atlas-local:8.3.2", false)]
    [InlineData("mongodb/mongodb-atlas-local", false)]
    [InlineData("mongodb/mongodb-atlas-local:8.3.2-20260608T114107Z", true)]
    [InlineData("mongodb/mongodb-atlas-local@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", true)]
    [InlineData("mongodb/mongodb-atlas-local@sha256:abc", false)]
    public void ImmutableReferencesAreNotPulledAgain(string image, bool immutable) =>
        Assert.Equal(immutable, AtlasLocalFixture.IsDatedTag(image));
}
