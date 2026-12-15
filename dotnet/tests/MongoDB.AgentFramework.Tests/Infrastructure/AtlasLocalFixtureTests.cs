namespace MongoDB.AgentFramework.Tests.Infrastructure;

// Docker-free: only the classification of the image reference and the parsing of the fixture's switches.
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

    // Surrounding whitespace is trimmed, as MongoTestEnvironment does for ATLAS_LOCAL_IMAGE: a stray space in a CI
    // env block should not silently turn the switch off.
    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("True", true)]
    [InlineData(" true ", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    [InlineData("yes", false)]
    [InlineData("2", false)]
    public void PrewarmIsRequestedOnlyByOneOrTrue(string? value, bool requested) =>
        Assert.Equal(requested, AtlasLocalFixture.IsPrewarmRequested(value));

    [Theory]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("FALSE", false)]
    [InlineData(" 0 ", false)]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("no", true)]
    public void WarmUpRunsUnlessTurnedOffWithZeroOrFalse(string? value, bool requested) =>
        Assert.Equal(requested, AtlasLocalFixture.IsWarmUpRequested(value));

    // A lazy start runs inside the first test, so its warm-up must leave most of that test's 30 s budget.
    [Fact]
    public void WarmUpIsBoundedTightlyInsideATestAndGenerouslyWhenPrewarmed()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), AtlasLocalFixture.WarmUpBound(prewarmed: false));
        Assert.Equal(TimeSpan.FromMinutes(2), AtlasLocalFixture.WarmUpBound(prewarmed: true));
    }
}

[Trait("Category", "Integration")]
[Trait("Category", "integration-index-management")]
public sealed class AtlasLocalWarmUpTests
{
    [Fact]
    public async Task OwnContainerIsWarmedUpWithAQueryableVectorIndex()
    {
        await AtlasLocalFixture.EnsureStartedAsync();

        // No warm-up on an external deployment, or when the run turned it off.
        if (MongoTestEnvironment.IsExternalDeployment ||
            !AtlasLocalFixture.IsWarmUpRequested(Environment.GetEnvironmentVariable(AtlasLocalFixture.WarmUpVariable)))
        {
            return;
        }

        Assert.NotNull(AtlasLocalFixture.WarmUpMilliseconds);
    }

    // Proves the prewarm switch starts the container in the assembly fixture, before any test: a lazy start from the
    // first test would also warm up, so only the fixture's own record of a completed start tells the two apart.
    [Fact]
    public async Task PrewarmStartsTheContainerBeforeAnyTestRuns()
    {
        bool prewarm = AtlasLocalFixture.IsPrewarmRequested(Environment.GetEnvironmentVariable(AtlasLocalFixture.PrewarmVariable));
        if (prewarm && !MongoTestEnvironment.IsExternalDeployment)
        {
            Assert.True(AtlasLocalFixture.StartedByPrewarm);
        }
        else if (!prewarm)
        {
            Assert.NotEqual(true, AtlasLocalFixture.StartedByPrewarm);
        }

        await AtlasLocalFixture.EnsureStartedAsync();
    }
}
