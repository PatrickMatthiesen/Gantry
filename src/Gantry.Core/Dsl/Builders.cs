using System.Collections.Immutable;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;

namespace Gantry.Core.Dsl;

public sealed partial class PipelineBuilder(string name, InputSchema? inputs = null) : StepBuilder
{
    public Pipeline Build() => new(StepName(name, "Pipeline"), Snapshot(), inputs);

    public static Pipeline Build(
        string name,
        Action<PipelineBuilder> body,
        InputSchema? inputs = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        var builder = new PipelineBuilder(name, inputs);
        body(builder);
        return builder.Build();
    }
}

public sealed partial class ScopeBuilder : StepBuilder
{
    /// <summary>Returns the current host's effective inventory entry.</summary>
    public ValueRef<TargetHost> Target() => ValueRef.ForTarget();

    /// <summary>Requires a variable of type <typeparamref name="T"/> on each host that uses it.</summary>
    public ValueRef<T> TargetVar<T>(string name) => ValueRef.ForTargetVariable<T>(name);
}

public sealed class SessionBuilder : StepBuilder
{
    public ValueRef<CommandResult> Exec(
        string script,
        IReadOnlyDictionary<string, string>? env = null,
        string? name = null, bool redacted = false) =>
        ExecWrite(new ShellCommand(script, env), name, redacted);
}

public sealed class PlatformSelector
{
    internal PlatformSelector() { }

    public PlatformProfile<T> Select<T>(T linux, T windows) => PlatformProfile.Select(linux, windows);

    public PlatformProfile<FileAccessSpec> Select(PosixFileAccess linux, NtfsFileAccess windows) =>
        PlatformProfile.Select(linux, windows);

    public PlatformProfile<ServiceSpec> Select(SystemdServiceSpec linux, WindowsServiceSpec windows) =>
        PlatformProfile.Select(linux, windows);

    public PlatformProfile<T> Linux<T>(T value) => PlatformProfile<T>.LinuxOnly(value);

    public PlatformProfile<T> Windows<T>(T value) => PlatformProfile<T>.WindowsOnly(value);

    public PlatformProfile<FileAccessSpec> Linux(PosixFileAccess access) => PlatformProfile<FileAccessSpec>.LinuxOnly(access);

    public PlatformProfile<FileAccessSpec> Windows(NtfsFileAccess access) => PlatformProfile<FileAccessSpec>.WindowsOnly(access);

    public PlatformProfile<ServiceSpec> Linux(SystemdServiceSpec service) => PlatformProfile<ServiceSpec>.LinuxOnly(service);

    public PlatformProfile<ServiceSpec> Windows(WindowsServiceSpec service) => PlatformProfile<ServiceSpec>.WindowsOnly(service);
}

public abstract partial class StepBuilder
{
    private readonly List<IrNode> _steps = [];

    public PlatformSelector Platform { get; } = new();

    internal ImmutableArray<IrNode> Snapshot() => [.. _steps];

    private protected void AddStep(IrNode node) => _steps.Add(node);

