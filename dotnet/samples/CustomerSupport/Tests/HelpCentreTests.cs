using Bunit;
using CustomerSupport.Web.Components;
using MongoDB.AgentFramework;
using MongoDB.Bson;
using MongoDB.Driver;

namespace CustomerSupport.Tests;

/// <summary>The help centre's articles, and how what the assistant searches follows them.</summary>
public sealed class HelpCentreTests(SupportDatabase database) : SupportAppTest(database)
{
    private static readonly HelpArticle Bells = HelpArticles.Parse("bells", "# Bells\n\n## Loud ones\n\nBELL-1 is loud.\n\n## Quiet ones\n\nBELL-2 is quiet.\n");

    [Fact]
    public void AnArticleIsReadBySection()
    {
        HelpArticle article = HelpArticles.Parse("bells", "# Bells & horns\r\n\r\n##  Is it loud?\r\n\r\nOne.\r\n\r\n- Two\r\n\r\n## Quiet ones\r\n\r\nThree.\r\n");

        Assert.Equal(("bells", "Bells & horns", "/help/bells"), (article.Id, article.Title, article.Url));
        Assert.Equal([new("is-it-loud", "Is it loud?", "One.\n\n- Two"), new("quiet-ones", "Quiet ones", "Three.")], article.Sections);
    }

    [Theory]
    [InlineData("No title")]
    [InlineData("# Only a title")]
    [InlineData("# Title\n\nText before the first section, which no search would find.\n\n## Section\n\nText")]
    [InlineData("# Two addresses alike\n\n## Loud?\n\nOne\n\n## Loud!\n\nTwo")]
    [InlineData("# No address\n\n## 音\n\nText")]
    public void AnArticleThatWouldNotBeFoundWholeIsRefused(string markdown) =>
        Assert.Throws<FormatException>(() => HelpArticles.Parse("wrong", markdown));

    [Fact]
    public void EverySectionHasTextAndAnAddressOfItsOwn()
    {
        Assert.NotEmpty(HelpArticles.All);
        Assert.All(HelpArticles.All, static article =>
        {
            Assert.All(article.Sections, static section => Assert.NotEmpty(section.Text));
            Assert.Distinct(article.Sections.Select(static section => section.Id));
        });
    }

    [Fact]
    public async Task OnlyWhatChangedIsStoredAgain()
    {
        HelpArticle[] others = [.. HelpArticles.All.Take(3)];
        (HelpCentre help, IMongoCollection<BsonDocument> passages) = OpenEmptyHelpCentre();
        Assert.Equal([.. others.Select(static article => article.Id), "bells"], await help.UpdateAsync([.. others, Bells]));
        Assert.Empty(await help.UpdateAsync([.. others, Bells]));

        HelpArticle changed = Bells with { Sections = [Bells.Sections[0] with { Text = "BELL-1 was replaced by BELL-3." }] };
        Assert.Equal(["bells"], await help.UpdateAsync([.. others, changed]));

        BsonDocument passage = Assert.Single(await passages.Find(new BsonDocument("source.id", "bells")).ToListAsync());
        Assert.Equal("Bells: Loud ones\nBELL-1 was replaced by BELL-3.", passage["text"]);
        Assert.Equal("Bells: Loud ones", passage["source"]["name"]);
    }

    // Someone deleted a passage, or two versions of the app stored a new article at the same time and both did.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnArticleThatIsNotStoredAsItShouldBeIsStoredAgain(bool another)
    {
        (HelpCentre help, IMongoCollection<BsonDocument> passages) = OpenEmptyHelpCentre();
        await help.UpdateAsync([Bells]);
        List<BsonDocument> stored = await PassagesAsync();
        if (another)
        {
            var other = new BsonDocument(stored[0]) { ["_id"] = "bells#other", ["version"] = "other" };
            await passages.InsertOneAsync(other);
        }
        else
        {
            await passages.DeleteOneAsync(new BsonDocument("_id", stored[0]["_id"]));
        }

        Assert.Equal(["bells"], await help.UpdateAsync([Bells]));

        Assert.Equal(stored, await PassagesAsync());

        Task<List<BsonDocument>> PassagesAsync() => passages.Find(new BsonDocument()).Sort(new BsonDocument("_id", 1)).ToListAsync();
    }

