namespace MongoDB.AgentFramework.Tests.Infrastructure;

public sealed class VoyageStandInTests
{
    [Fact]
    public void TextsThatShareWordsAreCloserAndEveryEmbeddingHasLengthOne()
    {
        float[] question = VoyageStandIn.Embed("Which EMAIL?", 256);

        Assert.Equal(256, question.Length);
        Assert.Equal(1, Closeness(question, question), precision: 3);
        Assert.True(
            Closeness(question, VoyageStandIn.Embed("my email, please", 256)) >
            Closeness(question, VoyageStandIn.Embed("a broken lamp", 256)));
        Assert.All(VoyageStandIn.Embed("...", 256), static value => Assert.True(value > 0));

        static float Closeness(float[] left, float[] right) => left.Zip(right, static (a, b) => a * b).Sum();
    }
}
