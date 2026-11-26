using System.Security.Cryptography;
using Gantry.Core.Abstractions;

namespace Gantry.Secrets;

public sealed class SecretDriftDetector : IDisposable
{
    private readonly object _gate = new();
    private byte[]? _key = RandomNumberGenerator.GetBytes(32);

    public byte[] ComputeDigest(ReadOnlySpan<byte> content)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_key is null, this);
            return SecretLease.ComputeDigest(_key, content);
        }
    }

    public bool Matches(SecretLease lease, ReadOnlySpan<byte> remoteContent)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var remoteDigest = ComputeDigest(remoteContent);
        try
        {
            return MatchesDigest(lease, remoteDigest);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(remoteDigest);
        }
    }

    public bool MatchesDigest(SecretLease lease, ReadOnlySpan<byte> remoteDigest)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var localDigest = ComputeDigest(lease.Bytes.Span);
        try
        {
            return CryptographicOperations.FixedTimeEquals(localDigest, remoteDigest);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(localDigest);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_key is null)
                return;
            CryptographicOperations.ZeroMemory(_key);
            _key = null;
        }
    }
}
