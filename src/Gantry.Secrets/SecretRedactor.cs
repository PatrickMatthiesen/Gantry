using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Gantry.Core.Abstractions;

namespace Gantry.Secrets;

public sealed class SecretRedactor
{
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

    public string Redact(string diagnostic)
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
                        matches.Add((secret.Index, secret.Index + secret.Length, false));
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return "[redacted]";
        }

        lock (_gate)
        {
            foreach (var registration in _registrations)
                FindMatches(diagnostic, registration.Lease.Bytes.Span, matches);
        }

        if (matches.Count == 0)
            return diagnostic;

        matches.Sort();
        var result = new StringBuilder();
        var position = 0;
        var matchEnd = 0;
        foreach (var (start, end, exact) in matches)
        {
            if (start >= matchEnd)
            {
                result.Append(diagnostic.AsSpan(position, start - position));
                result.Append(exact ? "[REDACTED]" : "[redacted]");
            }
            matchEnd = Math.Max(matchEnd, end);
            position = matchEnd;
        }
        return result.Append(diagnostic.AsSpan(position)).ToString();
    }

    private static Regex Pattern(string expression, RegexOptions options = RegexOptions.None) =>
        new(expression, options | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(200));

    private static void FindMatches(string diagnostic, ReadOnlySpan<byte> secret, List<(int Start, int End, bool Exact)> matches)
    {
        if (secret.IsEmpty)
            return;

        var buffer = ArrayPool<char>.Shared.Rent(Encoding.UTF8.GetCharCount(secret));
        try
        {
            var length = Encoding.UTF8.GetChars(secret, buffer);
            var value = buffer.AsSpan(0, length);
            var offset = 0;
            while (offset < diagnostic.Length)
            {
                var index = diagnostic.AsSpan(offset).IndexOf(value, StringComparison.Ordinal);
                if (index < 0)
                    break;

                var start = offset + index;
                matches.Add((start, start + length, true));
                offset = start + 1;
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer, clearArray: true);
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
