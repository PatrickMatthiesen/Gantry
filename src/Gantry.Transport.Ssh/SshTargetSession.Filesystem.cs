using System.Text;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;

namespace Gantry.Transport.Ssh;

public sealed partial class SshTargetSession
{
    public async ValueTask<bool> EnsureDirectoryAsync(string path, bool apply,
        CancellationToken cancellationToken = default, FileAccessSpec? access = null)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var command = Target.Os == TargetOs.Linux
            ? LinuxDirectoryCommand(path, apply, access as PosixFileAccess)
            : WindowsDirectoryCommand(await WindowsPathAsync(path, cancellationToken).ConfigureAwait(false), apply);
        return await ExecuteEnsureAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> EnsureSymlinkAsync(string path, string target, bool apply,
        CancellationToken cancellationToken = default, bool allowMissingParent = false)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        path = SftpFilePath(path);
        var command = Target.Os == TargetOs.Linux
            ? LinuxSymlinkCommand(path, target, apply, allowMissingParent)
            : WindowsSymlinkCommand(await WindowsPathAsync(path, cancellationToken).ConfigureAwait(false), target.Replace('/', '\\'), apply, allowMissingParent);
        return await ExecuteEnsureAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<bool> ExecuteEnsureAsync(ShellCommand command, CancellationToken token)
    {
        var result = await ExecuteFileAsync(command, token).ConfigureAwait(false);
        if (result.ExitCode == 0 && result.StandardOutput.Trim() is "changed" or "unchanged")
            return result.StandardOutput.Trim() == "changed";
        throw new IOException(result.ExitCode switch
        {
            46 => "Cannot set explicit directory ownership under a shared writable parent. Choose a private parent.",
            47 => "The symbolic link parent must exist. Create it with EnsureDirectory first.",
            48 => "The Windows symbolic link has a different target. Remove it outside Gantry before creating a replacement.",
            _ => "The target filesystem operation failed or encountered a conflicting or untrusted path."
        });
    }

    public async ValueTask<CommandResult> ValidateStagedFileAsync(string stagedPath, string validateCommand,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var path = Target.Os == TargetOs.Linux ? ValidateLinuxFilePath(stagedPath) :
            await WindowsAbsolutePathAsync(stagedPath, cancellationToken).ConfigureAwait(false);
        return await ExecuteFileAsync(ValidationCommand(path, validateCommand, Target.Os), cancellationToken).ConfigureAwait(false);
    }

