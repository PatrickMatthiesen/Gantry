using System.Globalization;
using System.Security.Cryptography;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Gantry.Transport.Ssh;

public sealed class SshTargetSession : ITargetSession
{
    private readonly PersistentShellChannel _shell;
    private readonly Func<ShellKind, CancellationToken, ValueTask<PersistentShellChannel>> _openShell;
    private readonly SftpClient? _sftp;
    private readonly SshClient? _ownedSsh;
    private readonly SemaphoreSlim _lifetime = new(1);
    private readonly Dictionary<string, SshTargetSession> _children = new(StringComparer.Ordinal);
    private int _disposed;

    internal SshTargetSession(TargetHost target, PersistentShellChannel shell,
        Func<ShellKind, CancellationToken, ValueTask<PersistentShellChannel>> openShell,
        SftpClient? sftp = null, SshClient? ownedSsh = null)
    {
        Target = target;
        _shell = shell;
        _openShell = openShell;
        _sftp = sftp;
        _ownedSsh = ownedSsh;
    }

    public TargetHost Target { get; }

    public async ValueTask<ReadOnlyMemory<byte>?> ReadFileAsync(string path, CancellationToken cancellationToken = default)
    {
        var sftp = GetSftp();
        try
        {
            await using var remote = await sftp.OpenAsync(SftpPath(path), FileMode.Open, FileAccess.Read, cancellationToken)
                .ConfigureAwait(false);
            using var output = new MemoryStream();
            try
            {
                await remote.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                return output.ToArray();
            }
            finally
            {
                if (output.TryGetBuffer(out var used))
                    CryptographicOperations.ZeroMemory(used.AsSpan());
            }
        }
        catch (SftpPathNotFoundException)
        {
            return (ReadOnlyMemory<byte>?)null;
        }
    }

