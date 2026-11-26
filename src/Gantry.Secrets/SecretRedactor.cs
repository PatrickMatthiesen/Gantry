using System.Buffers;
using System.Text;
using Gantry.Core.Abstractions;

namespace Gantry.Secrets;

public sealed class SecretRedactor
{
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
        List<(int Start, int End)> matches = [];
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
        foreach (var (start, end) in matches)
        {
            if (start >= matchEnd)
            {
                result.Append(diagnostic.AsSpan(position, start - position));
                result.Append("[REDACTED]");
            }
            matchEnd = Math.Max(matchEnd, end);
            position = matchEnd;
        }
        return result.Append(diagnostic.AsSpan(position)).ToString();
    }

    private static void FindMatches(string diagnostic, ReadOnlySpan<byte> secret, List<(int Start, int End)> matches)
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
                matches.Add((start, start + length));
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