    [Fact]
    public async Task ArticlesStayWhileTheNewOnesCannotBeEmbedded()
    {
        (SupportApp app, IMongoDatabase database) = OpenEmpty();
        await app.HelpCentre.UpdateAsync([Bells]);
        SupportApp failing = Open(database, new WordEmbeddings(failure: new HttpRequestException("The model server is gone.")));

        await Assert.ThrowsAnyAsync<Exception>(() => failing.HelpCentre.UpdateAsync([HelpArticles.All[0]]));

        Assert.Equal(2, await database.GetCollection<BsonDocument>("help_articles").CountDocumentsAsync(new BsonDocument()));
    }

    [Fact]
    public async Task AnArticleThatIsGoneIsNoLongerFound()
    {
        (HelpCentre help, IMongoCollection<BsonDocument> passages) = OpenEmptyHelpCentre();
        await help.UpdateAsync([HelpArticles.All[0], Bells]);
        // As an earlier version of this app stored a whole article.
        await passages.InsertOneAsync(new BsonDocument { { "_id", "refunds" }, { "text", "old" }, { "source", new BsonDocument("name", "Refunds") } });

        Assert.Empty(await help.UpdateAsync([HelpArticles.All[0]]));

        Assert.All(
            await passages.Find(new BsonDocument()).ToListAsync(), static passage => Assert.Equal(HelpArticles.All[0].Id, passage["source"]["id"]));
    }

    [Fact]
    public async Task TwoProcessesCanStoreTheArticlesAtOnce()
    {
        (HelpCentre help, IMongoCollection<BsonDocument> passages) = OpenEmptyHelpCentre();

        await Task.WhenAll(
            Task.Run(() => help.UpdateAsync(HelpArticles.All)), Task.Run(() => help.UpdateAsync(HelpArticles.All)));

        Assert.Equal(
            HelpArticles.All.Sum(static article => article.Sections.Count), await passages.CountDocumentsAsync(new BsonDocument()));
        Assert.Empty(await help.UpdateAsync(HelpArticles.All));
    }

    // Vectors say little about these: to an embedding model one part number looks like another. This searches the app's text index
    // alone, because the stand-in embedder would add its own noise to the combined result.
    [Theory]
    [InlineData("What is QL-12F for?", "Joining links: Part numbers")]
    [InlineData("What does QL-12 fit?", "Joining links: Part numbers")]
    [InlineData("Do you sell PMP-SK?", "Floor pump PMP-FL: It no longer builds pressure")]
    [InlineData("Where does SPK-282 go?", "Spokes and truing: Replacing a broken spoke")]
    [InlineData("What do I need LRT-1 for?", "Cassettes: Removing")]
    [InlineData("Is BLD-D the right kit?", "Hydraulic brakes: Mineral oil or DOT fluid")]
    [InlineData("How do I fit FHB-X?", "Freehub bodies: Changing it")]
    [InlineData("Which valve for WHL-G28?", "Inner tubes and valves: Valve length")]
    public async Task APartNumberFindsItsSectionFirst(string question, string citation)
    {
        var words = new MongoDBRetriever(Collection("help_articles").Database, null, new MongoDBRetrieverOptions
        {
            CollectionName = "help_articles",
            SearchMode = MongoDBSearchMode.FullText,
            SearchIndexName = "help_text_english",
        });

        await EventuallyAsync(() => words.SearchAsync(question), found => found.Count > 0 && found[0].SourceName == citation);
    }

    [Fact]
    public async Task ACitationLeadsToItsSectionOfThePage()
    {
        await using var page = new BunitContext();

        IRenderedComponent<Help> help = page.Render<Help>(static parameters => parameters.Add(static shown => shown.Id, "wheel-warranty"));

        Assert.Equal("What is covered", help.Find("#what-is-covered").TextContent);
        Assert.Contains("three years", help.Markup, StringComparison.Ordinal);
        Assert.Equal(HelpArticles.All.Count, page.Render<Help>().FindAll("li a").Count);
    }

    private (HelpCentre Help, IMongoCollection<BsonDocument> Passages) OpenEmptyHelpCentre()
    {
        (SupportApp app, IMongoDatabase database) = OpenEmpty();
        return (app.HelpCentre, database.GetCollection<BsonDocument>("help_articles"));
    }
}
