using System.Text.RegularExpressions;

namespace CustomerSupport;

/// <summary>Finds the help articles an answer cites by title in brackets.</summary>
public static class Citations
{
    /// <summary>Splits an answer into plain text and cited articles, in order.</summary>
    public static IEnumerable<(string Text, HelpArticle? Article)> Split(string answer)
    {
        foreach (string part in Regex.Split(answer, @"([\[【][^\[\]【】]+[\]】])"))
        {
            HelpArticle? cited = part is ['[' or '【', .. var title, _]
                ? DemoData.Articles.FirstOrDefault(article => title.Equals(article.Title, StringComparison.OrdinalIgnoreCase))
                : null;
            yield return (cited?.Title ?? part, cited);
        }
    }
}
