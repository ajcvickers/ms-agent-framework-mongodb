using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;

namespace CustomerSupport.Tests;

/// <summary>Vectors of two embedding models cannot be compared, so a new model needs everything embedded again.</summary>
public sealed class EmbeddingModelTests(SupportDatabase database) : SupportAppTest(database)
{
    // One after the other in one database: a change of model only, then a change of dimensions too.
    [Fact]
    public async Task ANewEmbeddingModelFindsWhatAnOldOneStored()
    {
        Customer ines = NewCustomer("Ines");
        await Open(App, new ScriptedModel(new TextContent("ok")), ines, "a").SendAsync("My gravel bike has an 11-speed cassette").ToAgentResponseAsync();

        await AssertFindsEverythingAsync(ines, new WordEmbeddings(seed: 7), "words-2");
        await AssertFindsEverythingAsync(ines, new WordEmbeddings(seed: 7, dimensions: 128), "words-3");
    }

    private async Task AssertFindsEverythingAsync(Customer customer, WordEmbeddings embeddings, string model)
    {
        SupportApp app = Reopen(embeddings, model);
        await app.Database.InitializeAsync();

        BsonDocument article = await Collection("help_articles").Find(new BsonDocument("_id", "torque#brakes-and-rotors")).SingleAsync();
        HelpSection brakes = HelpArticles.All.Single(static article => article.Id == "torque").Sections.Single(static section => section.Id == "brakes-and-rotors");
        // With the names of the article and the section: the text alone does not say that it is about torque.
        ReadOnlyMemory<float> expected = (await embeddings.GenerateAsync([$"Torque settings: Brakes and rotors\n{brakes.Text}"]))[0].Vector;
        Assert.Equal(expected.ToArray(), article["embedding"].AsBsonArray.Select(static value => (float)value.ToDouble()));

        await EventuallyAsync(
            async () =>
            {
                SupportConversation asking = Open(app, new ScriptedModel(new TextContent("ok")), customer, Guid.NewGuid().ToString("N"));
                return await RecordAsync(asking.SendAsync("Which cassette do I need a chain for?"));
            },
            static activity => activity.Recalls.SelectMany(static recall => recall.Results).Any(static memory => memory.Message.Text.Contains("11-speed cassette", StringComparison.Ordinal)));
    }
}
