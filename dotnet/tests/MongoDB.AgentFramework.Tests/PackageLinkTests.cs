using System.Text.RegularExpressions;

namespace MongoDB.AgentFramework.Tests;

/// <summary>The links that ship with the package: its metadata, its readme and its changelog.</summary>
public sealed class PackageLinkTests
{
    private const string Repository = "https://github.com/mongodb/ms-agent-framework-mongodb";

    private static readonly string[] ShippedFiles =
    [
        "dotnet/Directory.Build.props",
        "dotnet/src/MongoDB.AgentFramework/MongoDB.AgentFramework.csproj",
        "dotnet/README.md",
        "dotnet/CHANGELOG.md",
    ];

    [Fact]
    public void EveryLinkToThisRepositoryNamesIt()
    {
        string[] links = [.. Links("https://github\\.com/mongodb/[A-Za-z0-9._-]+").Distinct()];

        Assert.Equal([Repository], links);
    }

    [Fact]
    public void EveryLinkedFileExists()
    {
        string root = RepositoryRoot();
        string[] missing =
        [
            .. Links(Regex.Escape(Repository) + "/(?:blob|tree)/main/[A-Za-z0-9._/-]+")
                .Select(link => link.Substring(link.IndexOf("/main/", StringComparison.Ordinal) + "/main/".Length))
                .Select(path => path.TrimEnd('.', '/'))
                .Where(path => !File.Exists(Path.Combine(root, path)) && !Directory.Exists(Path.Combine(root, path)))
                .Distinct(),
        ];

        Assert.Empty(missing);
    }

    private static IEnumerable<string> Links(string pattern)
    {
        string root = RepositoryRoot();
        return ShippedFiles.SelectMany(file => Regex.Matches(File.ReadAllText(Path.Combine(root, file)), pattern)
            .Cast<Match>()
            .Select(match => match.Value));
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "dotnet", "MongoDB.AgentFramework.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("The tests do not run inside the repository.");
    }
}
