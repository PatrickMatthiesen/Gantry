using System.Security.Cryptography;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Gantry.Transport.Ssh;

public sealed partial class SshTargetSession : ITargetSession
{
    internal const string RunAsProbe = "id -u && id -un";

    private readonly PersistentShellChannel _shell;
    private readonly PersistentShellChannel _fileShell;
    private readonly Func<ShellKind, CancellationToken, ValueTask<PersistentShellChannel>> _openShell;
    private readonly Func<CancellationToken, ValueTask<ITargetSession>>? _reopenSession;
    private readonly SftpClient? _sftp;
    private readonly SshClient? _ownedSsh;
    private readonly bool _preserveShellState;
    private readonly SshClient? _bastion;
    private readonly ForwardedPortLocal? _forward;
    private readonly Action<bool>? _finishPreflight;
    private readonly string? _runAsUser;
    private readonly SemaphoreSlim _lifetime = new(1);
    private readonly Dictionary<string, SshTargetSession> _children = new(StringComparer.Ordinal);
    private int _disposed;

    internal SshTargetSession(TargetHost target, PersistentShellChannel shell,
        Func<ShellKind, CancellationToken, ValueTask<PersistentShellChannel>> openShell,
        SftpClient? sftp = null, SshClient? ownedSsh = null, PersistentShellChannel? fileShell = null,
        SshClient? bastion = null, ForwardedPortLocal? forward = null,
        Func<CancellationToken, ValueTask<ITargetSession>>? reopenSession = null, bool preserveShellState = false,
        Action<bool>? finishPreflight = null, string? runAsUser = null)
    {
        Target = target;
        _shell = shell;
        _fileShell = fileShell ?? shell;
        _openShell = openShell;
        _sftp = sftp;
        _reopenSession = reopenSession;
        _preserveShellState = preserveShellState;
        _ownedSsh = ownedSsh;
        _bastion = bastion;
        _forward = forward;
        _finishPreflight = finishPreflight;
        _runAsUser = runAsUser;
    }

    public TargetHost Target { get; }

    public async ValueTask<ReadOnlyMemory<byte>?> ReadFileAsync(string path, CancellationToken cancellationToken = default)
    {
        using var file = await ReadSecretFileAsync(path, cancellationToken).ConfigureAwait(false);
        return file is null ? (ReadOnlyMemory<byte>?)null : file.Bytes.ToArray();
    }

