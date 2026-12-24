namespace CustomerSupport.Tests;

public sealed class CitationTests
{
    // gpt-oss writes its citations in lenticular brackets whatever the instructions say.
    [Theory]
    [InlineData("Covered [Wheel warranty].")]
    [InlineData("Covered 【wheel warranty】.")]
    public void ACitedTitleBecomesItsArticle(string text)
    {
        (string Text, HelpArticle? Article)[] parts = [.. Citations.Split(text)];

        Assert.Equal(["Covered ", "Wheel warranty", "."], parts.Select(static part => part.Text));
        Assert.Equal([null, "wheel-warranty", null], parts.Select(static part => part.Article?.Id));
    }

    [Theory]
    [InlineData("No citation at all")]
    [InlineData("Not an article: [your order] 【1】")]
    public void AnythingElseStaysText(string text)
    {
        (string Text, HelpArticle? Article)[] parts = [.. Citations.Split(text)];

        Assert.All(parts, static part => Assert.Null(part.Article));
        Assert.Equal(text, string.Concat(parts.Select(static part => part.Text)));
    }
}
