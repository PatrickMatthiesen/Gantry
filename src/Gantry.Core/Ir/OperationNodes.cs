using System.Collections.Immutable;
using Gantry.Core.Model;
using Gantry.Core.Platform;

namespace Gantry.Core.Ir;

public enum ShellKind
{
    Sh,
    Pwsh
}

/// <summary>Plain shell script and per-command environment. Use a secret file or <see cref="SecretBindings"/> for secret material.</summary>
public sealed record ShellCommand(
    string Script,
    IReadOnlyDictionary<string, string>? Environment = null,
    TimeSpan? Timeout = null)
{
    /// <summary>Overrides whether SSH sh runs the command in the persistent interpreter.</summary>
    /// <remarks>Unscoped child session commands preserve state by default. Use a subshell to honor errexit.</remarks>
    public bool? PreserveShellState { get; init; }

    /// <summary>
    /// Engine-managed secret bindings mapping an environment variable name to a <see cref="SecretRef"/>.
    /// </summary>
    /// <remarks>
    /// Delivery contract:
    /// <list type="bullet">
    /// <item>The engine never passes secret values directly in environment variables or command arguments.</item>
    /// <item>For each binding <c>(envVarName, secretRef)</c>, the engine resolves <c>secretRef</c>, registers the
    /// <see cref="Gantry.Core.Abstractions.SecretLease"/> with the run's redactor, stages the secret bytes into a private
    /// ephemeral file (mode <c>0600</c> on Linux; private staging directory on Windows), and passes that file's path
    /// in <c>envVarName</c> to the command.</item>
    /// <item>Every ephemeral secret file is deleted in a <c>finally</c> block after the command completes, fails,
    /// or is cancelled.</item>
    /// <item>Commands with secret bindings automatically suppress output summaries (equivalent to <c>redacted: true</c>).</item>
    /// </list>
    /// </remarks>
    public IReadOnlyDictionary<string, SecretRef>? SecretBindings { get; init; }

    /// <summary>Optional diagnostic hints keyed by exit code for an unsuppressed reconcile apply failure.</summary>
    /// <remarks>Supply only static, public, non-sensitive display text from constants. Each hint must be a single line of at most 240 characters.</remarks>
    public ImmutableDictionary<int, string>? ReconcileFailureHints { get; init; }

    /// <summary>Checks whether a name is valid for a per-command environment variable on either shell.</summary>
    public static bool IsValidEnvironmentName(string? name) => !string.IsNullOrEmpty(name) &&
        (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
        name.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');
}

public sealed record CommandResult(int ExitCode, string StandardOutput, string StandardError);

public enum ServiceState
{
    Missing,
    Stopped,
    Running,
    Unknown
}

public enum ServiceAction
{
    Start,
    Stop,
    Restart,
    RestoreIfStoppedByRun,
    Reload
}

public sealed record ChangeResult(bool Changed)
{
    /// <summary>Whether this operation reported that a reboot is required.</summary>
    public bool RebootRequired { get; init; }
}

public sealed record ReadFileNode(
    string Name,
    PlatformProfile<string> Path,
    ValueRef<ReadOnlyMemory<byte>?> Output) : IrNode(Name);

public sealed record ReadServiceNode(
    string Name,
    PlatformProfile<ServiceSpec> Service,
    ValueRef<ServiceState> Output) : IrNode(Name);

public sealed record ReadExecNode(
    string Name,
    PlatformProfile<ShellCommand> Command,
    ValueRef<CommandResult> Output) : IrNode(Name)
{
    public bool Redacted { get; init; }
}

/// <summary>The decision from a read-only probe. State is passed to the apply callback only when a change is needed.</summary>
public sealed record ReconcilePlan<TState>(bool Changed, TState State, string? Summary = null);

/// <summary>Probes target state and conditionally runs a command to reconcile it.</summary>
public abstract record ReconcileNode(
    string Name,
    string Kind,
    PlatformProfile<ShellCommand> Probe,
    IReadOnlyList<ValueRef> Dependencies,
    ValueRef<ChangeResult> Output) : IrNode(Name)
{
    public bool Redacted { get; init; }
    public Func<CommandResult, ChangeResult>? Result { get; init; }
    /// <summary>Static, public display text for the plan.</summary>
    public string? PlanDetails { get; internal init; }
    /// <summary>Static, public declaration details for offline inspection.</summary>
    public IReadOnlyDictionary<string, string>? InspectionDetails { get; internal init; }
    /// <summary>Limits filesystem invalidation. Null conservatively defers after any prior mutation.</summary>
    public ReconcileProbeScope? ProbeScope { get; init; }
    public abstract bool HasDecide { get; }
    public abstract bool HasApply { get; }
    public abstract ReconcilePlan<object?> Evaluate(CommandResult probe, IValueReader values);
    public abstract ShellCommand BuildApply(object? state, IValueReader values);
}

internal sealed record ReconcileByTargetNode(
    string Name,
    string Kind,
    ImmutableDictionary<string, ReconcileNode> Variants,
    Func<TargetHost, string?> Select,
    ValueRef<ChangeResult> Output,
    string? SelectionHint = null) : IrNode(Name);

/// <summary>Reconciles state computed from the current probe, without retaining state between plan and apply.</summary>
public sealed record ReconcileNode<TState>(
    string Name,
    string Kind,
    PlatformProfile<ShellCommand> Probe,
    Func<CommandResult, IValueReader, ReconcilePlan<TState>> Decide,
    Func<TState, IValueReader, ShellCommand> Apply,
    IReadOnlyList<ValueRef> Dependencies,
    ValueRef<ChangeResult> Output) : ReconcileNode(Name, Kind, Probe, Dependencies, Output)
{
    public override bool HasDecide => Decide is not null;
    public override bool HasApply => Apply is not null;

    public override ReconcilePlan<object?> Evaluate(CommandResult probe, IValueReader values)
    {
        var plan = Decide(probe, values) ?? throw new InvalidOperationException("The reconcile decision returned no plan.");
        return new ReconcilePlan<object?>(plan.Changed, plan.State, plan.Summary);
    }

    public override ShellCommand BuildApply(object? state, IValueReader values) => Apply((TState)state!, values);
}

/// <summary>Repeats a read-only probe until its predicate succeeds or the timeout expires.</summary>
public abstract record WaitUntilNode(string Name, IrNode Probe, TimeSpan Interval, TimeSpan Timeout) : IrNode(Name)
{
    public abstract ValueRef Output { get; }
    public abstract bool HasPredicate { get; }
    public abstract bool Evaluate(IValueReader values);
}

public sealed record WaitUntilNode<T>(
    string Name,
    IrNode Probe,
    TimeSpan Interval,
    TimeSpan Timeout,
    ValueRef<T> TypedOutput,
    Func<T, bool> Predicate) : WaitUntilNode(Name, Probe, Interval, Timeout)
{
    public override ValueRef Output => TypedOutput;
    public override bool HasPredicate => Predicate is not null;
    public override bool Evaluate(IValueReader values) => Predicate(values.Read(TypedOutput));
}

public sealed record WriteFileNode(
    string Name,
    PlatformProfile<string> Path,
    Operand<ReadOnlyMemory<byte>> Content,
    PlatformProfile<FileAccessSpec>? Access,
    ValueRef<ChangeResult> Output) : IrNode(Name)
{
    public string? ValidateCommand { get; init; }
    public bool Backup { get; init; }
}

/// <summary>Apply reads the current file again before evaluating the transform.</summary>
public sealed record TransformFileNode(
    string Name,
    PlatformProfile<string> Path,
    Func<ReadOnlyMemory<byte>?, IValueReader, ReadOnlyMemory<byte>> Transform,
    IReadOnlyList<ValueRef> Dependencies,
    PlatformProfile<FileAccessSpec>? Access,
    ValueRef<ChangeResult> Output) : IrNode(Name)
{
    public string? ValidateCommand { get; init; }
    public bool Backup { get; init; }
}

public sealed record DeleteFileNode(
    string Name,
    PlatformProfile<string> Path,
    ValueRef<ChangeResult> Output) : IrNode(Name);

public sealed record EnsureDirectoryNode(
    string Name,
    PlatformProfile<string> Path,
    PlatformProfile<FileAccessSpec>? Access,
    ValueRef<ChangeResult> Output) : IrNode(Name);

public sealed record EnsureSymlinkNode(
    string Name,
    PlatformProfile<string> Path,
    PlatformProfile<string> Target,
    ValueRef<ChangeResult> Output) : IrNode(Name);

public sealed record EnsureFileAccessNode(
    string Name,
    PlatformProfile<string> Path,
    PlatformProfile<FileAccessSpec> Access,
    ValueRef<ChangeResult> Output) : IrNode(Name);

public sealed record WriteSecretFileNode(
    string Name,
    PlatformProfile<string> Path,
    Operand<SecretRef> Secret,
    PlatformProfile<FileAccessSpec> Access,
    ValueRef<ChangeResult> Output) : IrNode(Name);

public sealed record ServiceEnsureNode(
    string Name,
    PlatformProfile<ServiceSpec> Service,
    ServiceState DesiredState,
    IReadOnlyList<ValueRef<ChangeResult>> RestartOnChange,
    ValueRef<ChangeResult> Output) : IrNode(Name)
{
    public IReadOnlyList<ValueRef<ChangeResult>> ReloadOnChange { get; init; } = [];
}

public sealed record ServiceActionNode(
    string Name,
    PlatformProfile<ServiceSpec> Service,
    ServiceAction Action,
    ValueRef<ChangeResult> Output) : IrNode(Name);

public sealed record RebootNode(
    string Name,
    IReadOnlyList<ValueRef<ChangeResult>>? IfChanged,
    TimeSpan Timeout,
    ValueRef<ChangeResult> Output) : IrNode(Name);

/// <summary>Installs a user-specified artifact with a pinned SHA-256 digest.</summary>
public sealed record ArtifactSpec(Uri Source, string Sha256, string Destination, bool Extract = false);

public sealed record ArtifactInstallNode(
    string Name,
    PlatformProfile<ArtifactSpec> Artifact,
    ValueRef<ChangeResult> Output) : IrNode(Name);

public sealed record ExecWriteNode(
    string Name,
    PlatformProfile<ShellCommand> Command,
    ValueRef<CommandResult> Output) : IrNode(Name)
{
    public bool Redacted { get; init; }
}
