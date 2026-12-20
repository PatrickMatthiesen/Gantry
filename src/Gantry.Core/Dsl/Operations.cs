using System.Collections.Immutable;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;

namespace Gantry.Core.Dsl;

public abstract partial class StepBuilder
{
    public ValueRef<ReadOnlyMemory<byte>?> ReadFile(PlatformProfile<string> path, string? name = null) =>
        AddOutput<ReadOnlyMemory<byte>?>(name, Describe("Read file", path, value => value),
            output => new ReadFileNode(output.Name, path, output));

    public ValueRef<ReadOnlyMemory<byte>?> ReadFile(ValueRef<string> path, string? name = null) =>
        ReadFile(PlatformProfile<string>.FromValue(path), name);

    public ValueRef<ServiceState> ReadService(PlatformProfile<ServiceSpec> service, string? name = null) =>
        AddOutput<ServiceState>(name, Describe("Read service", service, spec => spec.Name),
            output => new ReadServiceNode(output.Name, service, output));

    public ValueRef<CommandResult> ReadExec(PlatformProfile<ShellCommand> command, string? name = null, bool redacted = false) =>
        AddOutput<CommandResult>(name, "Probe shell command",
            output => new ReadExecNode(output.Name, command, output) { Redacted = redacted });

    public ValueRef<CommandResult> ReadExec(ShellCommand command, string? name = null, bool redacted = false) =>
        ReadExec(Platform.Select(command, command), name, redacted);

    public ValueRef<CommandResult> ReadExec(ValueRef<ShellCommand> command, string? name = null, bool redacted = false) =>
        ReadExec(PlatformProfile<ShellCommand>.FromValue(command), name, redacted);

    /// <summary>Probes current target state and conditionally reconciles it with a shell command.</summary>
    /// <remarks>
    /// Like ReadExec, the probe must be read-only. The decision receives the full probe result, including its exit code.
    /// Plan evaluates the decision without building or executing the apply command. Apply probes again, evaluates the
    /// decision with fresh state, and builds and executes the apply command only when Changed is true. The engine
    /// checks its exit code. A successful command reports a change unless the optional result callback maps its
    /// successful result to a different ChangeResult. Plan defers the probe when a prior mutation or dependency
    /// is pending. The returned value represents the actual apply result, not a predicted change from plan.
    /// Callbacks must declare every value reference they read in dependencies. Decision summaries are for display,
    /// must not contain sensitive data, and are suppressed when redacted is true.
    /// </remarks>
    public ValueRef<ChangeResult> Reconcile<TState>(
        string kind, string name, PlatformProfile<ShellCommand> probe,
        Func<CommandResult, IValueReader, ReconcilePlan<TState>> decide,
        Func<TState, IValueReader, ShellCommand> apply,
        IEnumerable<ValueRef>? dependencies = null, bool redacted = false,
        Func<CommandResult, ChangeResult>? result = null) =>
        Reconcile(kind, name, null, probe, decide, apply, dependencies, redacted, result);

    /// <summary>Probes target state and conditionally reconciles it with a shell command.</summary>
    /// <remarks>
    /// Supply static, public display text in <paramref name="planDetails"/> to show it in the plan even when
    /// the probe is deferred. The text must contain no sensitive data or control characters.
    /// Redaction and probe secret bindings suppress the details.
    /// </remarks>
    public ValueRef<ChangeResult> Reconcile<TState>(
        string kind, string name, string? planDetails, PlatformProfile<ShellCommand> probe,
        Func<CommandResult, IValueReader, ReconcilePlan<TState>> decide,
        Func<TState, IValueReader, ShellCommand> apply,
        IEnumerable<ValueRef>? dependencies = null, bool redacted = false,
        Func<CommandResult, ChangeResult>? result = null) =>
        Reconcile(kind, name, planDetails, null, probe, decide, apply, dependencies, redacted, result);