    public async ValueTask WriteFileAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        await using var remote = await GetSftp().OpenAsync(SftpPath(path), FileMode.Create, FileAccess.Write, cancellationToken)
            .ConfigureAwait(false);
        await remote.WriteAsync(content, cancellationToken).ConfigureAwait(false);
        await remote.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<RemoteFileStat?> StatAsync(string path, CancellationToken cancellationToken = default)
    {
        var sftp = GetSftp();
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
                Target.Os == TargetOs.Linux ? GetUnixMode(attributes) : null);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    public async ValueTask AtomicReplaceAsync(string stagedPath, string destinationPath, CancellationToken cancellationToken = default)
    {
        var sftp = GetSftp();
        var source = SftpFilePath(stagedPath);
        var destination = SftpFilePath(destinationPath);
        if ((await FindEntryAsync(sftp, source, cancellationToken).ConfigureAwait(false))?.IsSymbolicLink == true ||
            (await FindEntryAsync(sftp, destination, cancellationToken).ConfigureAwait(false))?.IsSymbolicLink == true)
            throw new IOException("Atomic replacement requires paths without final symbolic links.");

        try
        {
            await Task.Run(() => sftp.RenameFile(source, destination, isPosix: true), cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException) when (Target.Os == TargetOs.Windows)
        {
            await ReplaceWindowsFileAsync(source, destination, cancellationToken).ConfigureAwait(false);
        }
        catch (SftpException exception) when (Target.Os == TargetOs.Windows &&
            exception.StatusCode is StatusCode.OperationUnsupported or StatusCode.Failure)
        {
            await ReplaceWindowsFileAsync(source, destination, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask ReplaceWindowsFileAsync(string source, string destination, CancellationToken cancellationToken)
    {
        var workingDirectory = GetSftp().WorkingDirectory.TrimEnd('/');
        string AbsolutePath(string path)
        {
            var absolute = path.StartsWith('/') ? path : workingDirectory + "/" + path;
            if (absolute.Length < 4 || !char.IsAsciiLetter(absolute[1]) || absolute[2] != ':' || absolute[3] != '/')
                throw new NotSupportedException("Windows atomic replacement requires a drive-qualified path.");
            return absolute[1..].Replace('/', '\\');
        }

        var script = "$ErrorActionPreference = 'Stop'; " +
            $"$source = [IO.Path]::GetFullPath({ShellProtocol.QuotePowerShell(AbsolutePath(source))}); " +
            $"$destination = [IO.Path]::GetFullPath({ShellProtocol.QuotePowerShell(AbsolutePath(destination))}); " +
            "if ([IO.Path]::GetDirectoryName($source) -ine [IO.Path]::GetDirectoryName($destination)) " +
            "{ throw 'Stage the file in the destination directory.' }; " +
            "if (-not [IO.File]::Exists($destination)) { [IO.File]::Move($source, $destination) } " +
            "elseif ($PSVersionTable.PSEdition -eq 'Core') { [IO.File]::Move($source, $destination, $true) } " +
            "else { " +
            "$sourceAcl = Get-Acl -LiteralPath $source; $destinationAcl = Get-Acl -LiteralPath $destination; " +
            "$sections = [Security.AccessControl.AccessControlSections]'Access, Owner, Group'; " +
            "if ($sourceAcl.GetSecurityDescriptorSddlForm($sections) -cne " +
            "$destinationAcl.GetSecurityDescriptorSddlForm($sections)) { " +
            "throw 'Atomic replacement would retain a different destination ACL.' }; " +
            "[IO.File]::Replace($source, $destination, [System.Management.Automation.Language.NullString]::Value) }";

        // Isolate the fallback from the caller's PowerShell variables and preferences.
        var result = await ExecuteAsync(new ShellCommand($"& {{ {script} }}"), cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new IOException("Windows could not replace the staged file atomically.");
    }

    public async ValueTask DeleteFileAsync(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            var entry = await FindEntryAsync(GetSftp(), SftpFilePath(path), cancellationToken).ConfigureAwait(false);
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
        var sftp = GetSftp();
        if (Target.Os != TargetOs.Linux)
            throw new PlatformNotSupportedException("Unix file modes require a Linux target.");
        if (((int)mode & ~0xFFF) != 0)
            throw new ArgumentOutOfRangeException(nameof(mode));

        // SSH.NET accepts octal digits in a decimal Int16, such as 600 for owner read/write.
        var permissions = short.Parse(Convert.ToString((int)mode, 8), CultureInfo.InvariantCulture);
        await Task.Run(() => sftp.ChangePermissions(SftpPath(path), permissions), cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken = default) =>
        ExecuteAsync(command, null, cancellationToken);

    public ValueTask<CommandResult> ExecuteAsync(
        ShellCommand command, string? workingDirectory, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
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
            var child = new SshTargetSession(Target, channel, _openShell, _sftp);
            _children[name] = child;
            return child;
        }
        finally
        {
            _lifetime.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try
            {
                await Task.WhenAll(_children.Values.Select(child => child.DisposeAsync().AsTask())
                    .Append(_shell.DisposeAsync().AsTask())).ConfigureAwait(false);
            }
            finally
            {
                _children.Clear();
                if (_ownedSsh is not null)
                {
                    try
                    {
                        _sftp?.Dispose();
                    }
                    finally
                    {
                        _ownedSsh.Dispose();
                    }
                }
            }
        }
        finally
        {
            _lifetime.Release();
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private SftpClient GetSftp()
    {
        ThrowIfDisposed();
        return _sftp ?? throw new InvalidOperationException("The target has no SFTP connection.");
    }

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

    private static UnixFileMode GetUnixMode(SftpFileAttributes attributes)
    {
        var mode = (UnixFileMode)0;
        if (attributes.OwnerCanRead) mode |= UnixFileMode.UserRead;
        if (attributes.OwnerCanWrite) mode |= UnixFileMode.UserWrite;
        if (attributes.OwnerCanExecute) mode |= UnixFileMode.UserExecute;
        if (attributes.GroupCanRead) mode |= UnixFileMode.GroupRead;
        if (attributes.GroupCanWrite) mode |= UnixFileMode.GroupWrite;
        if (attributes.GroupCanExecute) mode |= UnixFileMode.GroupExecute;
        if (attributes.OthersCanRead) mode |= UnixFileMode.OtherRead;
        if (attributes.OthersCanWrite) mode |= UnixFileMode.OtherWrite;
        if (attributes.OthersCanExecute) mode |= UnixFileMode.OtherExecute;
        if (attributes.IsUIDBitSet) mode |= UnixFileMode.SetUser;
        if (attributes.IsGroupIDBitSet) mode |= UnixFileMode.SetGroup;
        if (attributes.IsStickyBitSet) mode |= UnixFileMode.StickyBit;
        return mode;
    }
}
