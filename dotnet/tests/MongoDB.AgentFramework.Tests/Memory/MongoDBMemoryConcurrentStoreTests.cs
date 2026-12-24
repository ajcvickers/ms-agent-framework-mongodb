using Microsoft.Extensions.AI;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>One provider serves every user, so its direct methods are called at the same time.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
public sealed class MongoDBMemoryConcurrentStoreTests : MemoryRealServerTestBase
{
    [Fact]
    public async Task UsersCanStoreMessagesWithoutIdsAtTheSameTime()
    {
        const int Users = 8;
        const int Batches = 10;
        await using MongoDBMemoryProvider provider = CreateProvider();

        // The messages with ids come first, so that a store is still working out its ids when another one starts.
        await Task.WhenAll(Enumerable.Range(0, Users).Select(user => Task.Run(async () =>
        {
            var scope = new MongoDBMemoryScope("app", userId: $"user-{user}");
            for (int batch = 0; batch < Batches; batch++)
            {
                IEnumerable<ChatMessage> withIds = Enumerable.Range(0, 200).Select(
                    index => new ChatMessage(ChatRole.User, "text") { MessageId = $"{batch}-{index}" });
                await provider.StoreAsync([.. withIds, new ChatMessage(ChatRole.User, $"no id {batch}")], scope);
            }
        })));

        Assert.Equal(Users * Batches, (await AllDocumentsAsync()).Count(document => !document.Contains("message_id")));
    }
}
