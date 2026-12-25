using System.Text;
using System.Text.RegularExpressions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Modules.Linux;

public static class SystemdTimerExtensions
{
    private static readonly PosixFileAccess UnitAccess = new("root", "root",
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

    /// <summary>Manages a named systemd calendar timer and its associated oneshot service on Linux.</summary>
    /// <param name="builder">The step builder.</param>
    /// <param name="id">The common unit name without the .service or .timer suffix. Reserve this name for this resource.</param>
    /// <param name="execStart">The systemd ExecStart expression, not a shell script. Required when present.</param>
    /// <param name="onCalendar">The systemd OnCalendar expression. Required when present.</param>
    /// <param name="state">Present writes both units, enables and starts the timer. Absent stops and disables
    /// the managed timer and removes its unit files. It does not stop an already running oneshot service.</param>
    /// <param name="persistent">Whether missed calendar events are caught up on timer activation.</param>
    /// <param name="name">An optional step name prefix.</param>
    /// <returns>The combined changes from the managed timer operations.</returns>
    /// <remarks>Requires systemd and permission to manage system units. The service executes with the
    /// default system service identity. ExecStart and OnCalendar use systemd syntax, including its
    /// expansion rules. They must be supplied by the pipeline author, not untrusted input.
    /// This resource owns the two unit paths under /etc/systemd/system and their direct timers.target
    /// installation links.</remarks>
    public static ValueRef<ChangeResult> EnsureSystemdTimer(
        this StepBuilder builder, string id, string? execStart = null, string? onCalendar = null,
        LinuxResourceState state = LinuxResourceState.Present, bool persistent = true, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ValidateId(id);
        if (!Enum.IsDefined(state))
            throw new ArgumentOutOfRangeException(nameof(state));
        if (name is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var prefix = name ?? $"Ensure systemd timer {id}";

        if (state == LinuxResourceState.Absent)
        {
            if (execStart is not null)
                throw new ArgumentException("ExecStart is only valid when present.", nameof(execStart));
            if (onCalendar is not null)
                throw new ArgumentException("OnCalendar is only valid when present.", nameof(onCalendar));
            return RemoveTimer(builder, id, prefix);
        }
        ValidateField(execStart, nameof(execStart));
        ValidateField(onCalendar, nameof(onCalendar));

        return PresentTimer(builder, id,
            $"[Service]\nType=oneshot\nExecStart={execStart}\n",
            $"[Timer]\nOnCalendar={onCalendar}\nPersistent={(persistent ? "true" : "false")}\n" +
            $"Unit={id}.service\n\n[Install]\nWantedBy=timers.target\n", prefix);
    }

    /// <summary>Writes a systemd timer and its associated service from complete unit texts, then enables and starts the timer on Linux.</summary>
    /// <param name="builder">The step builder.</param>
    /// <param name="id">The common unit name without the .service or .timer suffix. Reserve this name for this resource.</param>
    /// <param name="units">The complete service and timer unit texts, written as UTF-8 without modification.</param>
    /// <param name="name">An optional step name prefix.</param>
    /// <returns>The combined changes from the managed timer operations.</returns>
    /// <remarks>Requires systemd and permission to manage system units. Supply trusted unit content that uses
    /// <paramref name="id"/> for both unit names and targets the associated service. The timer must declare
    /// WantedBy=timers.target in its [Install] section. The service must not declare installation links.
    /// Neither unit may declare additional installation targets, aliases or Also directives.
    /// This resource owns only the two unit files and direct timers.target installation links. It does not parse
    /// or validate systemd directives. Use the overload with state set to Absent to remove the managed timer
    /// and both unit files. Removal does not stop an already running service.</remarks>
    public static ValueRef<ChangeResult> EnsureSystemdTimer(
        this StepBuilder builder, string id, (string ServiceContent, string TimerContent) units, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ValidateId(id);
        if (name is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(units.ServiceContent);
        ArgumentException.ThrowIfNullOrWhiteSpace(units.TimerContent);

        return PresentTimer(builder, id, units.ServiceContent, units.TimerContent, name ?? $"Ensure systemd timer {id}");
    }

    private static ValueRef<ChangeResult> PresentTimer(StepBuilder builder, string id,
        string serviceContent, string timerContent, string prefix)
    {
        var serviceName = id + ".service";
        var timerName = id + ".timer";
        var servicePath = "/etc/systemd/system/" + serviceName;
        var timerPath = "/etc/systemd/system/" + timerName;
        var details = TimerDetails(timerName, serviceName, "present");
        var service = builder.WriteFile(builder.Platform.Linux(servicePath),
            Encoding.UTF8.GetBytes(serviceContent),
            builder.Platform.Linux(UnitAccess), $"{prefix}: write service");
        var timer = builder.WriteFile(builder.Platform.Linux(timerPath),
            Encoding.UTF8.GetBytes(timerContent),
            builder.Platform.Linux(UnitAccess), $"{prefix}: write timer");

        // A cached not-found unit (or a cached vendor fragment) can survive a failed prior reload,
        // even when the managed files are now correct on disk.
        var reload = builder.Reconcile("systemd-daemon-reload", $"{prefix}: reload units",
            builder.Platform.Linux(new ShellCommand(ManagerProbe(serviceName, timerName))),
            (result, values) =>
            {
                if (values.Read(service).Changed || values.Read(timer).Changed)
                    return new ReconcilePlan<bool>(true, true);
                var units = ReadManagerStates(result, 2);
                var changed = units[0].NeedsReload || !units[0].IsLoadedFrom(servicePath) ||
                    units[1].NeedsReload || !units[1].IsLoadedFrom(timerPath);
                return new ReconcilePlan<bool>(changed, true);
            }, (_, _) => new ShellCommand("systemctl daemon-reload"), dependencies: [service, timer],
            probeScope: TimerProbeScope, inspectionDetails: details);

        // A successful reload does not guarantee that systemd selected these fragments.
        // Defer verification during plan if a prior mutation is pending.
        var verified = builder.Reconcile("systemd-timer-fragments", $"{prefix}: verify loaded units",
            builder.Platform.Linux(new ShellCommand(ManagerProbe(timerName, serviceName))),
            (result, _) =>
            {
                var units = ReadManagerStates(result, 2);
                if (!units[0].IsLoadedFrom(timerPath) || !units[1].IsLoadedFrom(servicePath))
                    throw new InvalidOperationException("Systemd did not load the managed unit fragments.");
                return new ReconcilePlan<bool>(false, false);
            }, (_, _) => throw new InvalidOperationException("Fragment verification is read-only."),
            dependencies: [reload], probeScope: TimerProbeScope, inspectionDetails: details);

        // UnitFileState=enabled does not guarantee that the declared persistent boot link exists.
        var enabled = builder.Reconcile("systemd-timer-enabled", $"{prefix}: enable timer",
            builder.Platform.Linux(new ShellCommand(InstallationProbe(timerName, timerPath, servicePath,
                rejectPersistentConflict: true))),
            (result, _) => new ReconcilePlan<bool>(ReadInstallationLinks(result)[0] == '0', true),
            (_, _) => new ShellCommand(EnableApply(timerName, timerPath, servicePath)), dependencies: [verified],
            probeScope: TimerProbeScope, inspectionDetails: details);

        var activated = builder.ServiceEnsure(builder.Platform.Linux(new SystemdServiceSpec(timerName)),
            restartOnChange: [service, timer, reload, verified], name: $"{prefix}: start timer");
        var files = builder.Compute(service, timer, CombineChanges, $"{prefix}: file changes");
        var installation = builder.Compute(enabled, reload, CombineChanges, $"{prefix}: installation changes");
        var manager = builder.Compute(installation, activated, CombineChanges, $"{prefix}: manager changes");
        return builder.Compute(files, manager, CombineChanges, $"{prefix}: combined changes");
    }

    private static ChangeResult CombineChanges(ChangeResult first, ChangeResult second) =>
        new(first.Changed || second.Changed) { RebootRequired = first.RebootRequired || second.RebootRequired };

    private static ValueRef<ChangeResult> RemoveTimer(StepBuilder builder, string id, string prefix)
    {
        var serviceName = id + ".service";
        var timerName = id + ".timer";
        var servicePath = "/etc/systemd/system/" + serviceName;
        var timerPath = "/etc/systemd/system/" + timerName;
        var details = TimerDetails(timerName, serviceName, "absent");
        // Inspect both paths before any service action. Retain the stop result even if systemd
        // drops the cached local fragment after stopping and no installation files remain.
        var stopped = builder.Reconcile("systemd-timer-stop", $"{prefix}: stop timer",
            builder.Platform.Linux(new ShellCommand(StopProbe(timerName, timerPath, servicePath))),
            (result, _) =>
            {
                var unit = ReadManagerStates(result, 1, includeActiveState: true)[0];
                var changed = unit.IsLoadedFrom(timerPath) && (unit.ActiveState switch
                {
                    "active" => true,
                    "inactive" or "failed" => false,
                    _ => throw new InvalidOperationException("Could not determine managed timer activity.")
                });
                return new ReconcilePlan<bool>(changed, true);
            }, (_, _) => new ShellCommand($"systemctl stop -- {Quote(timerName)}"),
            probeScope: TimerProbeScope, inspectionDetails: details);

        // systemctl disable can remove links to a same-named vendor unit and other aliases.
        // Remove only the declared install links that directly reference our managed path.
        var disabled = builder.Reconcile("systemd-timer-enabled", $"{prefix}: disable timer",
            builder.Platform.Linux(new ShellCommand(InstallationProbe(timerName, timerPath, servicePath))),
            (result, _) =>
            {
                var links = ReadInstallationLinks(result);
                return new ReconcilePlan<string>(links != "0 0", links);
            },
            (links, _) => new ShellCommand(InstallationApply(timerName, timerPath, servicePath, links)),
            dependencies: [stopped], probeScope: TimerProbeScope, inspectionDetails: details);

        var removed = builder.Reconcile("systemd-timer-files", $"{prefix}: remove units",
            builder.Platform.Linux(new ShellCommand(RemovalProbe(timerName, serviceName, timerPath, servicePath))),
            (result, values) =>
            {
                if (result.ExitCode != 0)
                    throw new IOException("Could not check the managed systemd unit files.");
                if (result.StandardOutput.Trim() == "present")
                    return new ReconcilePlan<bool>(true, true);
                // Once both files are gone, reload for removed install links or a cached local fragment.
                // Do not restart, stop or disable the same-named vendor unit on retry.
                var units = ReadManagerStates(result, 2);
                return new ReconcilePlan<bool>(values.Read(disabled).Changed ||
                    units[0].FragmentPath == timerPath || units[1].FragmentPath == servicePath, true);
            },
            (_, _) => new ShellCommand($$"""
                (
                {{CheckPaths(timerPath, servicePath)}}
                if [ "$timer_status" = 0 ] || [ "$service_status" = 0 ]; then
                    rm -f -- {{Quote(timerPath)}} {{Quote(servicePath)}} || exit $?
                fi
                systemctl daemon-reload
                )
                """), dependencies: [disabled], probeScope: TimerProbeScope, inspectionDetails: details);
        var installation = builder.Compute(disabled, removed, CombineChanges, $"{prefix}: installation changes");
        return builder.Compute(stopped, installation, CombineChanges, $"{prefix}: combined changes");
    }

    private static ReconcileProbeScope TimerProbeScope { get; } =
        new(directories: ["/etc/systemd", "/run/systemd", "/usr/local/lib/systemd", "/usr/lib/systemd", "/lib/systemd"]);

    private static Dictionary<string, string> TimerDetails(string timer, string service, string state) =>
        new() { ["timerUnit"] = timer, ["serviceUnit"] = service, ["state"] = state };

    private static string CheckPaths(string timerPath, string servicePath) => $$"""
        {{LinuxManagedFileChecks.CheckFunction}}
        timer_status=0
        check_file {{Quote(timerPath)}} || timer_status=$?
        case "$timer_status" in 0|44) ;; *) exit "$timer_status" ;; esac
        service_status=0
        check_file {{Quote(servicePath)}} || service_status=$?
        case "$service_status" in 0|44) ;; *) exit "$service_status" ;; esac
        """;

    private static string StopProbe(string timerName, string timerPath, string servicePath) => $$"""
        (
        {{CheckPaths(timerPath, servicePath)}}
        {{ManagerProbe(true, timerName)}}
        )
        """;

    private static string ReadInstallationLinks(CommandResult result)
    {
        if (result.ExitCode != 0)
            throw new IOException("Could not determine managed timer installation links.");
        var links = result.StandardOutput.Trim();
        if (links is not ("0 0" or "1 0" or "0 1" or "1 1"))
            throw new IOException("Unexpected managed timer installation links.");
        return links;
    }

    private static string InstallationChecks(string timerName, string timerPath, string servicePath,
        bool rejectPersistentConflict = false) => $$"""
        {{CheckPaths(timerPath, servicePath)}}
        {{(rejectPersistentConflict ? "[ \"$timer_status $service_status\" = '0 0' ] || exit 45" : "")}}
        check_install_link() (
            # check_file verifies every ancestor; use a sibling path because it rejects symlinks.
            status=0
            check_file "${1%/*}/.gantry-link-check" || status=$?
            case "$status" in 0|44) ;; *) exit "$status" ;; esac
            export LC_ALL=C
            if kind=$(stat -c '%F' -- "$1" 2>&1); then
                [ "$kind" = 'symbolic link' ] || return 45
                # Preserve any trailing newlines in a symlink target.
                target=$(readlink -n -- "$1" && printf '.') || return 45
                if [ "$target" = {{Quote(timerPath + ".")}} ] || [ "$target" = "$2." ]; then
                    printf '1'
                else
                    # Never modify a link that points at a different fragment.
                    [ "$3" = 0 ] || return 45
                    printf '0'
                fi
            else
                case "$kind" in
                    *': No such file or directory') printf '0' ;;
                    *) return 45 ;;
                esac
            fi
        )
        persistent_link={{Quote("/etc/systemd/system/timers.target.wants/" + timerName)}}
        runtime_link={{Quote("/run/systemd/system/timers.target.wants/" + timerName)}}
        persistent_status=$(check_install_link "$persistent_link" {{Quote("../" + timerName)}} {{(rejectPersistentConflict ? "1" : "0")}}) || exit $?
        runtime_status=$(check_install_link "$runtime_link" {{Quote("../../../../etc/systemd/system/" + timerName)}} 0) || exit $?
        """;

    private static string InstallationProbe(string timerName, string timerPath, string servicePath,
        bool rejectPersistentConflict = false) => $$"""
        (
        {{InstallationChecks(timerName, timerPath, servicePath, rejectPersistentConflict)}}
        printf '%s %s\n' "$persistent_status" "$runtime_status"
        )
        """;

    private static string EnableApply(string timerName, string timerPath, string servicePath) => $$"""
        (
        installation_status() {{InstallationProbe(timerName, timerPath, servicePath, rejectPersistentConflict: true)}}
        links=$(installation_status) || exit $?
        case "$links" in '0 0'|'0 1') ;; *) exit 45 ;; esac
        systemctl enable -- {{Quote(timerName)}} || exit $?
        links=$(installation_status) || exit $?
        case "$links" in '1 0'|'1 1') ;; *) exit 45 ;; esac
        )
        """;

    private static string InstallationApply(string timerName, string timerPath, string servicePath, string links) => $$"""
        (
        {{InstallationChecks(timerName, timerPath, servicePath)}}
        [ "$persistent_status $runtime_status" = {{Quote(links)}} ] || exit 45
        if [ "$persistent_status" = 1 ]; then rm -- "$persistent_link" || exit $?; fi
        if [ "$runtime_status" = 1 ]; then rm -- "$runtime_link" || exit $?; fi
        )
        """;

    private static string RemovalProbe(string timerName, string serviceName, string timerPath, string servicePath) => $$"""
        (
        {{CheckPaths(timerPath, servicePath)}}
        if [ "$timer_status" = 0 ] || [ "$service_status" = 0 ]; then
            printf 'present\n'
        else
            {{ManagerProbe(timerName, serviceName)}}
        fi
        )
        """;

    // Query units individually so a not-found unit cannot obscure the other unit's status.
    // Preserve the exit code along with machine-readable properties; do not treat arbitrary errors as missing.
    private static string ManagerProbe(params string[] names) => ManagerProbe(false, names);

    private static string ManagerProbe(bool includeActiveState, params string[] names) => $$"""
        (
        for unit in {{string.Join(" ", names.Select(Quote))}}; do
            status=0
            state=$(systemctl show --all --property=LoadState --property=NeedDaemonReload --property=FragmentPath{{(includeActiveState ? " --property=ActiveState" : "")}} -- "$unit") || status=$?
            printf '%s\n%s\n' "$status" "$state"
        done
        )
        """;

    private sealed record ManagerState(bool NeedsReload, string FragmentPath, string LoadState, string? ActiveState)
    {
        public bool IsLoadedFrom(string path) => LoadState == "loaded" && FragmentPath == path;
    }

    private static ManagerState[] ReadManagerStates(CommandResult result, int count, bool includeActiveState = false)
    {
        if (result.ExitCode != 0)
            throw new InvalidOperationException("Could not read systemd unit manager state.");
        var lines = result.StandardOutput.TrimEnd('\r', '\n').Split('\n')
            .Select(line => line.TrimEnd('\r')).ToArray();
        var recordLength = includeActiveState ? 5 : 4;
        if (lines.Length != count * recordLength)
            throw new InvalidOperationException("Unexpected systemd unit manager state.");
        var units = new ManagerState[count];
        for (var index = 0; index < count; index++)
        {
            var status = lines[index * recordLength];
            var properties = lines.Skip(index * recordLength + 1).Take(recordLength - 1).ToArray();
            var loadState = ReadProperty(properties, "LoadState");
            var reload = ReadProperty(properties, "NeedDaemonReload");
            var fragment = ReadProperty(properties, "FragmentPath");
            if ((status != "0" && !(status == "4" && loadState == "not-found" && fragment == "")) ||
                loadState.Length == 0 || reload is not ("yes" or "no"))
                throw new InvalidOperationException("Could not determine systemd unit manager state.");
            units[index] = new ManagerState(reload == "yes" || loadState == "not-found", fragment, loadState,
                includeActiveState ? ReadProperty(properties, "ActiveState") : null);
        }
        return units;
    }

    private static string ReadProperty(string[] properties, string name)
    {
        var prefix = name + "=";
        var matches = properties.Where(property => property.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        return matches.Length == 1 ? matches[0][prefix.Length..] :
            throw new InvalidOperationException("Unexpected systemd unit manager properties.");
    }

    private static void ValidateId(string id)
    {
        if (id is null || id.Length > 247 || !Regex.IsMatch(id, @"\A[A-Za-z0-9][A-Za-z0-9_.-]*\z") ||
            id.EndsWith(".timer", StringComparison.Ordinal) || id.EndsWith(".service", StringComparison.Ordinal))
            throw new ArgumentException("Use a single systemd unit identifier without a unit suffix.", nameof(id));
    }

    private static void ValidateField(string? value, string parameter)
    {
        if (string.IsNullOrWhiteSpace(value) || value != value.Trim() ||
            value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029') || value.EndsWith('\\'))
            throw new ArgumentException("Use a nonempty single-line systemd field without a line continuation.", parameter);
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
