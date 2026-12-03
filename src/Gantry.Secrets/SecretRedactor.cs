using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Gantry.Core.Abstractions;

namespace Gantry.Secrets;

public sealed class SecretRedactor
{
    private const int MaxFileTextMatches = 65_536;
    private const long MaxFileTextScan = 64 * 1024 * 1024;
    private static readonly Regex[] SecretPatterns =
    [
        Pattern("""-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----"""),
        Pattern("""\bAuthorization[ \t]*:[ \t]*(?:Bearer|Basic)[ \t]+(?<value>[A-Za-z0-9._~+/=-]+)""", RegexOptions.IgnoreCase),
        Pattern("""\b(?:gh[pousr]_|github_pat_)[A-Za-z0-9_]+\b"""),
        Pattern("""\bAKIA[0-9A-Z]{16}\b"""),
        Pattern("""\bxox[baprs]-[A-Za-z0-9-]+"""),
        Pattern("""\b[rs]k_live_[A-Za-z0-9]+\b"""),
        Pattern("""\beyJ[A-Za-z0-9_-]*\.eyJ[A-Za-z0-9_-]*\.[A-Za-z0-9_-]+"""),
        Pattern("""(?:^|[?&])sig=(?<value>[^\s&#"'<>]+)""", RegexOptions.IgnoreCase | RegexOptions.Multiline),
        Pattern("""\b(?:Password|AccountKey|SharedAccessKey)[ \t]*=[ \t]*(?:"(?<value>[^"\r\n]*)"|'(?<value>[^'\r\n]*)'|(?<value>[^;\r\n]+));""",
            RegexOptions.IgnoreCase),
        Pattern("""\b(?:api_key|password|secret|token|accountkey|sharedaccesskey)[ \t]*=[ \t]*(?:"(?<value>[^"\r\n]*)"|'(?<value>[^'\r\n]*)'|(?<value>[^\s,;&#"'<>]+))""",
            RegexOptions.IgnoreCase)
    ];

    private readonly object _gate = new();
    private readonly HashSet<Registration> _registrations = [];

    /// <summary>Register an active lease. Dispose the registration before disposing the lease.</summary>
    public IDisposable Register(SecretLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (_gate)
        {
            var registration = new Registration(this, lease);
            _registrations.Add(registration);
            return registration;
        }
    }

    public string Redact(string diagnostic) => Redact(diagnostic, preserveLineBreaks: false, int.MaxValue, long.MaxValue) ?? "[redacted]";

    /// <summary>Redacts complete file text and preserves line boundaries. Returns null if redaction exceeds its work limits.</summary>
    public string? RedactFileText(string text) => Redact(text, preserveLineBreaks: true, MaxFileTextMatches, MaxFileTextScan);

    private string? Redact(string diagnostic, bool preserveLineBreaks, int maxMatches, long remainingScan)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        List<(int Start, int End, bool Exact)> matches = [];
        try
        {
            foreach (var pattern in SecretPatterns)
            {
                foreach (Match match in pattern.Matches(diagnostic))
                {
                    var value = match.Groups["value"];
                    var secret = value.Success ? value : match;
                    if (secret.Length > 0)
                    {
                        if (matches.Count >= maxMatches)
                            return null;
                        matches.Add((secret.Index, secret.Index + secret.Length, false));
                    }
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        lock (_gate)
        {
            foreach (var registration in _registrations)
            {
                var bytes = registration.Lease.Bytes.Span;
                remainingScan -= (long)diagnostic.Length + bytes.Length;
                if (remainingScan < 0 || !FindMatches(diagnostic, bytes, matches, maxMatches))
                    return null;
            }
        }

        if (matches.Count == 0)
            return diagnostic;

        matches.Sort();
        var result = new StringBuilder();
        var position = 0;
        var (matchStart, matchEnd, matchExact) = matches[0];
        foreach (var (start, end, exact) in matches.Skip(1))
        {
            if (start < matchEnd)
            {
                matchEnd = Math.Max(matchEnd, end);
                continue;
            }

            AppendMatch();
            (matchStart, matchEnd, matchExact) = (start, end, exact);
        }
        AppendMatch();
        return result.Append(diagnostic.AsSpan(position)).ToString();

        void AppendMatch()
        {
            result.Append(diagnostic.AsSpan(position, matchStart - position));
            AppendReplacement(result, diagnostic.AsSpan(matchStart, matchEnd - matchStart), matchExact, preserveLineBreaks);
            position = matchEnd;
        }
    }

    private static void AppendReplacement(StringBuilder result, ReadOnlySpan<char> value, bool exact, bool preserveLineBreaks)
    {
        var marker = exact ? "[REDACTED]" : "[redacted]";
        result.Append(marker);
        if (preserveLineBreaks)
        {
            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] != '\n')
                    continue;
                if (i > 0 && value[i - 1] == '\r')
                    result.Append('\r');
                result.Append('\n');
                if (i + 1 < value.Length)
                    result.Append(marker);
            }
        }
    }

    private static Regex Pattern(string expression, RegexOptions options = RegexOptions.None) =>
        new(expression, options | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(200));

    private static bool FindMatches(string diagnostic, ReadOnlySpan<byte> secret, List<(int Start, int End, bool Exact)> matches,
        int maxMatches)
    {
        if (secret.IsEmpty)
            return true;

        var characterCount = Encoding.UTF8.GetCharCount(secret);
        if (characterCount > diagnostic.Length)
            return true;
        var buffer = ArrayPool<char>.Shared.Rent(characterCount);
        var prefixes = ArrayPool<int>.Shared.Rent(characterCount);
        try
        {
            var length = Encoding.UTF8.GetChars(secret, buffer);
            var value = buffer.AsSpan(0, length);
            // Build the prefix table once, then find all overlapping matches in one pass.
            prefixes[0] = 0;
            var matched = 0;
            for (var i = 1; i < length; i++)
            {
                while (matched > 0 && value[i] != value[matched])
                    matched = prefixes[matched - 1];
                if (value[i] == value[matched])
                    matched++;
                prefixes[i] = matched;
            }

            matched = 0;
            for (var i = 0; i < diagnostic.Length; i++)
            {
                while (matched > 0 && diagnostic[i] != value[matched])
                    matched = prefixes[matched - 1];
                if (diagnostic[i] == value[matched])
                    matched++;
                if (matched != length)
                    continue;

                if (matches.Count >= maxMatches)
                    return false;
                matches.Add((i - length + 1, i + 1, true));
                matched = prefixes[matched - 1];
            }
            return true;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer, clearArray: true);
            ArrayPool<int>.Shared.Return(prefixes, clearArray: true);
        }
    }

    private sealed class Registration(SecretRedactor owner, SecretLease lease) : IDisposable
    {
        public SecretLease Lease { get; } = lease;

        public void Dispose()
        {
            lock (owner._gate)
                owner._registrations.Remove(this);
        }
    }
}
