using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Transport.Shared;

namespace Gantry.Transport.Ssh;

public sealed partial class SshTargetSession
{
    public async ValueTask<bool> DeleteFileAsync(string path, bool apply, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var command = Target.Os == TargetOs.Linux
            ? LinuxDeleteFileCommand(path, apply)
            : WindowsDeleteFileCommand(await WindowsPathAsync(path, cancellationToken).ConfigureAwait(false), apply);
        return await ExecuteEnsureAsync(command, cancellationToken).ConfigureAwait(false);
    }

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

        return WindowsFileCommands.ValidationCommand(path, template);
    }

    // Walk one component at a time. realpath -ms is lexical, unlike realpath's default.
    // Reject traversal before normalization, since a removed component could be a link.
    private const string LinuxDirectoryWalk = """
        walk_directory() {
            missing_ok=${2:-0}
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
                    test -x "$checked_parent" || return 45
                    [ "$missing_ok" = 1 ] || test -w "$checked_parent" || return 45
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

    internal static ShellCommand LinuxDeleteFileCommand(string path, bool apply) => new($$"""
        (
            {{TrustedLinuxParent}}
            {{LinuxDirectoryWalk}}
            path={{LinuxPath(path)}}
            case "$path" in */|.|*/.) exit 45 ;; esac
            case "/$path/" in */../*) exit 45 ;; esac
            apply=0
            explicit_owner=0
            changed=0
            parent=$(dirname -- "$path") || exit $?
            walk_directory "$parent" 1 || exit $?
            if [ "$changed" = 1 ]; then printf '%s\n' unchanged; exit 0; fi
            (verify_parent "$parent") || exit 45
            test -x "$parent" || exit 45
            {{(apply ? """exec 7<"$parent" && flock -x 7 || exit $?""" : "")}}
            if kind=$(LC_ALL=C stat -c '%F' -- "$path" 2>&1); then
                case "$kind" in 'regular file'|'regular empty file'|'symbolic link') ;; *) exit 45 ;; esac
            else
                case "$kind" in *': No such file or directory') printf '%s\n' unchanged; exit 0 ;; *) exit 45 ;; esac
            fi
            verify_leaf "$parent" "$path" && test -w "$parent" || exit 45
            {{(apply ? """rm -f -- "$path" || exit $?""" : "")}}
            printf '%s\n' changed
        )
        """);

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

    internal static ShellCommand WindowsDeleteFileCommand(string path, bool apply) =>
        WindowsFileCommands.DeleteFileCommand(path, apply);

    internal static ShellCommand WindowsDirectoryCommand(string path, bool apply) =>
        WindowsFileCommands.WindowsDirectoryCommand(path, apply);

    internal static ShellCommand WindowsSymlinkCommand(string path, string target, bool apply,
        bool allowMissingParent = false) =>
        WindowsFileCommands.WindowsSymlinkCommand(path, target, apply, allowMissingParent);
}
