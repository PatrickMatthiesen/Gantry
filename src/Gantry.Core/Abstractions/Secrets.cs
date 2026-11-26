using System.Security.Cryptography;
using Gantry.Core.Model;

namespace Gantry.Core.Abstractions;

public interface ISecretProvider
{
    string Id { get; }

    ValueTask<SecretLease> ResolveAsync(string key, string version, CancellationToken cancellationToken = default);
}

public interface ISecretResolver
{
    ValueTask<SecretLease> ResolveAsync(SecretRef reference, CancellationToken cancellationToken = default);
}

public sealed class SecretLease : IDisposable
{
    private byte[]? _ownedBytes;

    /// <summary>Takes ownership of the buffer. Use it only through the lease after construction.</summary>
    public SecretLease(byte[] ownedBytes)
    {
        ArgumentNullException.ThrowIfNull(ownedBytes);
        _ownedBytes = ownedBytes;
    }

    /// <summary>Valid until disposal. Dispose after all consumers have finished reading.</summary>
    public ReadOnlyMemory<byte> Bytes => (_ownedBytes ?? throw new ObjectDisposedException(nameof(SecretLease))).AsMemory();

    public byte[] ComputeDigest(ReadOnlySpan<byte> key) => ComputeDigest(key, Bytes.Span);

    public static byte[] ComputeDigest(ReadOnlySpan<byte> key, ReadOnlySpan<byte> content)
    {
        if (key.IsEmpty)
            throw new ArgumentException("A digest requires a key.", nameof(key));

        return HMACSHA256.HashData(key, content);
    }

    public bool MatchesDigest(ReadOnlySpan<byte> key, ReadOnlySpan<byte> expectedDigest)
    {
        var actual = ComputeDigest(key);
        return CryptographicOperations.FixedTimeEquals(expectedDigest, actual);
    }

    public void Dispose()
    {
        var buffer = Interlocked.Exchange(ref _ownedBytes, null);
        if (buffer is not null)
            CryptographicOperations.ZeroMemory(buffer);
    }
}