    /// <summary>Reconciles target state and supplies public details for offline inspection.</summary>
    /// <remarks>
    /// <paramref name="inspectionDetails"/> is copied when the step is declared. Supply only static,
    /// public declaration metadata. Keep credentials, environment values, scripts, and target state out of these details.
    /// <paramref name="planDetails"/> remains a separate display string for plan.
    /// </remarks>
    public ValueRef<ChangeResult> Reconcile<TState>(
        string kind, string name, string? planDetails, IReadOnlyDictionary<string, string>? inspectionDetails,
        PlatformProfile<ShellCommand> probe,
        Func<CommandResult, IValueReader, ReconcilePlan<TState>> decide,
        Func<TState, IValueReader, ShellCommand> apply,
        IEnumerable<ValueRef>? dependencies = null, bool redacted = false,
        Func<CommandResult, ChangeResult>? result = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(decide);
        ArgumentNullException.ThrowIfNull(apply);
        if (planDetails?.Any(char.IsControl) == true)
            throw new ArgumentException("Reconcile plan details must not contain control characters.", nameof(planDetails));

        return AddOutput<ChangeResult>(name, name,
            output => new ReconcileNode<TState>(output.Name, kind, probe, decide, apply,
                dependencies?.ToImmutableArray() ?? [], output)
            {
                Redacted = redacted,
                Result = result,
                PlanDetails = planDetails,
                InspectionDetails = inspectionDetails?.ToImmutableDictionary(StringComparer.Ordinal)
            });
    }

    /// <summary>Reconciles state with the same read-only probe on all platforms.</summary>
    public ValueRef<ChangeResult> Reconcile<TState>(
        string kind, string name, ShellCommand probe,
        Func<CommandResult, IValueReader, ReconcilePlan<TState>> decide,
        Func<TState, IValueReader, ShellCommand> apply,
        IEnumerable<ValueRef>? dependencies = null, bool redacted = false,
        Func<CommandResult, ChangeResult>? result = null) =>
        Reconcile(kind, name, Platform.Select(probe, probe), decide, apply, dependencies, redacted, result);

    /// <summary>Reconciles state using a read-only probe command computed for the current target.</summary>
    public ValueRef<ChangeResult> Reconcile<TState>(
        string kind, string name, ValueRef<ShellCommand> probe,
        Func<CommandResult, IValueReader, ReconcilePlan<TState>> decide,
        Func<TState, IValueReader, ShellCommand> apply,
        IEnumerable<ValueRef>? dependencies = null, bool redacted = false,
        Func<CommandResult, ChangeResult>? result = null) =>
        Reconcile(kind, name, PlatformProfile<ShellCommand>.FromValue(probe), decide, apply, dependencies, redacted, result);

    /// <summary>Polls a file and returns the contents that satisfy the predicate.</summary>
    public ValueRef<ReadOnlyMemory<byte>?> WaitUntil(
        PlatformProfile<string> probe, Func<ReadOnlyMemory<byte>?, bool> predicate,
        TimeSpan interval, TimeSpan timeout, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(probe);
        return AddWaitUntil<ReadOnlyMemory<byte>?>(predicate, interval, timeout, name,
            Describe("Wait until file", probe, value => value),
            output => new ReadFileNode(output.Name, probe, output));
    }

    public ValueRef<ReadOnlyMemory<byte>?> WaitUntil(
        ValueRef<string> probe, Func<ReadOnlyMemory<byte>?, bool> predicate,
        TimeSpan interval, TimeSpan timeout, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(probe);
        return WaitUntil(PlatformProfile<string>.FromValue(probe), predicate, interval, timeout, name);
    }

    /// <summary>Polls a service and returns the state that satisfies the predicate.</summary>
    public ValueRef<ServiceState> WaitUntil(
        PlatformProfile<ServiceSpec> probe, Func<ServiceState, bool> predicate,
        TimeSpan interval, TimeSpan timeout, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(probe);
        return AddWaitUntil(predicate, interval, timeout, name,
            Describe("Wait until service", probe, spec => spec.Name),
            output => new ReadServiceNode(output.Name, probe, output));
    }

    /// <summary>Polls a read-only shell command and returns the result that satisfies the predicate.</summary>
    public ValueRef<CommandResult> WaitUntil(
        PlatformProfile<ShellCommand> probe, Func<CommandResult, bool> predicate,
        TimeSpan interval, TimeSpan timeout, string? name = null, bool redacted = false)
    {
        ArgumentNullException.ThrowIfNull(probe);
        return AddWaitUntil(predicate, interval, timeout, name, "Wait until shell command",
            output => new ReadExecNode(output.Name, probe, output) { Redacted = redacted });
    }

