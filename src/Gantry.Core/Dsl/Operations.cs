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

    public ValueRef<ChangeResult> WriteSecretFile(
        PlatformProfile<string> path,
        Operand<SecretRef> secret,
        PlatformProfile<FileAccessSpec> access,
        string? name = null) =>
        AddOutput<ChangeResult>(name, Describe("Write secret file", path, value => value),
            output => new WriteSecretFileNode(output.Name, path, secret, access, output));

    public ValueRef<ChangeResult> ServiceEnsure(
        PlatformProfile<ServiceSpec> service,
        ServiceState desiredState = ServiceState.Running,
        IEnumerable<ValueRef<ChangeResult>>? restartOnChange = null,
        string? name = null)
    {
        if (desiredState is not (ServiceState.Running or ServiceState.Stopped))
            throw new ArgumentOutOfRangeException(nameof(desiredState), "Expected Running or Stopped.");

        return AddOutput<ChangeResult>(name, Describe($"Ensure {desiredState} service", service, spec => spec.Name),
            output => new ServiceEnsureNode(output.Name, service, desiredState,
                restartOnChange?.ToImmutableArray() ?? [], output));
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
