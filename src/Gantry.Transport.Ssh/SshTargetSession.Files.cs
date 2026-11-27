using System.Globalization;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;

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
            var command = WindowsStageFileCommand(stagingDirectory, content.Length);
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
        FileRevision? expected, bool preserveStagedAccess = false, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (expected?.Sha256 is { } digest && (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("Expected a SHA-256 digest.", nameof(expected));
        var command = Target.Os == TargetOs.Linux
            ? LinuxPublishCommand(stagedPath, destinationPath, expected)
            : WindowsPublishCommand(await WindowsPathAsync(stagedPath, cancellationToken).ConfigureAwait(false),
                await WindowsPathAsync(destinationPath, cancellationToken).ConfigureAwait(false), expected, preserveStagedAccess);
        var result = await ExecuteFileAsync(command, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode == 0 && result.StandardOutput.Trim() is "published" or "changed")
            return result.StandardOutput.Trim() == "published";
        throw new IOException("Could not publish the staged file atomically.");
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
        return new ShellCommand(WindowsScript($$"""
            if ([IO.Directory]::Exists({{path}})) {
                $item = Get-Item -LiteralPath {{path}} -Force
                if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Invalid staging directory.' }
                [IO.File]::Delete({{file}})
                [IO.Directory]::Delete({{path}}, $false)
            }
            """));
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
        """;

    private static ShellCommand LinuxPublishCommand(string source, string destination, FileRevision? expected) => new($$"""
        (
            source={{LinuxPath(source)}}
            dest={{LinuxPath(destination)}}
            parent=$(dirname -- "$dest")
            exec 7<"$parent" && flock -x 7 || exit $?
            test ! -L "$source" && test -f "$source" && test ! -L "$dest" || exit 45
            if [ -e "$dest" ]; then test -f "$dest" || exit 45; fi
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
            mv -fT -- "$source" "$dest" && printf '%s\n' published
        )
        """);

    internal static ShellCommand WindowsStageDirectoryCommand(string path) =>
        new(WindowsScript(WindowsCreateStageDirectory(path)));

    private static string WindowsCreateStageDirectory(string path) => $$"""
            $directory = [IO.Path]::GetFullPath({{path}})
            $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($directory))
            if ($drive.DriveFormat -ne 'NTFS') { throw 'The staging directory requires NTFS.' }
            $parent = [IO.Directory]::GetParent($directory)
            while ($null -ne $parent) {
                if (!$parent.Exists -or ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    throw 'Stage files under an existing directory without reparse points.'
                }
                $parent = $parent.Parent
            }
            {{WindowsNativeFile}}
            $current = [Security.Principal.WindowsIdentity]::GetCurrent()
            try { [Gantry.AtomicFile]::CreatePrivateDirectory($directory, $current.User.Value) }
            finally { $current.Dispose() }
            """;

    private static ShellCommand WindowsStageFileCommand(string directory, int length) => new(WindowsScript($$"""
            {{WindowsCreateStageDirectory(directory)}}
            $file = [IO.File]::Open([IO.Path]::Combine($directory, 'file'), 'CreateNew', 'Write', 'None')
            try {
                $remaining = {{length.ToString(CultureInfo.InvariantCulture)}}
                $encoded = [char[]]::new({{ShellProtocol.PowerShellPayloadChunkSize / 3 * 4}})
                $writeFailure = $null
                [Console]::Write($__gantryPayloadReady)
                [Console]::Out.Flush()
                while ($remaining -gt 0) {
                    $count = [Math]::Min($remaining, {{ShellProtocol.PowerShellPayloadChunkSize}})
                    $width = 4 * [int][Math]::Ceiling($count / 3.0)
                    try {
                        if ([Console]::In.ReadBlock($encoded, 0, $width) -ne $width) { throw 'Incomplete file payload.' }
                        # Consume the payload even after a write error so the next command starts on a clean frame.
                        if ($null -eq $writeFailure) {
                            try {
                                $bytes = [Convert]::FromBase64CharArray($encoded, 0, $width)
                                try { $file.Write($bytes, 0, $bytes.Length) }
                                finally { [Array]::Clear($bytes, 0, $bytes.Length) }
                            } catch { $writeFailure = $_ }
                        }
                    } finally { [Array]::Clear($encoded, 0, $width) }
                    $remaining -= $count
                }
                if ($null -ne $writeFailure) { throw $writeFailure }
            } finally { $file.Dispose() }
            """));

    internal static ShellCommand WindowsPublishCommand(string source, string destination, FileRevision? expected,
        bool preserveStagedAccess = false) =>
        new(WindowsScript($$"""
            $source = [IO.Path]::GetFullPath({{source}})
            $destination = [IO.Path]::GetFullPath({{destination}})
            $sha = [Security.Cryptography.SHA256]::Create()
            try {
                $key = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($destination.ToUpperInvariant())))
            } finally { $sha.Dispose() }
            $mutex = [Threading.Mutex]::new($false, ('Global\Gantry.File.' + $key))
            $locked = $false
            try {
                try { $locked = $mutex.WaitOne([TimeSpan]::FromSeconds(30)) }
                catch [Threading.AbandonedMutexException] { $locked = $true }
                if (!$locked) { throw 'Could not lock the destination.' }
                $sourceItem = Get-Item -LiteralPath $source -Force
                $target = $null
                try { $target = Get-Item -LiteralPath $destination -Force }
                catch [Management.Automation.ItemNotFoundException] {}
                if ($sourceItem.PSIsContainer -or ($sourceItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                    ($null -ne $target -and ($target.PSIsContainer -or ($target.Attributes -band [IO.FileAttributes]::ReparsePoint)))) {
                    throw 'Atomic publication requires regular files.'
                }
                {{(expected is null ? "" : $$"""
                    $actual = if ($null -ne $target) { (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash } else { '' }
                    if ($actual -ine '{{expected.Sha256}}') { 'changed'; return }
                    """)}}
                {{WindowsNativeFile}}
                {{(preserveStagedAccess ? "" : """
                    # An empty sibling receives the destination directory's file inheritance.
                    $parent = [IO.Path]::GetDirectoryName($destination)
                    $reference = [IO.Path]::Combine($parent, '.gantry-acl-' + [Guid]::NewGuid().ToString('N'))
                    $file = [IO.FileStream]::new($reference, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None, 4096, [IO.FileOptions]::DeleteOnClose)
                    try { [Gantry.AtomicFile]::SetInheritedDacl($source, $file.SafeFileHandle) }
                    finally { $file.Dispose() }
                    """)}}
                # REPLACE_EXISTING, without COPY_ALLOWED. This renames the staged file with its own DACL.
                if (![Gantry.AtomicFile]::Move($source, $destination, 1)) {
                    throw [ComponentModel.Win32Exception]::new([Runtime.InteropServices.Marshal]::GetLastWin32Error())
                }
                'published'
            } finally {
                if ($locked) { $mutex.ReleaseMutex() }
                $mutex.Dispose()
            }
            """));

    private const string WindowsNativeFile = """
        if (-not ('Gantry.AtomicFile' -as [type])) {
            Add-Type -TypeDefinition @'
        using System;
        using System.ComponentModel;
        using System.Runtime.InteropServices;
        using Microsoft.Win32.SafeHandles;

        namespace Gantry
        {
            public static class AtomicFile
            {
                [StructLayout(LayoutKind.Sequential)]
                private struct SecurityAttributes
                {
                    public int Length;
                    public IntPtr Descriptor;
                    public int InheritHandle;
                }

                [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW",
                    CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
                private static extern bool ConvertDescriptor(string text, uint revision, out IntPtr descriptor, IntPtr size);

                [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode,
                    SetLastError = true, ExactSpelling = true)]
                private static extern bool CreateDirectory(string path, ref SecurityAttributes attributes);

                [DllImport("kernel32.dll")]
                private static extern IntPtr LocalFree(IntPtr memory);

                [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode,
                    SetLastError = true, ExactSpelling = true)]
                public static extern bool Move(string source, string destination, uint flags);

                [DllImport("advapi32.dll", EntryPoint = "SetFileSecurityW", CharSet = CharSet.Unicode,
                    SetLastError = true, ExactSpelling = true)]
                private static extern bool SetFileSecurity(string path, uint information, IntPtr descriptor);

                [DllImport("advapi32.dll")]
                private static extern int GetSecurityInfo(SafeFileHandle handle, int objectType, uint information,
                    IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr descriptor);

                public static void SetInheritedDacl(string path, SafeFileHandle reference)
                {
                    const int fileObject = 1;
                    const uint dacl = 0x00000004;
                    const uint unprotectedDacl = 0x20000000;
                    IntPtr descriptor;
                    var result = GetSecurityInfo(reference, fileObject, dacl, IntPtr.Zero, IntPtr.Zero,
                        IntPtr.Zero, IntPtr.Zero, out descriptor);
                    if (result != 0)
                        throw new Win32Exception(result);

                    try
                    {
                        // Apply the prepared DACL directly without inheriting from the staging directory.
                        if (!SetFileSecurity(path, dacl | unprotectedDacl, descriptor))
                            throw new Win32Exception(Marshal.GetLastWin32Error());
                    }
                    finally { LocalFree(descriptor); }
                }

                public static void CreatePrivateDirectory(string path, string userSid)
                {
                    var sddl = "D:P(A;OICI;FA;;;" + userSid + ")(A;OICI;FA;;;SY)";
                    IntPtr descriptor;
                    if (!ConvertDescriptor(sddl, 1, out descriptor, IntPtr.Zero))
                        throw new Win32Exception(Marshal.GetLastWin32Error());

                    try
                    {
                        var attributes = new SecurityAttributes
                        {
                            Length = Marshal.SizeOf(typeof(SecurityAttributes)),
                            Descriptor = descriptor,
                            InheritHandle = 0
                        };
                        if (!CreateDirectory(path, ref attributes))
                            throw new Win32Exception(Marshal.GetLastWin32Error());
                    }
                    finally
                    {
                        LocalFree(descriptor);
                    }
                }
            }
        }
        '@
        }
        """;

    private static string WindowsFileItem(string path) => $$"""
        $path = {{path}}
        $item = $null
        try { $item = Get-Item -LiteralPath $path -Force }
        catch [Management.Automation.ItemNotFoundException] {}
        """;

    private async ValueTask<ZeroingBuffer?> ReadWindowsShellAsync(string path, CancellationToken token)
    {
        var literal = await WindowsPathAsync(SftpFilePath(path), token).ConfigureAwait(false);
        var command = new ShellCommand(WindowsScript($$"""
            {{WindowsFileItem(literal)}}
            if ($null -eq $item) { $global:LASTEXITCODE = 44; return }
            if ($item -isnot [IO.FileInfo] -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'The target path must name a regular file.'
            }
            try { $file = [IO.File]::Open($path, 'Open', 'Read', 'Read') }
            catch [IO.FileNotFoundException] { $global:LASTEXITCODE = 44; return }
            catch [IO.DirectoryNotFoundException] { $global:LASTEXITCODE = 44; return }
            try {
                $bytes = [byte[]]::new({{ShellProtocol.PowerShellPayloadChunkSize}})
                $encoded = [char[]]::new({{ShellProtocol.PowerShellPayloadChunkSize / 3 * 4}})
                try {
                    # Fill each chunk so only the last block has Base64 padding.
                    do {
                        $count = 0
                        while ($count -lt $bytes.Length) {
                            $read = $file.Read($bytes, $count, $bytes.Length - $count)
                            if ($read -eq 0) { break }
                            $count += $read
                        }
                        if ($count -gt 0) {
                            $width = [Convert]::ToBase64CharArray($bytes, 0, $count, $encoded, 0)
                            [Console]::Write($encoded, 0, $width)
                        }
                    } while ($count -eq $bytes.Length)
                } finally {
                    [Array]::Clear($bytes, 0, $bytes.Length)
                    [Array]::Clear($encoded, 0, $encoded.Length)
                }
            } finally { $file.Dispose() }
            """));
        return await _fileShell.ReadFileAsync(command, token).ConfigureAwait(false);
    }

    private async ValueTask<RemoteFileStat?> StatWindowsShellAsync(string path, CancellationToken token)
    {
        var literal = await WindowsPathAsync(path, token).ConfigureAwait(false);
        var result = await ExecuteFileAsync(new ShellCommand(WindowsScript($$"""
            {{WindowsFileItem(literal)}}
            if ($null -eq $item) { $global:LASTEXITCODE = 44; return }
            $length = 0
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { $kind = 'SymbolicLink' }
            elseif ($item.PSIsContainer) { $kind = 'Directory' }
            elseif ($item -is [IO.FileInfo]) { $kind = 'File'; $length = $item.Length }
            else { $kind = 'Other' }
            [Console]::WriteLine($kind)
            [Console]::WriteLine($length.ToString([CultureInfo]::InvariantCulture))
            [Console]::WriteLine($item.LastWriteTimeUtc.Ticks.ToString([CultureInfo]::InvariantCulture))
            """)), token).ConfigureAwait(false);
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
        await RequireFileCommandAsync(new ShellCommand(WindowsScript($$"""
            {{WindowsFileItem(literal)}}
            if ($null -eq $item) { return }
            if ($item.PSIsContainer) { throw 'The path names a directory.' }
            [IO.File]::Delete($path)
            """)), token).ConfigureAwait(false);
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
        if (!remote.StartsWith('/'))
        {
            if (_sftp is not null)
                remote = _sftp.WorkingDirectory.TrimEnd('/') + "/" + remote;
            else
            {
                var literal = ShellProtocol.QuotePowerShell(remote.Replace('/', '\\'));
                var result = await ExecuteFileAsync(new ShellCommand(WindowsScript(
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

    private static string WindowsScript(string script) => $"& {{ $ErrorActionPreference = 'Stop';\n{script}\n}}";
}