    public ValueRef<CommandResult> WaitUntil(
        ShellCommand probe, Func<CommandResult, bool> predicate,
        TimeSpan interval, TimeSpan timeout, string? name = null, bool redacted = false)
    {
        ArgumentNullException.ThrowIfNull(probe);
        return WaitUntil(Platform.Select(probe, probe), predicate, interval, timeout, name, redacted);
    }

    public ValueRef<CommandResult> WaitUntil(
        ValueRef<ShellCommand> probe, Func<CommandResult, bool> predicate,
        TimeSpan interval, TimeSpan timeout, string? name = null, bool redacted = false)
    {
        ArgumentNullException.ThrowIfNull(probe);
        return WaitUntil(PlatformProfile<ShellCommand>.FromValue(probe), predicate, interval, timeout, name, redacted);
    }

    /// <summary>Writes changed content or access. A validator uses exactly one whitespace-delimited, unquoted %s argument
    /// for the staged path. Backup preserves the previous live file at path + ".bak" on publication.</summary>
    public ValueRef<ChangeResult> WriteFile(
        PlatformProfile<string> path,
        Operand<ReadOnlyMemory<byte>> content,
        PlatformProfile<FileAccessSpec>? access = null,
        string? name = null,
        string? validateCommand = null,
        bool backup = false) =>
        AddOutput<ChangeResult>(name, Describe("Write file", path, value => value),
            output => new WriteFileNode(output.Name, path, content, access, output)
            { ValidateCommand = validateCommand, Backup = backup });

    public ValueRef<ChangeResult> WriteFile(
        PlatformProfile<string> path,
        ReadOnlyMemory<byte> content,
        PlatformProfile<FileAccessSpec>? access = null,
        string? name = null,
        string? validateCommand = null,
        bool backup = false) =>
        WriteFile(path, new Operand<ReadOnlyMemory<byte>>.Literal(content.ToArray()), access, name, validateCommand, backup);

    public ValueRef<ChangeResult> WriteFile(
        ValueRef<string> path,
        Operand<ReadOnlyMemory<byte>> content,
        PlatformProfile<FileAccessSpec>? access = null,
        string? name = null,
        string? validateCommand = null,
        bool backup = false) =>
        WriteFile(PlatformProfile<string>.FromValue(path), content, access, name, validateCommand, backup);

    public ValueRef<ChangeResult> WriteFile(
        ValueRef<string> path,
        ReadOnlyMemory<byte> content,
        PlatformProfile<FileAccessSpec>? access = null,
        string? name = null,
        string? validateCommand = null,
        bool backup = false) =>
        WriteFile(PlatformProfile<string>.FromValue(path), content, access, name, validateCommand, backup);

    /// <summary>Transforms the current file. Validation and backup use the same contract as WriteFile.</summary>
    public ValueRef<ChangeResult> TransformFile(
        PlatformProfile<string> path,
        Func<ReadOnlyMemory<byte>?, ReadOnlyMemory<byte>> transform,
        PlatformProfile<FileAccessSpec>? access = null,
        string? name = null,
        string? validateCommand = null,
        bool backup = false)
    {
        ArgumentNullException.ThrowIfNull(transform);
        return AddTransform(path, (current, _) => transform(current), [], access, name, validateCommand, backup);
    }

