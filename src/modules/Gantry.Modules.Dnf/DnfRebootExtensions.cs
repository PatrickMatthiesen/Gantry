using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Modules.Dnf;

public static class DnfRebootExtensions
{
    /// <summary>Reads whether DNF recommends rebooting a Linux target.</summary>
    /// <remarks>
    /// Requires RPM-packaged DNF 4 or DNF 5, the needs-restarting plugin, and writable scratch space under /var/tmp.
    /// DNF 4 reads the RPM database with repositories disabled. DNF 5 uses cached metadata for enabled repositories
    /// and fails if a repository's required metadata is unavailable.
    /// When run as root, the probe requires runuser and the nobody account.
    /// Both Changed and RebootRequired are true when DNF recommends a reboot. Pass the result to Reboot(ifChanged: ...).
    /// </remarks>
    public static ValueRef<ChangeResult> ReadDnfRebootRequired(this StepBuilder builder, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        name ??= "Read DNF reboot required";
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var script = """
            export LC_ALL=C
            dnf=$(command -v dnf || command -v dnf4 || command -v dnf5) || {
                printf '%s\n' 'DNF command was not found.' >&2
                exit 127
            }
            dnf=$(readlink -f -- "$dnf") || exit "$?"
            package=$(rpm -qf --qf '%{NAME} %{VERSION}\n' -- "$dnf" 2>/dev/null) || package=
            uid=$(id -u) || exit "$?"
            cd / || exit "$?"

            as_reader() {
                if [ "$uid" = 0 ]; then
                    runuser -u nobody -- env LC_ALL=C "$@"
                else
                    "$@"
                fi
            }

            case "$package" in
                'dnf 4.'*|'dnf4 4.'*|'python3-dnf 4.'*|'python3-dnf4 4.'*)
                    # DNF 4's reboot hint only needs the installed RPM database.
                    as_reader "$dnf" --cacheonly --disablerepo='*' --disableplugin='*' --enableplugin=needs_restarting --quiet needs-restarting -r
                    ;;
                'dnf5 5.'*)
                    # Run without root privileges to avoid creating /run/reboot-required.
                    as_reader sh -s -- "$dnf" <<'DNF5'
            scratch=$(mktemp -d /var/tmp/gantry-dnf-reboot.XXXXXX) || exit "$?"
            trap 'rm -rf -- "$scratch"' 0
            # DNF 5 can clone system metadata into its writable cache. Keep that copy and its logs temporary.
            export XDG_CACHE_HOME="$scratch/cache" XDG_STATE_HOME="$scratch/state"
            repos=$("$1" --cacheonly --quiet repo list --enabled) || exit "$?"
            if [ -z "$repos" ]; then
                printf '%s\n' 'The DNF 5 reboot probe requires at least one enabled repository.' >&2
                exit 2
            fi
            # A repo with skip_if_unavailable=true can otherwise be omitted without a warning in quiet mode.
            "$1" --cacheonly --quiet --setopt='*.skip_if_unavailable=false' needs-restarting
            DNF5
                    ;;
                *)
                    printf '%s\n' 'The DNF reboot probe requires RPM-packaged DNF 4 or DNF 5 with the needs-restarting plugin.' >&2
                    exit 2
                    ;;
            esac
            """;
        var command = new ShellCommand(script.ReplaceLineEndings("\n")) { PreserveShellState = false };
        var probe = builder.ReadExec(PlatformProfile<ShellCommand>.LinuxOnly(command), name: $"{name} probe");
        return builder.Compute(probe, result =>
        {
            if (result.ExitCode is not (0 or 1) || !string.IsNullOrWhiteSpace(result.StandardError))
                throw new InvalidOperationException(
                    $"DNF reboot probe failed (exit {result.ExitCode}). {result.StandardError.Trim()}");

            // DNF also returns 1 for command errors. Require the C-locale reboot hint to match the exit code.
            var lines = result.StandardOutput.ReplaceLineEndings("\n").Split('\n');
            var pending = Array.IndexOf(lines, "Reboot is required to fully utilize these updates.") >= 0;
            var clear = Array.IndexOf(lines, "Reboot should not be necessary.") >= 0;
            if (pending == clear || pending != (result.ExitCode == 1))
                throw new InvalidOperationException(
                    $"DNF reboot probe returned an inconclusive needs-restarting status (exit {result.ExitCode}).");

            return new ChangeResult(pending) { RebootRequired = pending };
        }, name: name);
    }
}
