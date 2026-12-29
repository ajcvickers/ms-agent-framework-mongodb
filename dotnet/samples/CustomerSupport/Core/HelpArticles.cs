using System.Reflection;
using System.Text;

namespace CustomerSupport;

/// <summary>An article of the help centre.</summary>
public sealed record HelpArticle(string Id, string Title, IReadOnlyList<HelpSection> Sections)
{
    public string Url => $"/help/{Id}";
}

/// <param name="Id">Its part of the page's address, after the <c>#</c>.</param>
/// <param name="Heading">Its heading.</param>
/// <param name="Text">Its text, in Markdown.</param>
public sealed record HelpSection(string Id, string Heading, string Text);

/// <summary>The help centre's articles, one Markdown file each in the folder <c>HelpCentre</c>.</summary>
public static class HelpArticles
{
    private const string Folder = "CustomerSupport.HelpCentre.";

    public static IReadOnlyList<HelpArticle> All { get; } =
    [
        .. Assembly.GetExecutingAssembly().GetManifestResourceNames()
            .Where(static name => name.StartsWith(Folder, StringComparison.Ordinal))
            .Select(static name => Parse(Path.GetFileNameWithoutExtension(name[Folder.Length..]), Read(name)))
            .OrderBy(static article => article.Title, StringComparer.Ordinal),
    ];

    /// <summary>Reads an article: a title, and then sections that each start with a heading.</summary>
    public static HelpArticle Parse(string id, string markdown)
    {
        // The line endings depend on how git checked the file out.
        string[] parts = markdown.ReplaceLineEndings("\n").Split("\n## ");
        if (!parts[0].StartsWith("# ", StringComparison.Ordinal) || parts[0].Trim().Contains('\n') || parts.Length == 1)
        {
            throw new FormatException($"The help article '{id}' has to be a '# ' title followed by '## ' sections.");
        }

        HelpSection[] sections =
        [
            .. parts.Skip(1).Select(static part =>
            {
                string[] lines = part.Split('\n', 2);
                return new HelpSection(ToId(lines[0]), lines[0].Trim(), lines.Length == 1 ? "" : lines[1].Trim());
            }),
        ];
        if (sections.Any(static section => section.Id.Length == 0) || sections.DistinctBy(static section => section.Id).Count() < sections.Length)
        {
            throw new FormatException($"Each heading of the help article '{id}' needs letters or digits that no other one has, for its address.");
        }

        return new(id, parts[0][2..].Trim(), sections);
    }

    private static string ToId(string heading) =>
        string.Join('-', new string([.. heading.ToLowerInvariant().Select(static c => char.IsAsciiLetterOrDigit(c) ? c : ' ')])
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static string Read(string name)
    {
        using var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(name)!, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