    public async ValueTask<ZeroingBuffer?> ReadSecretFileAsync(string path, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (Target.Os == TargetOs.Linux)
        {
            var command = new ShellCommand($$"""
                (
                    file={{LinuxPath(path)}}
                    if [ -L "$file" ]; then exit 45; fi
                    if [ ! -e "$file" ]; then exit 44; fi
                    test -f "$file" || exit 45
                    exec bash -o pipefail -c 'dd if="$1" iflag=nofollow status=none | base64 -w0' sh "$file"
                )
                """);
            return await _fileShell.ReadFileAsync(command, cancellationToken).ConfigureAwait(false);
        }

        if (_sftp is null)
            return await ReadWindowsShellAsync(path, cancellationToken).ConfigureAwait(false);

        var remotePath = SftpFilePath(path);
        var sftp = _sftp;
        try
        {
            var entry = await FindEntryAsync(sftp, remotePath, cancellationToken).ConfigureAwait(false);
            if (entry is null)
                return null;
            if (!entry.IsRegularFile || entry.IsSymbolicLink)
                throw new IOException("The target path must name a regular file.");
            await using var remote = await sftp.OpenAsync(remotePath, FileMode.Open, FileAccess.Read, cancellationToken)
                .ConfigureAwait(false);
            var bytes = new byte[checked((int)entry.Attributes.Size)];
            try
            {
                await remote.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
                var extra = new byte[1];
                try
                {
                    if (await remote.ReadAsync(extra, cancellationToken).ConfigureAwait(false) != 0)
                        throw new IOException("The remote file changed while being read.");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(extra);
                }
                return new ZeroingBuffer(bytes);
            }
            catch
            {
                CryptographicOperations.ZeroMemory(bytes);
                throw;
            }
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    public async ValueTask WriteFileAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        var staged = await GetFileStagePathAsync(path, Guid.NewGuid(), cancellationToken).ConfigureAwait(false);
        try
        {
            await StageFileAsync(staged, content, cancellationToken).ConfigureAwait(false);
            if (!await PublishStagedFileAsync(staged, path, null, cancellationToken: cancellationToken).ConfigureAwait(false))
                throw new IOException("Could not replace the target file atomically.");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                if (!_fileShell.IsClosed)
                {
                    try
                    {
                        await DeleteStagedFileAsync(staged, cleanup.Token).ConfigureAwait(false);
                    }
                    catch (Exception) when (_fileShell.IsClosed)
                    {
                        // The channel closed during cleanup. Retry on a fresh channel.
                    }
                }

                if (_fileShell.IsClosed)
                {
                    try
                    {
                        await using var fresh = await _openShell(_fileShell.Shell, cleanup.Token).ConfigureAwait(false);
                        await fresh.ExecuteAsync(DeleteStagedFileCommand(staged), cancellationToken: cleanup.Token)
                            .ConfigureAwait(false);
                    }
                    catch (Exception) when (_reopenSession is not null && !cleanup.IsCancellationRequested)
                    {
                        await using var replacement = await _reopenSession(cleanup.Token).ConfigureAwait(false);
                        await replacement.DeleteStagedFileAsync(staged, cleanup.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception)
            {
                // Cleanup is best-effort and must preserve the original write exception.
            }
        }
    }

    public async ValueTask<RemoteFileStat?> StatAsync(string path, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (Target.Os == TargetOs.Linux)
            return await StatLinuxAsync(path, cancellationToken).ConfigureAwait(false);
        if (_sftp is null)
            return await StatWindowsShellAsync(path, cancellationToken).ConfigureAwait(false);

        var sftp = _sftp;
        try
        {
            var remotePath = SftpPath(path);
            ISftpFile? entry;
            try
            {
                entry = await FindEntryAsync(sftp, remotePath, cancellationToken).ConfigureAwait(false);
            }
            catch (SftpPermissionDeniedException)
            {
                entry = null;
            }
            var attributes = entry?.Attributes ??
                await sftp.GetAttributesAsync(remotePath, cancellationToken).ConfigureAwait(false);
            var kind = attributes.IsSymbolicLink ? RemoteFileKind.SymbolicLink
                : attributes.IsDirectory ? RemoteFileKind.Directory
                : attributes.IsRegularFile ? RemoteFileKind.File
                : RemoteFileKind.Other;

            return new RemoteFileStat(kind, attributes.Size, attributes.LastWriteTimeUtc,
                null);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    public async ValueTask AtomicReplaceAsync(string stagedPath, string destinationPath, CancellationToken cancellationToken = default)
    {
        if (!await PublishStagedFileAsync(stagedPath, destinationPath, null, preserveStagedAccess: true, cancellationToken).ConfigureAwait(false))
            throw new IOException("Could not replace the target file atomically.");
    }

    public async ValueTask DeleteFileAsync(string path, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (Target.Os == TargetOs.Linux)
        {
            await RequireFileCommandAsync(new ShellCommand($"rm -f -- {LinuxPath(path)}"), cancellationToken).ConfigureAwait(false);
            return;
        }
        if (_sftp is null)
        {
            await DeleteWindowsShellAsync(path, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            var entry = await FindEntryAsync(_sftp, SftpFilePath(path), cancellationToken).ConfigureAwait(false);
            if (entry?.IsDirectory == true)
                throw new IOException("The path names a directory.");
            if (entry is not null)
                await entry.DeleteAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            // Deleting an already absent path is safe to retry.
        }
    }

    // SSH.NET canonicalizes a path before GetAsync and DeleteFileAsync, which can
    // resolve the leaf symlink. Directory entries retain the actual leaf name.
    private async ValueTask<ISftpFile?> FindEntryAsync(SftpClient sftp, string path, CancellationToken cancellationToken)
    {
        var separator = path.LastIndexOf('/');
        var name = path[(separator + 1)..];
        if (name is "" or "." or "..")
            return null;

        var parent = separator < 0 ? "." : path[..(separator + 1)];
        ISftpFile? caseInsensitiveMatch = null;
        await foreach (var file in sftp.ListDirectoryAsync(parent, cancellationToken).ConfigureAwait(false))
        {
            if (name.Equals(file.Name, StringComparison.Ordinal))
                return file;
            if (Target.Os == TargetOs.Windows && name.Equals(file.Name, StringComparison.OrdinalIgnoreCase))
                caseInsensitiveMatch ??= file;
        }
        return caseInsensitiveMatch;
    }

    public async ValueTask ChmodAsync(string path, UnixFileMode mode, CancellationToken cancellationToken = default)
    {
        if (Target.Os != TargetOs.Linux)
            throw new PlatformNotSupportedException("Unix file modes require a Linux target.");
        if (((int)mode & ~0xFFF) != 0)
            throw new ArgumentOutOfRangeException(nameof(mode));

        await RequireFileCommandAsync(new ShellCommand($"chmod {Convert.ToString((int)mode, 8).PadLeft(5, '0')} -- {LinuxPath(path)}"),
            cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken = default) =>
        ExecuteAsync(command, null, cancellationToken);

    public ValueTask<CommandResult> ExecuteAsync(
        ShellCommand command, string? workingDirectory, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(command);
        if (_preserveShellState && _shell.Shell == ShellKind.Sh && command.PreserveShellState is null)
            command = command with { PreserveShellState = true };
        return _shell.ExecuteAsync(command, workingDirectory, cancellationToken);
    }

    public async ValueTask<bool> CheckElevationAsync(CancellationToken cancellationToken = default)
    {
        var script = Target.Os == TargetOs.Windows ? WindowsOsCommands.ElevationCheck.Script :
            _shell.Shell == ShellKind.Sh ? "test \"$(id -u)\" -eq 0" : "if ((id -u) -ne '0') { throw 'Not elevated.' }";
        var result = await ExecuteAsync(new ShellCommand(script), cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0 && (Target.Os != TargetOs.Windows ||
            result.StandardOutput.Trim().Equals("True", StringComparison.OrdinalIgnoreCase));
    }

    public async ValueTask<bool> CheckRunAsAsync(string user, CancellationToken cancellationToken = default)
    {
        if (_runAsUser is null || !string.Equals(_runAsUser, user, StringComparison.Ordinal))
            return false;
        var result = await ExecuteAsync(new ShellCommand(RunAsProbe), cancellationToken).ConfigureAwait(false);
        return MatchesRunAsAccount(result, user);
    }

    internal static bool MatchesRunAsAccount(CommandResult result, string user)
    {
        if (result.ExitCode != 0)
            return false;
        var lines = result.StandardOutput.TrimEnd('\r', '\n').Split('\n', 2);
        return lines.Length == 2 && uint.TryParse(lines[0], out var uid) &&
            (uid == 0) == (user == "root") && string.Equals(lines[1], user, StringComparison.Ordinal);
    }

    public async ValueTask<ITargetSession> OpenChildSessionAsync(
        string name, ShellKind? shell = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await _lifetime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_children.TryGetValue(name, out var previous) && Volatile.Read(ref previous._disposed) == 0)
                throw new InvalidOperationException("A child SSH session with that name is already open.");

            var channel = await _openShell(shell ?? _shell.Shell, cancellationToken).ConfigureAwait(false);
            var child = new SshTargetSession(Target, channel, _openShell, _sftp, fileShell: _fileShell,
                reopenSession: _reopenSession, preserveShellState: true, runAsUser: _runAsUser);
            _children[name] = child;
            return child;
        }
        finally
        {
            _lifetime.Release();
        }
    }

    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref _disposed, 1) == 0 ? DisposeClaimedSessionAsync() : ValueTask.CompletedTask;

    // Claim disposal before waiting on the lifetime lock so a second disposal
    // cannot block behind a reboot's abandoned cleanup.
    private async ValueTask DisposeClaimedSessionAsync(bool allowConnectionReuse = true)
    {
        await _lifetime.WaitAsync().ConfigureAwait(false);
        try
        {
            var canReuse = allowConnectionReuse && !_shell.IsClosed && !_fileShell.IsClosed;
            var channelsClosed = false;
            try
            {
                await Task.WhenAll(_children.Values.Select(child => child.DisposeAsync().AsTask())
                    .Append(_shell.DisposeAsync().AsTask())).ConfigureAwait(false);
                channelsClosed = true;
            }
            finally
            {
                _children.Clear();
                if (_finishPreflight is not null)
                {
                    var filesClosed = false;
                    try
                    {
                        _sftp?.Dispose();
                        filesClosed = true;
                    }
                    finally
                    {
                        _finishPreflight(canReuse && channelsClosed && filesClosed);
                    }
                }
                else if (_ownedSsh is not null)
                    DisposeConnections(_sftp, _ownedSsh, _bastion, _forward);
            }
        }
        finally
        {
            _lifetime.Release();
        }
    }

    internal static void DisposeConnections(SftpClient? sftp, SshClient? ssh, SshClient? bastion,
        ForwardedPortLocal? forward)
    {
        try
        {
            try { sftp?.Dispose(); }
            finally { ssh?.Dispose(); }
        }
        finally
        {
            try
            {
                if (forward?.IsStarted == true)
                    forward.Stop();
            }
            finally
            {
                try { bastion?.Dispose(); }
                finally { forward?.Dispose(); }
            }
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private string SftpFilePath(string path)
    {
        var remotePath = SftpPath(path);
        if (remotePath[(remotePath.LastIndexOf('/') + 1)..] is "" or "." or "..")
            throw new ArgumentException("The SFTP path must name a file.", nameof(path));
        return remotePath;
    }

    private string SftpPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Contains('\0'))
            throw new ArgumentException("An SFTP path cannot contain NUL.", nameof(path));
        if (Target.Os == TargetOs.Linux)
            return path;
        path = path.Replace('\\', '/');
        return path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '/'
            ? "/" + path
            : path;
    }

}
