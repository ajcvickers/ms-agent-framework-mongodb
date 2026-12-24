using MongoDB.AgentFramework.Internal;

namespace MongoDB.AgentFramework.Tests.Memory;

public sealed class AbandonedSavesTests
{
    [Fact]
    public void ASaveThatSucceedsLaterMakesRoomForAnother()
    {
        var saves = new AbandonedSaves();
        for (int i = 0; i < AbandonedSaves.Max; i++)
        {
            Assert.Null(saves.Add($"{i}"));
        }

        saves.Remove("5");

        Assert.Null(saves.Add("one more"));
        Assert.Equal("0", saves.Add("one too many"));
    }
}
