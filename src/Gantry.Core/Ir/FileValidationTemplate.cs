using Gantry.Core.Model;

namespace Gantry.Core.Ir;

/// <summary>
/// A single-line shell command containing exactly one unquoted, whitespace-delimited %s argument.
/// The transport binds that argument to the staged file path as data.
/// </summary>
public static class FileValidationTemplate
{
    public static bool IsValid(string? template) =>
        IsValid(template, TargetOs.Linux) && IsValid(template, TargetOs.Windows);

    public static bool IsValid(string? template, TargetOs os)
    {
        if (string.IsNullOrWhiteSpace(template) || template.Any(c => char.IsControl(c) && c != '\t'))
            return false;

        var marker = template.IndexOf("%s", StringComparison.Ordinal);
        if (marker < 1 || string.IsNullOrWhiteSpace(template[..marker]) ||
            !IsSeparator(template[marker - 1]) ||
            (marker + 2 < template.Length && !IsSeparator(template[marker + 2])) ||
            template.IndexOf("%s", marker + 2, StringComparison.Ordinal) >= 0)
            return false;

        // Check the lexical rules of the control shell. This is not a shell parser.
        return os switch
        {
            TargetOs.Linux => IsUnquoted(template, marker, powerShell: false),
            TargetOs.Windows => IsUnquoted(template, marker, powerShell: true),
            _ => false
        };
    }

    private static bool IsUnquoted(string template, int marker, bool powerShell)
    {
        char quote = '\0';
        var wordStart = true;
        var seenMarker = false;
        for (var i = 0; i < template.Length; i++)
        {
            var character = QuoteCharacter(template[i], powerShell);
            if (i == marker)
            {
                if (quote != '\0' || !wordStart)
                    return false;
                seenMarker = true;
            }
            if (quote == '\0' && wordStart && character == '#')
                return seenMarker;

            if (powerShell && quote == '\0' && character == '<' && i + 1 < template.Length && template[i + 1] == '#')
            {
                var close = template.IndexOf("#>", i + 2, StringComparison.Ordinal);
                if (close < 0 || marker > i && marker < close)
                    return false;
                i = close + 1;
                wordStart = true;
                continue;
            }

            // PowerShell does not expand variables after its stop-parsing token.
            if (powerShell && quote == '\0' && wordStart &&
                template.AsSpan(i).StartsWith("--%", StringComparison.Ordinal) &&
                (i + 3 == template.Length || IsSeparator(template[i + 3])))
                return seenMarker;

            if (quote != '\'' && character == (powerShell ? '`' : '\\'))
            {
                if (++i == template.Length)
                    return false;
                wordStart = false;
                continue;
            }

            if (!powerShell && quote != '\'' && character == '`')
                return false;
            if (character == quote)
            {
                if (powerShell && i + 1 < template.Length && QuoteCharacter(template[i + 1], powerShell) == quote)
                    i++;
                else
                    quote = '\0';
            }
            else if (quote == '\0' && character is '\'' or '"')
                quote = character;
            wordStart = quote == '\0' && (IsSeparator(character) ||
                (powerShell ? character is ';' or '|' or '&' or '(' or ')' or '{' or '}'
                    : character is ';' or '|' or '&' or '(' or ')' or '<' or '>'));
        }
        return seenMarker && quote == '\0';
    }

    private static char QuoteCharacter(char character, bool powerShell) => !powerShell ? character : character switch
    {
        '\u2018' or '\u2019' or '\u201a' or '\u201b' => '\'',
        '\u201c' or '\u201d' or '\u201e' or '\u201f' => '"',
        _ => character
    };

    private static bool IsSeparator(char character) => character is ' ' or '\t';
}
