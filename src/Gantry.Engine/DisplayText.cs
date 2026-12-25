using System.Globalization;
using System.Text;

namespace Gantry.Engine;

internal static class DisplayText
{
    // Callers must redact before trimming so a partial secret cannot survive truncation.
    public static string? Summarize(string output, StringBuilder summary, bool showPrefixWhenBlank = false)
    {
        const int maxLength = 240;
        var prefixLength = summary.Length;
        var separator = prefixLength > 0 ? ": " : "";
        foreach (var character in output)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character) ||
                char.GetUnicodeCategory(character) == UnicodeCategory.Format)
            {
                if (summary.Length > 0 && separator.Length == 0)
                    separator = " ";
                continue;
            }

            summary.Append(separator).Append(character);
            separator = "";
            if (summary.Length > maxLength)
            {
                var length = char.IsHighSurrogate(summary[maxLength - 2]) ? maxLength - 2 : maxLength - 1;
                return summary.ToString(0, length).TrimEnd() + "…";
            }
        }

        return !showPrefixWhenBlank && summary.Length == prefixLength ? null : summary.ToString();
    }
}
