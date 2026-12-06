using System.Globalization;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Transport.Shared;

namespace Gantry.Transport.Ssh;

public sealed partial class SshTargetSession
{
    public async ValueTask<string> GetFileStagePathAsync(string destination, Guid token,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        var remote = SftpFilePath(destination);
        if (Target.Os == TargetOs.Windows)
            remote = SftpFilePath(await WindowsAbsolutePathAsync(remote, cancellationToken).ConfigureAwait(false));
        else
        {
            ValidateLinuxFilePath(remote);
            if (!remote.StartsWith('/'))
            {
                var directory = await ExecuteFileAsync(new ShellCommand("printf '%s' \"$PWD\""), cancellationToken)
                    .ConfigureAwait(false);
                if (directory.ExitCode != 0 || !directory.StandardOutput.StartsWith('/'))
                    throw new IOException("Could not determine the target working directory.");
                remote = directory.StandardOutput.TrimEnd('/') + "/" + remote;
            }
        }

        var stage = $"{remote[..(remote.LastIndexOf('/') + 1)]}.gantry-{token:N}/file";
        return Target.Os == TargetOs.Windows ? WindowsDrivePath(stage) : ValidateLinuxFilePath(stage);
    }

    public async ValueTask StageFileAsync(string stagedPath, ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var path = SftpFilePath(stagedPath);
        if (Target.Os == TargetOs.Linux)
        {
            var directory = StagingDirectory(path);
            var result = await _fileShell.WriteFileAsync(new ShellCommand($$"""
                (
                    umask 077
                    dir={{LinuxPath(directory)}}
                    {{TrustedLinuxParent}}
                    verify_parent "$(dirname -- "$dir")" || exit 45
                    mkdir -- "$dir" || exit $?
                    trap 'rm -f -- "$dir/file"; rmdir -- "$dir"' EXIT
                    bash -o pipefail -c 'base64 -d | dd of="$1" conv=excl status=none' sh "$dir/file" || exit $?
                    trap - EXIT
                )
                """), content, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
                throw new IOException("Could not create the staged file.");
            return;
        }

        var absolutePath = await WindowsAbsolutePathAsync(path, cancellationToken).ConfigureAwait(false);
        path = SftpFilePath(absolutePath);
        var stagingDirectory = ShellProtocol.QuotePowerShell(WindowsDrivePath(StagingDirectory(path)));
        if (_sftp is null)
        {
            var command = WindowsFileCommands.WindowsStageFileCommand(stagingDirectory, content.Length);
            var result = await _fileShell.WriteFileAsync(command, content, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
                throw new IOException("Could not create the staged file.");
            return;
        }

        await RequireFileCommandAsync(WindowsStageDirectoryCommand(stagingDirectory), cancellationToken).ConfigureAwait(false);
        await using var handle = await _sftp.OpenAsync(path, FileMode.CreateNew, FileAccess.Write, cancellationToken)
            .ConfigureAwait(false);
        await handle.WriteAsync(content, cancellationToken).ConfigureAwait(false);
        await handle.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> PublishStagedFileAsync(string stagedPath, string destinationPath,
        FileRevision? expected, bool preserveStagedAccess = false, CancellationToken cancellationToken = default,
        bool backup = false)
    {
        ThrowIfDisposed();
        if (expected?.Sha256 is { } digest && (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("Expected a SHA-256 digest.", nameof(expected));
        var command = Target.Os == TargetOs.Linux
            ? LinuxPublishCommand(stagedPath, destinationPath, expected, backup)
            : WindowsPublishCommand(await WindowsPathAsync(stagedPath, cancellationToken).ConfigureAwait(false),
                await WindowsPathAsync(destinationPath, cancellationToken).ConfigureAwait(false), expected, preserveStagedAccess, backup);
        var result = await ExecuteFileAsync(command, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode == 0 && result.StandardOutput.Trim() is "published" or "changed")
            return result.StandardOutput.Trim() == "published";
        throw new IOException(result.ExitCode == 49
            ? "Could not copy the backup file and preserve its owner, group and access metadata."
            : backup
                ? "Could not publish the staged file atomically. Check that the source and backup are compatible regular files and their metadata can be preserved."
                : "Could not publish the staged file atomically.");
    }

    public async ValueTask DeleteStagedFileAsync(string stagedPath, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (Target.Os == TargetOs.Windows)
            stagedPath = await WindowsAbsolutePathAsync(stagedPath, cancellationToken).ConfigureAwait(false);
        await RequireFileCommandAsync(DeleteStagedFileCommand(stagedPath), cancellationToken).ConfigureAwait(false);
    }

    private ShellCommand DeleteStagedFileCommand(string stagedPath)
    {
        var remote = SftpFilePath(stagedPath);
        var directory = StagingDirectory(remote);
        if (Target.Os == TargetOs.Linux)
            return new ShellCommand($$"""
                (
                    dir={{LinuxPath(directory)}}
                    {{TrustedLinuxParent}}
                    verify_parent "$(dirname -- "$dir")" || exit 45
                    test ! -L "$dir" || exit 45
                    if [ -d "$dir" ]; then rm -f -- "$dir/file" && rmdir -- "$dir"; fi
                )
                """);

        var path = ShellProtocol.QuotePowerShell(WindowsDrivePath(directory));
        var file = ShellProtocol.QuotePowerShell(WindowsDrivePath(remote));
        return WindowsFileCommands.DeleteStagedFileCommand(path, file);
    }

    private static string StagingDirectory(string path)
    {
        var separator = path.LastIndexOf('/');
        if (separator < 0 || path[(separator + 1)..] != "file")
            throw new ArgumentException("Expected a private staging file.", nameof(path));
        var directory = path[..separator];
        var name = directory[(directory.LastIndexOf('/') + 1)..];
        if (!name.StartsWith(".gantry-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(name.AsSpan(8), "N", out _))
            throw new ArgumentException("Expected a private staging directory.", nameof(path));
        return directory;
    }

    // A private directory stays private only if an untrusted account cannot replace its path.
    private const string TrustedLinuxParent = """
        verify_parent() {
            case "/$1/" in */../*) return 1 ;; esac
            remaining=$(realpath -ms -- "$1") || return 1
            remaining=${remaining#/}
            checked=
            uid=$(id -u) || return 1
            while [ -n "$remaining" ]; do
                component=${remaining%%/*}
                checked="$checked/$component"
                test ! -L "$checked" && test -d "$checked" || return 1
                metadata=$(stat -c '%u %a' -- "$checked") || return 1
                owner=${metadata% *}
                mode=${metadata#* }
                { [ "$owner" = 0 ] || [ "$owner" = "$uid" ]; } || return 1
                { [ "$((0$mode & 022))" -eq 0 ] || [ "$((0$mode & 01000))" -ne 0 ]; } || return 1
                case "$remaining" in */*) remaining=${remaining#*/} ;; *) remaining= ;; esac
            done
        }
        verify_leaf() {
            # Sticky directories protect only entries owned by trusted accounts.
            mode=$(stat -c '%a' -- "$1") || return 1
            if [ "$((0$mode & 022))" -ne 0 ]; then
                owner=$(stat -c '%u' -- "$2") || return 1
                uid=$(id -u) || return 1
                [ "$owner" = 0 ] || [ "$owner" = "$uid" ] || return 1
            fi
        }
        """;

    internal static ShellCommand LinuxPublishCommand(string source, string destination, FileRevision? expected,
        bool backup = false) => new($$"""
        (
            source={{LinuxPath(source)}}
            dest={{LinuxPath(destination)}}
            parent=$(dirname -- "$dest")
            {{(backup ? TrustedLinuxParent + "\nverify_parent \"$parent\" || exit 45" : "")}}
            exec 7<"$parent" && flock -x 7 || exit $?
            test ! -L "$source" && test -f "$source" && test ! -L "$dest" || exit 45
            if [ -e "$dest" ]; then test -f "$dest" || exit 45; fi
            {{(backup ? "if [ -e \"$dest\" ]; then verify_leaf \"$parent\" \"$dest\" || exit 45; fi" : "")}}
            {{(expected is null ? "" : $$"""
                actual=''
                if [ -e "$dest" ]; then
                    actual=$(bash -o pipefail -c 'dd if="$1" iflag=nofollow status=none | sha256sum' sh "$dest") || exit $?
                    actual=${actual%% *}
                fi
                if [ "$actual" != '{{expected.Sha256?.ToLowerInvariant()}}' ]; then
                    printf '%s\n' changed
                    exit 0
                fi
                """)}}
            {{(backup ? """
                if [ -e "$dest" ]; then
                    backup="$dest.bak"
                    test ! -L "$backup" || exit 45
                    if [ -e "$backup" ]; then test -f "$backup" || exit 45; fi
                    backup_stage=$(mktemp -d -- "$parent/.gantry-backup.XXXXXXXXXX") || exit $?
                    trap 'rm -f -- "$backup_stage/file"; rmdir -- "$backup_stage"' EXIT
                    metadata=$(stat -c '%u:%g:%a:%y' -- "$dest") || exit 49
                    cp -P --preserve=mode,ownership,timestamps -- "$dest" "$backup_stage/file" || exit 49
                    test ! -L "$backup_stage/file" && test -f "$backup_stage/file" || exit 45
                    # GNU cp may ignore failure to preserve ownership when run as an ordinary user.
                    copied_metadata=$(stat -c '%u:%g:%a:%y' -- "$backup_stage/file") || exit 49
                    [ "$metadata" = "$copied_metadata" ] || exit 49
                    test ! -L "$backup" || exit 45
                    if [ -e "$backup" ]; then
                        test -f "$backup" && verify_leaf "$parent" "$backup" || exit 45
                        mv -fT -- "$backup_stage/file" "$backup" || exit $?
                    else
                        mv -nT -- "$backup_stage/file" "$backup" || exit $?
                        test ! -e "$backup_stage/file" || exit 45
                    fi
                fi
                """ : "")}}
            mv -fT -- "$source" "$dest" && printf '%s\n' published
        )
        """);

    internal static ShellCommand WindowsStageDirectoryCommand(string path) =>
        WindowsFileCommands.WindowsStageDirectoryCommand(path);

    internal static ShellCommand WindowsPublishCommand(string source, string destination, FileRevision? expected,
        bool preserveStagedAccess = false, bool backup = false) =>
        WindowsFileCommands.WindowsPublishCommand(source, destination, expected, preserveStagedAccess, backup);

    private async ValueTask<ZeroingBuffer?> ReadWindowsShellAsync(string path, CancellationToken token)
    {
        var literal = await WindowsPathAsync(SftpFilePath(path), token).ConfigureAwait(false);
        var command = WindowsFileCommands.ReadFileCommand(literal);
        return await _fileShell.ReadFileAsync(command, token).ConfigureAwait(false);
    }

    private async ValueTask<RemoteFileStat?> StatWindowsShellAsync(string path, CancellationToken token)
    {
        var literal = await WindowsPathAsync(path, token).ConfigureAwait(false);
        var result = await ExecuteFileAsync(WindowsFileCommands.StatCommand(literal), token).ConfigureAwait(false);
        if (result.ExitCode == 44)
            return null;
        if (result.ExitCode != 0)
            throw new IOException("Could not stat the target file.");
        var lines = result.StandardOutput.TrimEnd().Split('\n');
        if (lines.Length != 3 || !Enum.TryParse<RemoteFileKind>(lines[0].TrimEnd('\r'), out var kind) ||
            !Enum.IsDefined(kind) || !long.TryParse(lines[1], CultureInfo.InvariantCulture, out var length) || length < 0 ||
            !long.TryParse(lines[2], CultureInfo.InvariantCulture, out var ticks) || ticks < 0 || ticks > DateTime.MaxValue.Ticks)
            throw new InvalidDataException("The SSH shell returned invalid file metadata.");

        return new RemoteFileStat(kind, length, new DateTimeOffset(ticks, TimeSpan.Zero));
    }

    private async ValueTask DeleteWindowsShellAsync(string path, CancellationToken token)
    {
        var literal = await WindowsPathAsync(SftpFilePath(path), token).ConfigureAwait(false);
        await RequireFileCommandAsync(WindowsFileCommands.DeleteFileCommand(literal), token).ConfigureAwait(false);
    }

    private async ValueTask<RemoteFileStat?> StatLinuxAsync(string path, CancellationToken token)
    {
        var result = await ExecuteFileAsync(new ShellCommand($$"""
            (
                file={{LinuxPath(path)}}
                if [ -L "$file" ]; then printf '%s\n' 'link'; exit 0; fi
                if [ ! -e "$file" ]; then exit 44; fi
                LC_ALL=C stat --printf='%F\n%s\n%Y\n%a' -- "$file"
            )
            """), token).ConfigureAwait(false);
        if (result.ExitCode == 44)
            return null;
        if (result.ExitCode != 0)
            throw new IOException("Could not stat the target file.");
        var lines = result.StandardOutput.Trim().Split('\n');
        if (lines[0] == "link")
            return new RemoteFileStat(RemoteFileKind.SymbolicLink, 0, DateTimeOffset.UnixEpoch);
        var kind = lines[0] switch
        {
            "regular file" or "regular empty file" => RemoteFileKind.File,
            "directory" => RemoteFileKind.Directory,
            _ => RemoteFileKind.Other
        };
        return new RemoteFileStat(kind, long.Parse(lines[1], CultureInfo.InvariantCulture),
            DateTimeOffset.FromUnixTimeSeconds(long.Parse(lines[2], CultureInfo.InvariantCulture)),
            (UnixFileMode)Convert.ToInt32(lines[3], 8));
    }

    private async ValueTask RequireFileCommandAsync(ShellCommand command, CancellationToken token)
    {
        if ((await ExecuteFileAsync(command, token).ConfigureAwait(false)).ExitCode != 0)
            throw new IOException("The target file operation failed.");
    }

    private ValueTask<CommandResult> ExecuteFileAsync(ShellCommand command, CancellationToken token)
    {
        ThrowIfDisposed();
        return _fileShell.ExecuteAsync(command, cancellationToken: token);
    }

    private static string LinuxPath(string path) => ShellProtocol.QuoteSh(ValidateLinuxFilePath(path));

    private static string ValidateLinuxFilePath(string path)
    {
        if (path.Any(char.IsControl))
            throw new ArgumentException("A Linux file path cannot contain control characters.", nameof(path));
        return path;
    }

    private async ValueTask<string> WindowsAbsolutePathAsync(string path, CancellationToken token)
    {
        var remote = SftpPath(path);
        if (remote.Split('/').Contains(".."))
            throw new IOException("Parent path traversal is not supported.");
        if (!remote.StartsWith('/'))
        {
            if (_sftp is not null)
                remote = _sftp.WorkingDirectory.TrimEnd('/') + "/" + remote;
            else
            {
                var literal = ShellProtocol.QuotePowerShell(remote.Replace('/', '\\'));
                var result = await ExecuteFileAsync(new ShellCommand(WindowsFileCommands.WindowsScript(
                    $"[Console]::Write($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath({literal}))")),
                    token).ConfigureAwait(false);
                if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
                    throw new IOException("Could not resolve the Windows file path.");
                remote = SftpPath(result.StandardOutput);
            }
        }
        return WindowsDrivePath(remote);
    }

    private static string WindowsDrivePath(string path)
    {
        if (path.Length < 4 || path[0] != '/' || !char.IsAsciiLetter(path[1]) || path[2] != ':' || path[3] != '/')
            throw new NotSupportedException("Windows file operations require a drive-qualified path.");
        return path[1..].Replace('/', '\\');
    }

    private async ValueTask<string> WindowsPathAsync(string path, CancellationToken token) =>
        ShellProtocol.QuotePowerShell(await WindowsAbsolutePathAsync(path, token).ConfigureAwait(false));

}