    public void Scope(
        TargetSelector targets,
        Action<ScopeBuilder> body,
        DispatchPolicy? dispatch = null,
        int? maxInFlight = null,
        FailurePolicy? onFailure = null,
        string? name = null,
        bool optional = false)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (maxInFlight is int limit)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit, nameof(maxInFlight));

        _steps.Add(new ScopeNode(StepName(name, $"Scope {targets}"), targets, dispatch ?? new DispatchPolicy.All(),
            maxInFlight, BuildBlock(new ScopeBuilder(), body), onFailure ?? new FailurePolicy.Stop())
        {
            Optional = optional
        });
    }

    public void Session(
        string name,
        Action<SessionBuilder> init,
        Action<SessionBuilder> body,
        ShellKind? shell = null,
        FailurePolicy? onFailure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _steps.Add(new SessionNode(name, shell, BuildBlock(new SessionBuilder(), init),
            BuildBlock(new SessionBuilder(), body), onFailure ?? new FailurePolicy.Stop()));
    }

    /// <summary>
    /// Runs a named session on an isolated elevated connection.
    /// On Linux, requests root elevation; on Windows, opens an isolated session and verifies
    /// that the connection already holds Administrator privileges (failing with ELEVATION_REQUIRED
    /// if unelevated, without attempting to bypass UAC).
    /// </summary>
    public void ElevatedSession(
        string name,
        Action<SessionBuilder> body,
        ShellKind? shell = null,
        FailurePolicy? onFailure = null,
        Action<SessionBuilder>? init = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _steps.Add(new SessionNode(name, shell, init is null ? [] : BuildBlock(new SessionBuilder(), init),
            BuildBlock(new SessionBuilder(), body), onFailure ?? new FailurePolicy.Stop()) { Elevate = true });
    }

    /// <summary>Runs a scoped Linux session as the named account. Linux only.</summary>
    public void RunAsSession(
        string name,
        string user,
        Action<SessionBuilder> body,
        ShellKind? shell = null,
        FailurePolicy? onFailure = null,
        Action<SessionBuilder>? init = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        RunAsAccount.Validate(user);
        _steps.Add(new SessionNode(name, shell, init is null ? [] : BuildBlock(new SessionBuilder(), init),
            BuildBlock(new SessionBuilder(), body), onFailure ?? new FailurePolicy.Stop()) { RunAsUser = user });
    }

    public static FailurePolicy.Rescue Rescue(Action<ScopeBuilder> body, RescueReport report = RescueReport.FailRun) =>
        new(BuildBlock(new ScopeBuilder(), body), report);

    public void Assert(Operand<bool> condition, AssertionGate gate = AssertionGate.Host, string? name = null) =>
        _steps.Add(new AssertNode(StepName(name, "Assert condition"), condition, gate));

    public void When(
        Operand<bool> condition,
        Action<ScopeBuilder> then,
        Action<ScopeBuilder>? otherwise = null,
        string? name = null) =>
        _steps.Add(new WhenNode(StepName(name, "When condition"), condition,
            BuildBlock(new ScopeBuilder(), then), otherwise is null ? [] : BuildBlock(new ScopeBuilder(), otherwise)));

    /// <summary>Registers an apply-independent pure function.</summary>
    public ValueRef<T> Compute<T>(Func<T> compute, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(compute);
        return AddCompute(StepName(name, $"Compute {typeof(T).Name}"), [], _ => compute());
    }

    /// <summary>The engine resolves the dependency before invoking the pure function.</summary>
    public ValueRef<TResult> Compute<T, TResult>(ValueRef<T> input, Func<T, TResult> compute, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(compute);
        return AddCompute(StepName(name, $"Compute from {input.Name}"), [input], values => compute(values.Read(input)));
    }

    public ValueRef<TResult> Compute<TFirst, TSecond, TResult>(
        ValueRef<TFirst> first,
        ValueRef<TSecond> second,
        Func<TFirst, TSecond, TResult> compute,
        string? name = null)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ArgumentNullException.ThrowIfNull(compute);
        return AddCompute(StepName(name, $"Compute from {first.Name} and {second.Name}"), [first, second],
            values => compute(values.Read(first), values.Read(second)));
    }

    protected internal static string StepName(string? name, string defaultName)
    {
        if (name is null)
            return defaultName;

        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return name;
    }

    private static ImmutableArray<IrNode> BuildBlock<T>(T builder, Action<T> body) where T : StepBuilder
    {
        ArgumentNullException.ThrowIfNull(body);
        body(builder);
        return builder.Snapshot();
    }

    private ValueRef<T> AddCompute<T>(string name, ImmutableArray<ValueRef> dependencies, Func<IValueReader, T> compute)
    {
        var node = new ComputeNode<T>(name, dependencies, compute);
        _steps.Add(node);
        return node.TypedOutput;
    }
}

/// <summary>Provides typed access to environment values after schema validation.</summary>
public sealed class PipelineInputs(IReadOnlyDictionary<string, object?> values)
{
    public T Get<T>(string name, T fallback) => values.GetValueOrDefault(name) is T value ? value : fallback;

    public T Parse<T>(string name, T fallback, Func<string, T?> parse) where T : class? =>
        values.GetValueOrDefault(name) is string text
            ? parse(text) ?? throw new PipelineInputException(name)
            : fallback;
}

public sealed class PipelineInputException(string input) : ArgumentException($"Input '{input}' has an invalid value.")
{
    public string Input { get; } = input;
}
