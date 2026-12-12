using System.Security.Cryptography;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;

namespace Gantry.Transport.Ssh;

public sealed partial class SshTargetSession : IRemoteFileDigestSession
{
    public async ValueTask<FileRevision?> TryGetFileRevisionAsync(string path, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (Target.Os != TargetOs.Linux)
            return null;

        var result = await ExecuteFileAsync(LinuxFileDigestCommand(path), cancellationToken).ConfigureAwait(false);
        if (result.ExitCode == 45)
            throw new IOException("Could not read a regular target file.");
        if (result.StandardError.Length != 0)
            return null;
        if (result.ExitCode == 44 && result.StandardOutput.Length == 0)
            return new FileRevision(null);
        if (result.ExitCode != 0)
            return null;

        var digest = result.StandardOutput;
        return digest.Length == SHA256.HashSizeInBytes * 2 && digest.All(char.IsAsciiHexDigit)
            ? new FileRevision(digest)
            : null;
    }

    private static ShellCommand LinuxFileProbe(string path, string body) =>
        new($"(\nfile={LinuxPath(path)}\n{body.ReplaceLineEndings("\n")}\n)");

    private static ShellCommand LinuxFileDigestCommand(string path) => LinuxFileProbe(path, """
            if [ -L "$file" ]; then exit 45; fi
            if [ ! -e "$file" ]; then exit 44; fi
            test -f "$file" || exit 45
            format='%d:%i:%f:%s:%y:%z'
            before=$(LC_ALL=C stat -c "$format" -- "$file") || exit 46
            digest=$(bash -o pipefail -c 'dd if="$1" bs=64K iflag=nofollow,nonblock status=none | sha256sum' sh "$file") || exit 46
            after=$(LC_ALL=C stat -c "$format" -- "$file") || exit 46
            test "$before" = "$after" && test ! -L "$file" && test -f "$file" || exit 46
            printf '%s' "${digest%% *}"
            """);
}
