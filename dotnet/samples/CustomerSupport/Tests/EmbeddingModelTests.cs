using CustomerSupport.Stores;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;

namespace CustomerSupport.Tests;

/// <summary>Vectors of two embedding models cannot be compared, so a new model needs everything embedded again.</summary>
public sealed class EmbeddingModelTests(SupportDatabase database) : SupportStoreTest(database)
{
    // One after the other in one database: a change of model only, then a change of dimensions too.
    [Fact]
    public async Task ANewEmbeddingModelFindsWhatAnOldOneStored()
    {
        Customer ines = NewCustomer("Ines");
        await Open(Store, new ScriptedModel(new TextContent("ok")), ines, "a").SendAsync("My gravel bike has an 11-speed cassette").ToAgentResponseAsync();

        await AssertFindsEverythingAsync(ines, new WordEmbeddings(seed: 7), "words-2");
        await AssertFindsEverythingAsync(ines, new WordEmbeddings(seed: 7, dimensions: 128), "words-3");
    }

    [Fact]
    public async Task ARestartWithTheSameModelEmbedsNothing()
    {
        await using MongoSupportStore restarted = Reopen(new WordEmbeddings(failure: new HttpRequestException("The embedding server is gone.")));

        await restarted.InitializeAsync();
    }

    private async Task AssertFindsEverythingAsync(Customer customer, WordEmbeddings embeddings, string model)
    {
        await using MongoSupportStore store = Reopen(embeddings, model);
        await store.InitializeAsync();

        BsonDocument article = await Collection("help_articles").Find(new BsonDocument("_id", "torque")).SingleAsync();
        HelpArticle torque = DemoData.Articles.Single(static article => article.Id == "torque");
        ReadOnlyMemory<float> expected = (await embeddings.GenerateAsync([$"{torque.Title}. {torque.Text}"]))[0].Vector;
        Assert.Equal(expected.ToArray(), article["embedding"].AsBsonArray.Select(static value => (float)value.ToDouble()));

        await EventuallyAsync(
            async () =>
            {
                SupportConversation asking = Open(store, new ScriptedModel(new TextContent("ok")), customer, Guid.NewGuid().ToString("N"));
                await asking.SendAsync("Which cassette do I need a chain for?").ToAgentResponseAsync();
                return asking.Recalled;
            },
            static recalled => recalled.Any(static memory => memory.Text.Contains("11-speed cassette", StringComparison.Ordinal)));
    }
}
