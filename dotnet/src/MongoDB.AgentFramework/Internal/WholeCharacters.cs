using System.Text;

namespace MongoDB.AgentFramework.Internal;

/// <summary>
/// Repairs text that has half of a character. A string can hold one, for example when a client cut an emoji in two, but
/// MongoDB stores UTF-8, which cannot, and the driver throws an exception that is not one of its own.
/// </summary>
internal static class WholeCharacters
{
    /// <summary>The text with U+FFFD in place of each half, as an ordinary encoder writes it.</summary>
    public static string Repair(string text)
    {
        StringBuilder? repaired = null;
        for (int i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i]))
            {
                continue;
            }

            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
                continue;
            }

            (repaired ??= new StringBuilder(text))[i] = '\uFFFD';
        }

        return repaired?.ToString() ?? text;
    }
}