    internal static ShellCommand ValidationCommand(string path, string template, TargetOs os)
    {
        if (!FileValidationTemplate.IsValid(template, os))
            throw new ArgumentException("Expected exactly one unquoted standalone %s placeholder.", nameof(template));

        // Bind the filename as data. A child process also isolates explicit exit, location,
        // environment changes and other shell state from the persistent file channel.
        const string variable = "GANTRY_VALIDATION_PATH";
        var environment = new Dictionary<string, string> { [variable] = path };
        if (os == TargetOs.Linux)
        {
            var script = template.Replace("%s", "\"$" + variable + "\"", StringComparison.Ordinal);
            return new ShellCommand($"sh -e -c {ShellProtocol.QuoteSh(script)}", environment);
        }

        var body = template.Replace("%s", "$env:" + variable, StringComparison.Ordinal);
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes($$"""
            $ErrorActionPreference = 'Stop'
            $PSNativeCommandUseErrorActionPreference = $true
            $global:LASTEXITCODE = 0
            try {
                & {
                {{body}}
                }
                $success = $?
            } catch {
                if ($_.Exception.GetType().Name -eq 'NativeCommandExitException') { exit $LASTEXITCODE }
                throw
            }
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            if (!$success) { exit 1 }
            exit 0
            """));
        return new ShellCommand(WindowsScript($$"""
            $executable = if ([IO.Path]::DirectorySeparatorChar -eq '/') { 'pwsh' }
                elseif ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh.exe' } else { 'powershell.exe' }
            # The child is authoritative for validation status. Route its diagnostic stderr
            # as text so the generic shell framing does not turn diagnostics into failure.
            $ErrorActionPreference = 'Continue'
            $PSNativeCommandUseErrorActionPreference = $false
            $global:LASTEXITCODE = $null
            & ([IO.Path]::Combine($PSHOME, $executable)) -NoLogo -NoProfile -NonInteractive -EncodedCommand '{{encoded}}' 2>&1 |
                ForEach-Object { if ($_ -is [Management.Automation.ErrorRecord]) { $_.ToString() } else { $_ } }
            if ($null -eq $LASTEXITCODE) { throw 'Could not launch the validator.' }
            """), environment);
    }

    // Walk one component at a time. realpath -ms is lexical, unlike realpath's default.
    // Reject traversal before normalization, since a removed component could be a link.
    private const string LinuxDirectoryWalk = """
        walk_directory() {
            case "/$1/" in */../*) return 45 ;; esac
            remaining=$(realpath -ms -- "$1") || return $?
            remaining=${remaining#/}
            checked=
            while [ -n "$remaining" ]; do
                component=${remaining%%/*}
                checked_parent=${checked:-/}
                checked="$checked/$component"
                (verify_parent "$checked_parent") || return 45
                if [ "$remaining" = "$component" ] && [ "$explicit_owner" = 1 ]; then
                    parent_mode=$(stat -c '%a' -- "$checked_parent") || return $?
                    [ "$((0$parent_mode & 022))" -eq 0 ] || return 46
                fi
                test ! -L "$checked" || return 45
                if [ ! -e "$checked" ]; then
                    test -w "$checked_parent" && test -x "$checked_parent" || return 45
                    changed=1
                    if [ "$apply" = 0 ]; then return 0; fi
                    mkdir -m "$directory_mode" -- "$checked" || return $?
                fi
                test ! -L "$checked" && test -d "$checked" || return 45
                (verify_leaf "$checked_parent" "$checked") || return 45
                case "$remaining" in */*) remaining=${remaining#*/} ;; *) remaining= ;; esac
            done
        }
        """;

    internal static ShellCommand LinuxDirectoryCommand(string path, bool apply, PosixFileAccess? access = null) => new($$"""
        (
            {{TrustedLinuxParent}}
            {{LinuxDirectoryWalk}}
            apply={{(apply ? 1 : 0)}}
            explicit_owner={{(access?.Owner is not null ? 1 : 0)}}
            mask=$(umask) || exit $?
            mask=$((0$mask | 022))
            umask "$(printf '%03o' "$mask")" || exit $?
            directory_mode=$(printf '%03o' "$((0777 & ~mask))")
            changed=0
            walk_directory {{LinuxPath(path)}} || exit $?
            if [ "$changed" = 1 ]; then printf '%s\n' changed; else printf '%s\n' unchanged; fi
        )
        """);

    internal static ShellCommand LinuxSymlinkCommand(string path, string target, bool apply,
        bool allowMissingParent = false) => new($$"""
        (
            {{TrustedLinuxParent}}
            {{LinuxDirectoryWalk}}
            path={{LinuxPath(path)}}
            target={{LinuxPath(target)}}
            case "/$path/" in */../*) exit 45 ;; esac
            apply=0
            explicit_owner=0
            changed=0
            parent=$(dirname -- "$path") || exit $?
            walk_directory "$parent" || exit $?
            if [ "$changed" = 1 ]; then
                {{(!apply && allowMissingParent ? "printf '%s\\n' changed; exit 0" : "exit 47")}}
            fi
            (verify_parent "$parent") || exit 45
            {{(apply ? """
                exec 7<"$parent" && flock -x 7 || exit $?
                """ : "")}}
            if [ -L "$path" ]; then
                actual=$(readlink -n -- "$path" && printf '.') || exit $?
                if [ "$actual" = "$target." ]; then printf '%s\n' unchanged; exit 0; fi
                verify_leaf "$parent" "$path" || exit 45
            elif [ -e "$path" ]; then exit 45
            fi
            test -w "$parent" && test -x "$parent" || exit 45
            {{(apply ? """
                if [ -L "$path" ]; then
                    # A private sibling prevents ln from treating a destination directory as a container.
                    stage=$(mktemp -d -- "$parent/.gantry-link.XXXXXXXXXX") || exit $?
                    trap 'rm -f -- "$stage/link"; rmdir -- "$stage"' EXIT
                    ln -sT -- "$target" "$stage/link" || exit $?
                    test -L "$path" || exit 45
                    mv -fT -- "$stage/link" "$path" || exit $?
                else
                    ln -sT -- "$target" "$path" || exit $?
                fi
                """ : "")}}
            printf '%s\n' changed
        )
        """);

    private const string WindowsDirectoryWalk = """
        function Find-GantryItem([string] $path) {
            try { Get-Item -LiteralPath $path -Force }
            catch [Management.Automation.ItemNotFoundException] {}
        }
        function Walk-GantryDirectory([string] $path, [bool] $apply) {
            $root = [IO.Path]::GetPathRoot($path)
            $current = $root
            $changed = $false
            $components = @($path.Substring($root.Length).Split([char]'\') | Where-Object { $_ })
            foreach ($component in @('') + $components) {
                if ($component) { $current = [IO.Path]::Combine($current, $component) }
                $item = Find-GantryItem $current
                if ($null -eq $item) {
                    $changed = $true
                    if (!$apply) { return $true }
                    [void][IO.Directory]::CreateDirectory($current)
                    $item = Find-GantryItem $current
                }
                if ($null -eq $item -or !$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    throw 'The path must name a directory without reparse points.'
                }
            }
            return $changed
        }
        """;

    internal static ShellCommand WindowsDirectoryCommand(string path, bool apply) => new(WindowsScript($$"""
        {{WindowsPathGuard}}
        {{WindowsDirectoryWalk}}
        $path = Get-GantryFullPath {{path}}
        if (Walk-GantryDirectory $path ${{(apply ? "true" : "false")}}) { 'changed' } else { 'unchanged' }
        """));

    internal static ShellCommand WindowsSymlinkCommand(string path, string target, bool apply,
        bool allowMissingParent = false)
    {
        if (target.Any(char.IsControl))
            throw new ArgumentException("A Windows symbolic link target cannot contain control characters.", nameof(target));
        return new(WindowsScript($$"""
            {{WindowsPathGuard}}
            {{WindowsDirectoryWalk}}
            $path = Get-GantryFullPath {{path}}
            $parent = [IO.Path]::GetDirectoryName($path)
            $target = {{ShellProtocol.QuotePowerShell(target)}}
            if (Walk-GantryDirectory $parent $false) {
                {{(!apply && allowMissingParent ? "'changed'; return" : "$global:LASTEXITCODE = 47; return")}}
            }
            $item = Find-GantryItem $path
            if ($null -ne $item) {
                if (!($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.LinkType -ne 'SymbolicLink') {
                    throw 'The path must name a symbolic link.'
                }
                $actual = if ($null -ne $item.LinkTarget) { $item.LinkTarget } else { [string]$item.Target }
                if ([string]::Equals($actual, $target, [StringComparison]::Ordinal)) { 'unchanged'; return }
                $global:LASTEXITCODE = 48
                return
            }
            {{(apply ? WindowsCreateSymlink : "")}}
            'changed'
            """));
    }

    private static string WindowsCreateSymlink => $$"""
        {{WindowsNativeFile}}
        $directoryTarget = if ([IO.Path]::IsPathRooted($target)) { $target } else { [IO.Path]::Combine($parent, $target) }
        $isDirectory = [IO.Directory]::Exists($directoryTarget) -or $target.EndsWith('\')
        [Gantry.AtomicFile]::CreateLink($path, $target, $isDirectory)
        """;
}
