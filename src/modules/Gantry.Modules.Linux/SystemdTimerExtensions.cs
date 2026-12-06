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
    /// <returns>The combined changes when present, or the unit removal/reload result when absent.</returns>
    /// <remarks>Requires systemd and permission to manage system units. The service executes with the
    /// default system service identity. ExecStart and OnCalendar use systemd syntax, including its
    /// expansion rules. They must be supplied by the pipeline author, not untrusted input.
    /// This resource owns the two unit paths under /etc/systemd/system.</remarks>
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

        var serviceName = id + ".service";
        var timerName = id + ".timer";
        var servicePath = "/etc/systemd/system/" + serviceName;
        var timerPath = "/etc/systemd/system/" + timerName;
        var prefix = name ?? $"Ensure systemd timer {id}";

        if (execStart is not null || state == LinuxResourceState.Present)
            ValidateField(execStart, nameof(execStart));
        if (onCalendar is not null || state == LinuxResourceState.Present)
            ValidateField(onCalendar, nameof(onCalendar));

        if (state == LinuxResourceState.Absent)
            return RemoveTimer(builder, timerName, serviceName, timerPath, servicePath, prefix);

        var service = builder.WriteFile(builder.Platform.Linux(servicePath),
            Encoding.UTF8.GetBytes($"[Service]\nType=oneshot\nExecStart={execStart}\n"),
            builder.Platform.Linux(UnitAccess), $"{prefix}: write service");
        var timer = builder.WriteFile(builder.Platform.Linux(timerPath),
            Encoding.UTF8.GetBytes($"[Timer]\nOnCalendar={onCalendar}\nPersistent={(persistent ? "true" : "false")}\n" +
                $"Unit={serviceName}\n\n[Install]\nWantedBy=timers.target\n"),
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
                var changed = units[0].NeedsReload || units[0].FragmentPath != servicePath ||
                    units[1].NeedsReload || units[1].FragmentPath != timerPath;
                return new ReconcilePlan<bool>(changed, true);
            }, (_, _) => new ShellCommand("systemctl daemon-reload"), dependencies: [service, timer]);

        var activated = builder.ServiceEnsure(builder.Platform.Linux(new SystemdServiceSpec(timerName, Enabled: true)),
            restartOnChange: [service, timer, reload], name: $"{prefix}: enable and start timer");
        var files = builder.Compute(service, timer, CombineChanges, $"{prefix}: file changes");
        var manager = builder.Compute(reload, activated, CombineChanges, $"{prefix}: manager changes");
        return builder.Compute(files, manager, CombineChanges, $"{prefix}: combined changes");
    }

    private static ChangeResult CombineChanges(ChangeResult first, ChangeResult second) =>
        new(first.Changed || second.Changed) { RebootRequired = first.RebootRequired || second.RebootRequired };

    private static ValueRef<ChangeResult> RemoveTimer(StepBuilder builder, string timerName, string serviceName,
        string timerPath, string servicePath, string prefix)
    {
        // Inspect both paths before any service action, including the associated service file.
        var files = builder.ReadExec(builder.Platform.Linux(new ShellCommand(PresenceProbe(timerPath, servicePath))),
            $"{prefix}: check timer file");
        var hasTimer = builder.Compute(files, ReadTimerPresence);
        builder.When(hasTimer, scope =>
        {
            // A local timer file may exist while the manager still has a cached vendor unit.
            // Never stop that vendor unit or a timer that the manager has not loaded.
            var unit = scope.ReadExec(scope.Platform.Linux(new ShellCommand(ManagerProbe(timerName))),
                $"{prefix}: check loaded timer");
            var isManaged = scope.Compute(unit, result => ReadManagerStates(result, 1)[0].FragmentPath == timerPath);
            scope.When(isManaged, managed =>
            {
                var spec = managed.Platform.Linux(new SystemdServiceSpec(timerName));
                var current = managed.ReadService(spec, $"{prefix}: read timer state");
                managed.When(managed.Compute(current, value => value != ServiceState.Missing),
                    loaded => loaded.ServiceEnsure(spec, ServiceState.Stopped, name: $"{prefix}: stop timer"));
            });

            scope.Reconcile("systemd-timer-enabled", $"{prefix}: disable timer",
                // Read the on-disk enablement state; --root=/ avoids a manager lookup that may report
                // a missing file as a generic D-Bus error instead of not-found (exit status 4).
                scope.Platform.Linux(new ShellCommand($"systemctl --root=/ is-enabled -- {Quote(timerName)}")),
                (result, _) => (result.StandardOutput.Trim(), result.ExitCode) switch
                {
                    ("enabled", 0) => new ReconcilePlan<bool>(true, false),
                    ("enabled-runtime", 0) => new ReconcilePlan<bool>(true, true),
                    ("static" or "indirect", 0) or
                    ("disabled" or "masked" or "masked-runtime" or "linked" or "linked-runtime", 1) or
                    ("not-found", 4) => new ReconcilePlan<bool>(false, false),
                    _ => throw new InvalidOperationException("Could not determine the timer enablement state.")
                },
                (runtime, _) => new ShellCommand($"systemctl disable {(runtime ? "--runtime " : "")}-- {Quote(timerName)}"));
        }, name: $"{prefix}: deactivate managed timer");

        return builder.Reconcile("systemd-timer-files", $"{prefix}: remove units",
            builder.Platform.Linux(new ShellCommand(RemovalProbe(timerName, serviceName, timerPath, servicePath))),
            (result, _) =>
            {
                if (result.ExitCode != 0)
                    throw new IOException("Could not check the managed systemd unit files.");
                if (result.StandardOutput.Trim() == "present")
                    return new ReconcilePlan<bool>(true, true);
                // Once both files are gone, only a cached local fragment can require a reload.
                // Do not restart, stop or disable the same-named vendor unit on retry.
                var units = ReadManagerStates(result, 2);
                return new ReconcilePlan<bool>(units[0].FragmentPath == timerPath ||
                    units[1].FragmentPath == servicePath, true);
            },
            (_, _) => new ShellCommand($$"""
                (
                {{CheckPaths(timerPath, servicePath)}}
                if [ "$timer_status" = 0 ] || [ "$service_status" = 0 ]; then
                    rm -f -- {{Quote(timerPath)}} {{Quote(servicePath)}} || exit $?
                fi
                systemctl daemon-reload
                )
                """));
    }

    private static string CheckPaths(string timerPath, string servicePath) => $$"""
        {{LinuxManagedFileChecks.CheckFunction}}
        timer_status=0
        check_file {{Quote(timerPath)}} || timer_status=$?
        case "$timer_status" in 0|44) ;; *) exit "$timer_status" ;; esac
        service_status=0
        check_file {{Quote(servicePath)}} || service_status=$?
        case "$service_status" in 0|44) ;; *) exit "$service_status" ;; esac
        """;

    private static string PresenceProbe(string timerPath, string servicePath) => $$"""
        (
        {{CheckPaths(timerPath, servicePath)}}
        printf '%s %s\n' "$timer_status" "$service_status"
        )
        """;

    private static bool ReadTimerPresence(CommandResult result)
    {
        if (result.ExitCode != 0)
            throw new IOException("Could not check the managed systemd unit files.");
        return result.StandardOutput.Trim() switch
        {
            "0 0" or "0 44" => true,
            "44 0" or "44 44" => false,
            _ => throw new IOException("Unexpected systemd unit file status.")
        };
    }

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
    private static string ManagerProbe(params string[] names) => $$"""
        (
        for unit in {{string.Join(" ", names.Select(Quote))}}; do
            status=0
            state=$(systemctl show --all --property=LoadState --property=NeedDaemonReload --property=FragmentPath -- "$unit") || status=$?
            printf '%s\n%s\n' "$status" "$state"
        done
        )
        """;

    private sealed record ManagerState(bool NeedsReload, string FragmentPath);

    private static ManagerState[] ReadManagerStates(CommandResult result, int count)
    {
        if (result.ExitCode != 0)
            throw new InvalidOperationException("Could not read systemd unit manager state.");
        var lines = result.StandardOutput.TrimEnd('\r', '\n').Split('\n', StringSplitOptions.TrimEntries);
        if (lines.Length != count * 4)
            throw new InvalidOperationException("Unexpected systemd unit manager state.");
        var units = new ManagerState[count];
        for (var index = 0; index < count; index++)
        {
            var status = lines[index * 4];
            var properties = lines.Skip(index * 4 + 1).Take(3).ToArray();
            var loadState = ReadProperty(properties, "LoadState");
            var reload = ReadProperty(properties, "NeedDaemonReload");
            var fragment = ReadProperty(properties, "FragmentPath");
            if ((status != "0" && !(status == "4" && loadState == "not-found" && fragment == "")) ||
                loadState.Length == 0 || reload is not ("yes" or "no"))
                throw new InvalidOperationException("Could not determine systemd unit manager state.");
            units[index] = new ManagerState(reload == "yes" || loadState == "not-found", fragment);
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