    public ValueRef<ChangeResult> TransformFile<T>(
        PlatformProfile<string> path,
        ValueRef<T> input,
        Func<ReadOnlyMemory<byte>?, T, ReadOnlyMemory<byte>> transform,
        PlatformProfile<FileAccessSpec>? access = null,
        string? name = null,
        string? validateCommand = null,
        bool backup = false)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(transform);
        return AddTransform(path, (current, values) => transform(current, values.Read(input)), [input], access, name,
            validateCommand, backup);
    }

    public ValueRef<ChangeResult> EnsureDirectory(
        PlatformProfile<string> path,
        PlatformProfile<FileAccessSpec>? access = null,
        string? name = null) =>
        AddOutput<ChangeResult>(name, Describe("Ensure directory", path, value => value),
            output => new EnsureDirectoryNode(output.Name, path, access, output));

    public ValueRef<ChangeResult> EnsureDirectory(ValueRef<string> path,
        PlatformProfile<FileAccessSpec>? access = null, string? name = null) =>
        EnsureDirectory(PlatformProfile<string>.FromValue(path), access, name);

    public ValueRef<ChangeResult> EnsureSymlink(
        PlatformProfile<string> path,
        PlatformProfile<string> target,
        string? name = null) =>
        AddOutput<ChangeResult>(name, Describe("Ensure symlink", path, value => value),
            output => new EnsureSymlinkNode(output.Name, path, target, output));

    public ValueRef<ChangeResult> EnsureSymlink(ValueRef<string> path, PlatformProfile<string> target, string? name = null) =>
        EnsureSymlink(PlatformProfile<string>.FromValue(path), target, name);

    public ValueRef<ChangeResult> EnsureSymlink(PlatformProfile<string> path, ValueRef<string> target, string? name = null) =>
        EnsureSymlink(path, PlatformProfile<string>.FromValue(target), name);

    public ValueRef<ChangeResult> EnsureSymlink(ValueRef<string> path, ValueRef<string> target, string? name = null) =>
        EnsureSymlink(PlatformProfile<string>.FromValue(path), PlatformProfile<string>.FromValue(target), name);

    /// <summary>Ensures POSIX ownership/mode or Windows NTFS ACLs on an existing file or directory without rewriting file contents.</summary>
    public ValueRef<ChangeResult> EnsureFileAccess(
        PlatformProfile<string> path,
        PlatformProfile<FileAccessSpec> access,
        string? name = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(access);
        return AddOutput<ChangeResult>(name, Describe("Ensure file access", path, value => value),
            output => new EnsureFileAccessNode(output.Name, path, access, output));
    }

    /// <summary>Ensures POSIX ownership/mode or Windows NTFS ACLs on an existing file or directory without rewriting file contents.</summary>
    public ValueRef<ChangeResult> EnsureFileAccess(
        ValueRef<string> path,
        PlatformProfile<FileAccessSpec> access,
        string? name = null) =>
        EnsureFileAccess(PlatformProfile<string>.FromValue(path), access, name);

    public ValueRef<ChangeResult> WriteSecretFile(
        PlatformProfile<string> path,
        Operand<SecretRef> secret,
        PlatformProfile<FileAccessSpec> access,
        string? name = null) =>
        AddOutput<ChangeResult>(name, Describe("Write secret file", path, value => value),
            output => new WriteSecretFileNode(output.Name, path, secret, access, output));

    /// <summary>Ensures a service is running or stopped, with optional restart triggers.</summary>
    public ValueRef<ChangeResult> ServiceEnsure(
        PlatformProfile<ServiceSpec> service,
        ServiceState desiredState,
        IEnumerable<ValueRef<ChangeResult>>? restartOnChange,
        string? name) =>
        ServiceEnsure(service, desiredState, restartOnChange, name, reloadOnChange: null);

    /// <summary>Ensures a service is running or stopped.</summary>
    /// <remarks>
    /// For a service that is already running when the desired state is Running, required restarts
    /// and changed restart triggers take precedence over changed reload triggers.
    /// Starting or stopping the service takes precedence over both. Windows services do not support reload.
    /// </remarks>
    public ValueRef<ChangeResult> ServiceEnsure(
        PlatformProfile<ServiceSpec> service,
        ServiceState desiredState = ServiceState.Running,
        IEnumerable<ValueRef<ChangeResult>>? restartOnChange = null,
        string? name = null,
        IEnumerable<ValueRef<ChangeResult>>? reloadOnChange = null)
    {
        if (desiredState is not (ServiceState.Running or ServiceState.Stopped))
            throw new ArgumentOutOfRangeException(nameof(desiredState), "Expected Running or Stopped.");

        return AddOutput<ChangeResult>(name, Describe($"Ensure {desiredState} service", service, spec => spec.Name),
            output => new ServiceEnsureNode(output.Name, service, desiredState,
                restartOnChange?.ToImmutableArray() ?? [], output)
            { ReloadOnChange = reloadOnChange?.ToImmutableArray() ?? [] });
    }

    public ValueRef<ChangeResult> ServiceAction(
        PlatformProfile<ServiceSpec> service,
        ServiceAction action,
        string? name = null) =>
        AddOutput<ChangeResult>(name, Describe($"{action} service", service, spec => spec.Name),
            output => new ServiceActionNode(output.Name, service, action, output));

    /// <summary>Reboots the target if any supplied trigger changed, or unconditionally when no trigger list is supplied.</summary>
    /// <remarks>Use outside named sessions. Reboot invalidates the root shell state.</remarks>
    public ValueRef<ChangeResult> Reboot(
        IEnumerable<ValueRef<ChangeResult>>? ifChanged = null,
        TimeSpan? timeout = null,
        string? name = null)
    {
        var duration = timeout ?? TimeSpan.FromMinutes(5);
        if (duration <= TimeSpan.Zero || duration > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(timeout), "Expected a positive timer-compatible timeout.");

        return AddOutput<ChangeResult>(name, "Reboot",
            output => new RebootNode(output.Name, ifChanged?.ToImmutableArray(), duration, output));
    }

    public ValueRef<ChangeResult> ArtifactInstall(PlatformProfile<ArtifactSpec> artifact, string? name = null) =>
        AddOutput<ChangeResult>(name, Describe("Install artifact", artifact, spec => spec.Destination),
            output => new ArtifactInstallNode(output.Name, artifact, output));

    public ValueRef<CommandResult> ExecWrite(PlatformProfile<ShellCommand> command, string? name = null) =>
        AddOutput<CommandResult>(name, "Run shell command",
            output => new ExecWriteNode(output.Name, command, output));

    public ValueRef<CommandResult> ExecWrite(ShellCommand command, string? name = null) =>
        ExecWrite(Platform.Select(command, command), name);

    public ValueRef<CommandResult> ExecWrite(ValueRef<ShellCommand> command, string? name = null) =>
        ExecWrite(PlatformProfile<ShellCommand>.FromValue(command), name);

    private ValueRef<ChangeResult> AddTransform(
        PlatformProfile<string> path,
        Func<ReadOnlyMemory<byte>?, IValueReader, ReadOnlyMemory<byte>> transform,
        ImmutableArray<ValueRef> dependencies,
        PlatformProfile<FileAccessSpec>? access,
        string? name,
        string? validateCommand,
        bool backup) =>
        AddOutput<ChangeResult>(name, Describe("Transform file", path, value => value),
            output => new TransformFileNode(output.Name, path, transform, dependencies, access, output)
            { ValidateCommand = validateCommand, Backup = backup });

    private ValueRef<T> AddOutput<T>(string? name, string defaultName, Func<ValueRef<T>, IrNode> createNode)
    {
        var output = new ValueRef<T>(StepName(name, defaultName));
        _steps.Add(createNode(output));
        return output;
    }

    private ValueRef<T> AddWaitUntil<T>(
        Func<T, bool> predicate, TimeSpan interval, TimeSpan timeout, string? name,
        string defaultName, Func<ValueRef<T>, IrNode> createProbe)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var maxDuration = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        if (timeout <= TimeSpan.Zero || timeout > maxDuration)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Expected a positive timer-compatible timeout.");
        if (interval <= TimeSpan.Zero || interval > timeout)
            throw new ArgumentOutOfRangeException(nameof(interval), "Expected a positive interval no greater than the timeout.");

        return AddOutput<T>(name, defaultName,
            output => new WaitUntilNode<T>(output.Name, createProbe(output), interval, timeout, output, predicate));
    }

    private static string Describe<T>(string verb, PlatformProfile<T> profile, Func<T, string> describe)
    {
        if (profile.Reference is not null)
            return $"{verb} from {profile.Reference.Name}";

        var linux = profile.TrySelect(TargetOs.Linux, out var linuxSpec) ? describe(linuxSpec) : null;
        var windows = profile.TrySelect(TargetOs.Windows, out var windowsSpec) ? describe(windowsSpec) : null;
        return linux is null || windows is null || linux == windows
            ? $"{verb} {linux ?? windows}"
            : $"{verb} {linux} / {windows}";
    }
}
