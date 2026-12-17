#pragma warning disable MAAI001 // AIContextProvider is an evaluation-purposes-only API in this package version.

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.RAG;
using static MongoDB.AgentFramework.Tests.RAG.RAGChunkDocuments;

namespace MongoDB.AgentFramework.Tests.EndToEnd;

/// <summary>
/// The framework's own <see cref="InMemoryChatHistoryProvider"/> stores context-provider messages by default, which
/// replays retrieved chunks next to a fresh injection from the second turn on. These tests pin the supported fix:
/// an external-only store filter on that provider.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag")]
[FreshDatabase("It creates and waits for a vector search index.")]
public sealed class InMemoryHistoryInteropTests : RAGRealServerTestBase
{
    private const string RetrievedText = "Widgets ship in blue for tenant A.";

    [Fact]
    public async Task ExternalOnlyStoreFilterKeepsRagContextOutOfInMemoryHistory()
    {
        await SeedAsync(Chunk("chunk-1", RetrievedText, QueryEmbedding, "tenant-a"));
        await ProvisionAsync(vector: true, search: false);
        MongoDBRAGProvider ragProvider = CreateProvider(
            new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn });

        // Atlas Search indexes the seeded chunk asynchronously: wait until a search returns it, so both runs do.
        await RAGSearchHelpers.SearchUntilCountAsync(ragProvider, "blue widgets", 1, TimeSpan.FromSeconds(30));
        var chatClient = new RecordingChatClient("first-reply", "second-reply");
        var agent = new ChatClientAgent(
            chatClient,
            new ChatClientAgentOptions
            {
                ChatHistoryProvider = new InMemoryChatHistoryProvider(
                    new InMemoryChatHistoryProviderOptions
                    {
                        StorageInputRequestMessageFilter = static messages => messages.Where(
                            static message =>
                                message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.External),
                    }),
                AIContextProviders = [new MongoDBRAGContextProvider(ragProvider)],
            });
        AgentSession session = await agent.CreateSessionAsync();

        await agent.RunAsync("blue widgets", session);
        await agent.RunAsync("more blue widgets", session);

        Assert.Equal(2, chatClient.Requests.Count);
        foreach (IReadOnlyList<ChatMessage> request in chatClient.Requests)
        {
            Assert.Single(
                request,
                message => message.Text?.Contains(RetrievedText, StringComparison.Ordinal) == true);
        }
    }
}
