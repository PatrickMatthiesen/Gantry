using System.Globalization;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Platform;
using Gantry.Transport.Shared;

namespace Gantry.Transport.WinRm;

internal sealed partial class WinRmTargetSession
{
    public async ValueTask<ReadOnlyMemory<byte>?> ReadFileAsync(string path,
        CancellationToken cancellationToken = default)
    {
        using var file = await ReadSecretFileAsync(path, cancellationToken).ConfigureAwait(false);
        return file is null ? (ReadOnlyMemory<byte>?)null : file.Bytes.ToArray();
    }

    public async ValueTask<ZeroingBuffer?> ReadSecretFileAsync(string path,
        CancellationToken cancellationToken = default)
    {
        var literal = await WindowsPathAsync(path, cancellationToken, file: true).ConfigureAwait(false);
        return await ReadFilePayloadAsync(WindowsFileCommands.ReadFileCommand(literal), cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<string> GetFileStagePathAsync(string destination, Guid token,
        CancellationToken cancellationToken = default)
    {
        // Resolve relative paths before creating the stage, so cleanup can use the same absolute path
        // even if a canceled operation requires a new PowerShell interpreter.
        var path = await WindowsAbsolutePathAsync(destination, cancellationToken, file: true).ConfigureAwait(false);
        return path[..(path.LastIndexOf('\\') + 1)] + $".gantry-{token:N}\\file";
    }

    public async ValueTask StageFileAsync(string stagedPath, ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken = default)
    {
        ValidateFileSize(content);
        var path = await WindowsAbsolutePathAsync(stagedPath, cancellationToken, file: true).ConfigureAwait(false);
        var directory = ShellProtocol.QuotePowerShell(StagingDirectory(path));
        // Like SSH's Windows file operations, staging requires a trusted parent directory.
        // A private NTFS DACL and reparse-point checks do not protect against an account
        // that can rename or replace the staging directory through its ancestors.
        var command = WindowsFileCommands.WindowsStageFileCommand(directory, content.Length);
        // ShellProtocol supplies chunks via stdin, not the command script or process arguments.
        var result = await ExecuteFileAsync(command, cancellationToken, standardInput: content).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new IOException("Could not create the staged file.");
    }

    public async ValueTask<CommandResult> ValidateStagedFileAsync(string stagedPath, string validateCommand,
        CancellationToken cancellationToken = default)
    {
        var path = await WindowsAbsolutePathAsync(stagedPath, cancellationToken, file: true).ConfigureAwait(false);
        return await ExecuteFileAsync(WindowsFileCommands.ValidationCommand(path, validateCommand), cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<bool> PublishStagedFileAsync(string stagedPath, string destinationPath,
        FileRevision? expected, bool preserveStagedAccess = false, CancellationToken cancellationToken = default,
        bool backup = false)
    {
        if (expected?.Sha256 is { } digest && (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("Expected a SHA-256 digest.", nameof(expected));
        var source = await WindowsAbsolutePathAsync(stagedPath, cancellationToken, file: true).ConfigureAwait(false);
        if (backup)
            _ = StagingDirectory(source);
        var command = WindowsPublishCommand(
            ShellProtocol.QuotePowerShell(source),
            await WindowsPathAsync(destinationPath, cancellationToken, file: true).ConfigureAwait(false),
            expected, preserveStagedAccess, backup);
        var result = await ExecuteFileAsync(command, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode == 0 && result.StandardOutput.Trim() is "published" or "changed")
            return result.StandardOutput.Trim() == "published";
        throw new IOException(backup
            ? "Could not publish the staged file atomically. Check that the source and backup are compatible regular files and their metadata can be preserved."
            : "Could not publish the staged file atomically.");
    }

    public async ValueTask DeleteStagedFileAsync(string stagedPath, CancellationToken cancellationToken = default)
    {
        var path = await WindowsAbsolutePathAsync(stagedPath, cancellationToken, file: true).ConfigureAwait(false);
        var directory = ShellProtocol.QuotePowerShell(StagingDirectory(path));
        await RequireFileCommandAsync(DeleteStagedFileCommand(directory), cancellationToken)
            .ConfigureAwait(false);
    }

    internal static ShellCommand WindowsPublishCommand(string source, string destination, FileRevision? expected,
        bool preserveStagedAccess = false, bool backup = false) =>
        WindowsFileCommands.WindowsPublishCommand(source, destination, expected, preserveStagedAccess, backup,
            backupInStage: true);

    internal static ShellCommand DeleteStagedFileCommand(string directory) =>
        WindowsFileCommands.DeleteWinRmStagedFileCommand(directory);

    public async ValueTask WriteFileAsync(string path, ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken = default)
    {
        ValidateFileSize(content);
        // Use a single absolute destination for the stage and publication.
        var destination = await WindowsAbsolutePathAsync(path, cancellationToken, file: true).ConfigureAwait(false);
        var staged = await GetFileStagePathAsync(destination, Guid.NewGuid(), cancellationToken).ConfigureAwait(false);
        var published = false;
        try
        {
            await StageFileAsync(staged, content, cancellationToken).ConfigureAwait(false);
            published = await PublishStagedFileAsync(staged, destination, null, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (!published)
                throw new IOException("Could not replace the target file atomically.");
        }
        finally
        {
            // The file channel is reopened when necessary. Do not reuse the canceled operation token.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await DeleteStagedFileAsync(staged, cleanup.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Preserve the original write exception. If publication succeeded, report
                // the failed cleanup instead of claiming the entire operation succeeded.
                if (published)
                    throw new IOException("Could not remove the staging directory after publication.");
            }
        }
    }

    public async ValueTask<bool> EnsureDirectoryAsync(string path, bool apply,
        CancellationToken cancellationToken = default, FileAccessSpec? access = null)
    {
        var literal = await WindowsPathAsync(path, cancellationToken).ConfigureAwait(false);
        return await ExecuteEnsureAsync(WindowsFileCommands.WindowsDirectoryCommand(literal, apply), cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<bool> EnsureSymlinkAsync(string path, string target, bool apply,
        CancellationToken cancellationToken = default, bool allowMissingParent = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        var literal = await WindowsPathAsync(path, cancellationToken, file: true).ConfigureAwait(false);
        return await ExecuteEnsureAsync(WindowsFileCommands.WindowsSymlinkCommand(
            literal, target.Replace('/', '\\'), apply, allowMissingParent), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<RemoteFileStat?> StatAsync(string path, CancellationToken cancellationToken = default)
    {
        var literal = await WindowsPathAsync(path, cancellationToken).ConfigureAwait(false);
        var result = await ExecuteFileAsync(WindowsFileCommands.StatCommand(literal), cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode == 44)
            return null;
        if (result.ExitCode != 0)
            throw new IOException("Could not stat the target file.");
        var lines = result.StandardOutput.TrimEnd().Split('\n');
        if (lines.Length != 3 || !Enum.TryParse<RemoteFileKind>(lines[0].TrimEnd('\r'), out var kind) ||
            !Enum.IsDefined(kind) || !long.TryParse(lines[1], CultureInfo.InvariantCulture, out var length) || length < 0 ||
            !long.TryParse(lines[2], CultureInfo.InvariantCulture, out var ticks) || ticks < 0 || ticks > DateTime.MaxValue.Ticks)
            throw new InvalidDataException("The WinRM shell returned invalid file metadata.");

        return new RemoteFileStat(kind, length, new DateTimeOffset(ticks, TimeSpan.Zero));
    }

    public async ValueTask AtomicReplaceAsync(string stagedPath, string destinationPath,
        CancellationToken cancellationToken = default)
    {
        if (!await PublishStagedFileAsync(stagedPath, destinationPath, null, preserveStagedAccess: true,
            cancellationToken).ConfigureAwait(false))
            throw new IOException("Could not replace the target file atomically.");
    }

    public async ValueTask<bool> DeleteFileAsync(string path, bool apply, CancellationToken cancellationToken = default)
    {
        var literal = await WindowsPathAsync(path, cancellationToken, file: true).ConfigureAwait(false);
        return await ExecuteEnsureAsync(WindowsFileCommands.DeleteFileCommand(literal, apply), cancellationToken)
            .ConfigureAwait(false);
    }

    public ValueTask ChmodAsync(string path, UnixFileMode mode, CancellationToken cancellationToken = default) =>
        ValueTask.FromException(new PlatformNotSupportedException("Unix file modes require a Linux target."));

    private async ValueTask<bool> ExecuteEnsureAsync(ShellCommand command, CancellationToken token)
    {
        var result = await ExecuteFileAsync(command, token).ConfigureAwait(false);
        if (result.ExitCode == 0 && result.StandardOutput.Trim() is "changed" or "unchanged")
            return result.StandardOutput.Trim() == "changed";
        throw new IOException(result.ExitCode switch
        {
            47 => "The symbolic link parent must exist. Create it with EnsureDirectory first.",
            48 => "The Windows symbolic link has a different target. Remove it outside Gantry before creating a replacement.",
            _ => "The target filesystem operation failed or encountered a conflicting or untrusted path."
        });
    }

    private async ValueTask RequireFileCommandAsync(ShellCommand command, CancellationToken token)
    {
        if ((await ExecuteFileAsync(command, token).ConfigureAwait(false)).ExitCode != 0)
            throw new IOException("The target file operation failed.");
    }

    private static string StagingDirectory(string path)
    {
        var separator = path.LastIndexOf('\\');
        if (separator < 0 || path[(separator + 1)..] != "file")
            throw new ArgumentException("Expected a private staging file.", nameof(path));
        var directory = path[..separator];
        var name = directory[(directory.LastIndexOf('\\') + 1)..];
        if (!name.StartsWith(".gantry-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(name.AsSpan(8), "N", out _))
            throw new ArgumentException("Expected a private staging directory.", nameof(path));
        return directory;
    }

    private static void ValidateFileSize(ReadOnlyMemory<byte> content)
    {
        if (content.Length > MaxFileSize)
            throw new IOException("WinRM file exceeds the configured size limit.");
    }

    private async ValueTask<string> WindowsAbsolutePathAsync(string path, CancellationToken token, bool file = false)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Any(char.IsControl))
            throw new ArgumentException("A Windows file path cannot contain control characters.", nameof(path));
        path = path.Replace('/', '\\');
        // Accept the drive alias also used by Gantry's Windows SSH transport.
        if (path.Length >= 4 && path[0] == '\\' && char.IsAsciiLetter(path[1]) && path[2] == ':' && path[3] == '\\')
            path = path[1..];
        var components = path.Split('\\');
        if (components.Contains(".."))
            throw new IOException("Parent path traversal is not supported.");
        if (file && components[^1] is "" or ".")
            throw new ArgumentException("The path must name a file.", nameof(path));
        if (!IsDriveQualified(path))
        {
            if (path.StartsWith('\\'))
                throw new NotSupportedException("Windows file operations require a drive-qualified path.");
            var literal = ShellProtocol.QuotePowerShell(path);
            var result = await ExecuteFileAsync(new ShellCommand(WindowsFileCommands.WindowsScript(
                $"[Console]::Write($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath({literal}))")),
                token).ConfigureAwait(false);
            if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
                throw new IOException("Could not resolve the Windows file path.");
            path = result.StandardOutput.Replace('/', '\\');
        }
        if (!IsDriveQualified(path))
            throw new NotSupportedException("Windows file operations require a drive-qualified path.");
        if (path.Any(char.IsControl) || path.Split('\\').Contains(".."))
            throw new IOException("Could not resolve the Windows file path.");
        if (file && path[(path.LastIndexOf('\\') + 1)..] is "" or ".")
            throw new ArgumentException("The path must name a file.", nameof(path));
        return path;
    }

    private static bool IsDriveQualified(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';

    private async ValueTask<string> WindowsPathAsync(string path, CancellationToken token, bool file = false) =>
        ShellProtocol.QuotePowerShell(await WindowsAbsolutePathAsync(path, token, file).ConfigureAwait(false));
}
