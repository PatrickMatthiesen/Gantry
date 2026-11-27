namespace Gantry.Core.Model;

public static class TargetGlobMatcher
{
    /// <summary>Matches the entire target ID or address, ignoring case. Only * and ? are wildcards.</summary>
    public static bool Matches(TargetHost target, string pattern) =>
        MatchesText(target.Id, pattern) || MatchesText(target.Address, pattern);

    private static bool MatchesText(string text, string pattern)
    {
        var textIndex = 0;
        var patternIndex = 0;
        var starIndex = -1;
        var starEnd = 0;

        while (textIndex < text.Length)
        {
            if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                starIndex = patternIndex++;
                starEnd = textIndex;
            }
            else if (patternIndex < pattern.Length && (pattern[patternIndex] == '?'
                || char.ToUpperInvariant(pattern[patternIndex]) == char.ToUpperInvariant(text[textIndex])))
            {
                patternIndex++;
                textIndex++;
            }
            else if (starIndex >= 0)
            {
                // Let the most recent star consume one more character and retry the suffix.
                patternIndex = starIndex + 1;
                textIndex = ++starEnd;
            }
            else
            {
                return false;
            }
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            patternIndex++;

        return patternIndex == pattern.Length;
    }
}
