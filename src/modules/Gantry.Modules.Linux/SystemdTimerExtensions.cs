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
    /// <remarks>Requires systemd and permission to manage system units. The service executes with the
    /// default system service identity. ExecStart and OnCalendar use systemd syntax, including its
    /// expansion rules. They must be supplied by the pipeline author, not untrusted input.
    /// This resource owns the two unit paths under /etc/systemd/system.</remarks>
    public static void EnsureSystemdTimer(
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
        {
            RemoveTimer(builder, timerName, timerPath, servicePath, prefix);
            return;
        }

        var service = builder.WriteFile(builder.Platform.Linux(servicePath),
            Encoding.UTF8.GetBytes($"[Service]\nType=oneshot\nExecStart={execStart}\n"),
            builder.Platform.Linux(UnitAccess), $"{prefix}: write service");
        var timer = builder.WriteFile(builder.Platform.Linux(timerPath),
            Encoding.UTF8.GetBytes($"[Timer]\nOnCalendar={onCalendar}\nPersistent={(persistent ? "true" : "false")}\n" +
                $"Unit={serviceName}\n\n[Install]\nWantedBy=timers.target\n"),
            builder.Platform.Linux(UnitAccess), $"{prefix}: write timer");

        // Reload on file changes, or when the manager still has stale unit data after a failed prior reload.
        var reload = builder.Reconcile("systemd-daemon-reload", $"{prefix}: reload units",
            builder.Platform.Linux(new ShellCommand(
                $"systemctl show --property=NeedDaemonReload --value -- {Quote(serviceName)} {Quote(timerName)}")),
            (result, values) =>
            {
                // A newly written unit may not yet be known to the manager.
                if (values.Read(service).Changed || values.Read(timer).Changed)
                    return new ReconcilePlan<bool>(true, true);
                if (result.ExitCode != 0)
                    throw new InvalidOperationException("Could not read systemd daemon reload status.");
                var flags = result.StandardOutput.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (flags.Length != 2 || flags.Any(flag => flag is not ("yes" or "no")))
                    throw new InvalidOperationException("Unexpected systemd daemon reload status.");
                return new ReconcilePlan<bool>(flags.Contains("yes"), true);
            }, (_, _) => new ShellCommand("systemctl daemon-reload"), dependencies: [service, timer]);

        builder.ServiceEnsure(builder.Platform.Linux(new SystemdServiceSpec(timerName, Enabled: true)),
            restartOnChange: [service, timer, reload], name: $"{prefix}: enable and start timer");
    }

    private static void RemoveTimer(StepBuilder builder, string timerName, string timerPath, string servicePath, string prefix)
    {
        // Do not stop or disable a same-named vendor timer if the locally managed timer file is absent.
        var timerFile = builder.ReadExec(builder.Platform.Linux(new ShellCommand(PresenceProbe(timerPath))),
            $"{prefix}: check timer file");
        var hasTimer = builder.Compute(timerFile, ReadPresence);
        builder.When(hasTimer, scope =>
        {
            var spec = scope.Platform.Linux(new SystemdServiceSpec(timerName));
            var current = scope.ReadService(spec, $"{prefix}: read timer state");
            scope.When(scope.Compute(current, value => value != ServiceState.Missing),
                loaded => loaded.ServiceEnsure(spec, ServiceState.Stopped, name: $"{prefix}: stop timer"));

            scope.Reconcile("systemd-timer-enabled", $"{prefix}: disable timer",
                scope.Platform.Linux(new ShellCommand($"systemctl is-enabled -- {Quote(timerName)}")),
                (result, _) => result.StandardOutput.Trim() switch
                {
                    "enabled" when result.ExitCode == 0 => new ReconcilePlan<bool>(true, false),
                    "enabled-runtime" when result.ExitCode == 0 => new ReconcilePlan<bool>(true, true),
                    "disabled" or "static" or "indirect" or "masked" or "masked-runtime" or "not-found" or "linked" or "linked-runtime" =>
                        new ReconcilePlan<bool>(false, false),
                    _ => throw new InvalidOperationException("Could not determine the timer enablement state.")
                },
                (runtime, _) => new ShellCommand($"systemctl disable {(runtime ? "--runtime " : "")}-- {Quote(timerName)}"));
        }, name: $"{prefix}: deactivate managed timer");

        builder.Reconcile("systemd-timer-files", $"{prefix}: remove units",
            builder.Platform.Linux(new ShellCommand(PresenceProbe(timerPath, servicePath))),
            (result, _) => new ReconcilePlan<bool>(ReadPresence(result), true),
            (_, _) => new ShellCommand(
                $"rm -f -- {Quote(timerPath)} {Quote(servicePath)} && systemctl daemon-reload"));
    }

    private static string PresenceProbe(params string[] paths) =>
        $"if {string.Join(" || ", paths.Select(path => $"[ -e {Quote(path)} ] || [ -L {Quote(path)} ]"))}; " +
        "then printf 'present\\n'; else printf 'absent\\n'; fi";

    private static bool ReadPresence(CommandResult result)
    {
        if (result.ExitCode != 0)
            throw new InvalidOperationException("Could not check systemd unit files.");
        return result.StandardOutput.Trim() switch
        {
            "present" => true,
            "absent" => false,
            _ => throw new InvalidOperationException("Unexpected systemd unit file status.")
        };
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
