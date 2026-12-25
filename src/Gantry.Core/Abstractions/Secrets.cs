using System.Security.Cryptography;
using Gantry.Core.Dsl;
using Gantry.Core.Model;

namespace Gantry.Core.Abstractions;

public interface ISecretProvider
{
    string Id { get; }

    ValueTask<SecretResolveResult> ResolveAsync(string key, string version, CancellationToken cancellationToken = default);
}

public interface ISecretResolver
{
    ValueTask<SecretResolveResult> ResolveAsync(SecretRef reference, CancellationToken cancellationToken = default);
}

public abstract class SecretResolveResult
{
    private SecretResolveResult() { }

    /// <summary>The caller owns the lease and must dispose it after use.</summary>
    public sealed class Ok(SecretLease lease) : SecretResolveResult
    {
        public SecretLease Lease { get; } = lease ?? throw new ArgumentNullException(nameof(lease));
    }

    /// <summary>All text must be safe to display in diagnostics and execution history.</summary>
    public sealed class Failure : SecretResolveResult
    {
        public Failure(SecretFailureKind kind, string code, string safeMessage, string? suggestion = null)
        {
            if (!Enum.IsDefined(kind))
                throw new ArgumentOutOfRangeException(nameof(kind));
            PipelineFailureException.ValidateDiagnostic(code, safeMessage, suggestion);
            Kind = kind;
            Code = code;
            SafeMessage = safeMessage;
            Suggestion = suggestion;
        }

        public SecretFailureKind Kind { get; }
        public string Code { get; }
        public string SafeMessage { get; }
        public string? Suggestion { get; }
    }
}

public enum SecretFailureKind
{
    NotFound,
    AccessDenied,
    Timeout,
    Unavailable,
    InvalidConfiguration,
    ProviderError
}

public sealed class SecretLease : IDisposable
{
    private byte[]? _ownedBytes;

    /// <summary>Takes ownership of the buffer. Use it only through the lease after construction.</summary>
    public SecretLease(byte[] ownedBytes, string? versionId = null)
    {
        ArgumentNullException.ThrowIfNull(ownedBytes);
        _ownedBytes = ownedBytes;
        VersionId = versionId;
    }

    /// <summary>The concrete version, when supplied by the provider.</summary>
    public string? VersionId { get; }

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
