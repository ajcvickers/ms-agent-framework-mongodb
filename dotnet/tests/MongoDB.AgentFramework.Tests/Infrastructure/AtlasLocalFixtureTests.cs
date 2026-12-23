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
    [InlineData(" FALSE ", false)]
    public void PrewarmCanBeForcedOnOrOff(string? value, bool prewarm)
    {
        Assert.Equal(prewarm, AtlasLocalFixture.ShouldPrewarm(value, integrationTestsSelected: false));
        Assert.Equal(prewarm, AtlasLocalFixture.ShouldPrewarm(value, integrationTestsSelected: true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("yes")]
    [InlineData("2")]
    public void OtherwiseTheContainerIsPrewarmedOnlyForIntegrationTests(string? value)
    {
        Assert.False(AtlasLocalFixture.ShouldPrewarm(value, integrationTestsSelected: false));
        Assert.True(AtlasLocalFixture.ShouldPrewarm(value, integrationTestsSelected: true));
    }

    [Theory]
    [InlineData(null, 64, 16)]
    [InlineData(0, 64, 16)]
    [InlineData(null, 16, 16)]
    [InlineData(null, 4, 4)]
    [InlineData(40, 64, 40)]
    [InlineData(-1, 64, -1)]
    public void ParallelismIsCappedUnlessTheRunSetsIt(int? requested, int processors, int expected) =>
        Assert.Equal(expected, TestRunSetup.MaxParallelThreads(requested, processors));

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

    // The search service ignores a setting it does not know, so a renamed setting would only show as slow index builds.
    [Fact]
    public async Task TheSearchServiceAcceptsTheIndexBuildSetting()
    {
        await AtlasLocalFixture.EnsureStartedAsync();

        if (!MongoTestEnvironment.IsExternalDeployment)
        {
            Assert.False(AtlasLocalFixture.IndexBuildsAtOnceDefaulted);
        }
    }

    // Proves the prewarm switch starts the container in the assembly fixture, before any test: a lazy start from the
    // first test would also warm up, so only the fixture's own record of a completed start tells the two apart.
    [Fact]
    public async Task PrewarmStartsTheContainerBeforeAnyTestRuns()
    {
        bool prewarm = AtlasLocalFixture.ShouldPrewarm(
            Environment.GetEnvironmentVariable(AtlasLocalFixture.PrewarmVariable), integrationTestsSelected: true);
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
