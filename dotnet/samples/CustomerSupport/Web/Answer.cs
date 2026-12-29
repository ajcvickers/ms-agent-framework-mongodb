using System.Net;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace CustomerSupport.Web;

/// <summary>Turns an answer of the model, which is Markdown, into HTML that is safe to show.</summary>
/// <remarks>
/// What a model writes cannot be trusted, because someone may have planted instructions in a text it read. HTML stays text, and
/// only links to the help centre stay links. An image from elsewhere would give what is in its address away without a click.
/// </remarks>
public static partial class Answer
{
    private static readonly MarkdownPipeline Pipeline =
        new MarkdownPipelineBuilder().DisableHtml().UsePipeTables().UseSoftlineBreakAsHardlineBreak().Build();

    // A model that is given "Wheel warranty: What is covered" may cite only "Wheel warranty".
    private static readonly Dictionary<string, (string Name, string Url)> Links = HelpArticles.All
        .SelectMany(static article => article.Sections
            .Select(section => (Name: HelpCentre.Citation(article, section), Url: $"{article.Url}#{section.Id}"))
            .Prepend((Name: article.Title, article.Url)))
        .ToDictionary(static link => link.Name, StringComparer.OrdinalIgnoreCase);

    public static string ToHtml(string answer)
    {
        try
        {
            return MarkdownToHtml(answer);
        }
        catch (ArgumentException)
        {
            // Markdig refuses what is nested too deeply, and an exception here would end the customer's session.
            return $"<p>{WebUtility.HtmlEncode(answer).Replace("\n", "<br />\n", StringComparison.Ordinal)}</p>";
        }
    }

    private static string MarkdownToHtml(string answer)
    {
        MarkdownDocument document = Markdown.Parse(CitationsToLinks(answer), Pipeline);
        foreach (LinkInline link in document.Descendants<LinkInline>().Where(static link => link.IsImage || !IsArticle(link.Url)).ToList())
        {
            // Its text stays.
            link.ReplaceBy(new ContainerInline(), copyChildren: true);
        }

        foreach (AutolinkInline link in document.Descendants<AutolinkInline>().ToList())
        {
            link.ReplaceBy(new LiteralInline(link.Url));
        }

        return document.ToHtml(Pipeline);
    }

    private static string CitationsToLinks(string answer) => Bracketed().Replace(answer, static match =>
        Links.TryGetValue(match.Groups[1].Value.Trim(), out (string Name, string Url) cited) ? $"[{cited.Name}]({cited.Url})" : match.Value);

    private static bool IsArticle(string? url) => Links.Values.Any(link => link.Url == url);

    // Not one that already has an address.
    [GeneratedRegex(@"[\[【]([^\[\]【】]+)[\]】](?![(\[])")]
    private static partial Regex Bracketed();
}
