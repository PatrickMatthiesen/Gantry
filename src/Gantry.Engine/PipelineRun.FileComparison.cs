using System.Security.Cryptography;
using Gantry.Core.Abstractions;

namespace Gantry.Engine;

internal sealed partial class PipelineRun
{
    private const int RemoteDigestMinimumBytes = 512 * 1024;

    private async ValueTask<(bool Exists, bool SameContent)?> TryCompareWriteFile(ITargetSession session, string path,
        ReadOnlyMemory<byte> desired)
    {
        if (desired.Length < RemoteDigestMinimumBytes || session is not IRemoteFileDigestSession remote)
            return null;

        var revision = await remote.TryGetFileRevisionAsync(path, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (revision is null)
            return null;
        if (revision.Sha256 is not { } digest)
            return (false, false);
        if (digest.Length != SHA256.HashSizeInBytes * 2 || !digest.All(char.IsAsciiHexDigit))
            return null;

        var sameContent = string.Equals(digest, Convert.ToHexString(SHA256.HashData(desired.Span)),
            StringComparison.OrdinalIgnoreCase);
        // The plan uses the current bytes to retain its existing diff, redaction and summary behavior.
        if (!sameContent && Planning && !_suppressSummaries)
            return null;

        return (true, sameContent);
    }
}
