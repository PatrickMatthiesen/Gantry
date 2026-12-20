using System.Collections.Immutable;
using Gantry.Core.Model;

namespace Gantry.Core.Ir;

public sealed record Pipeline(string Name, ImmutableArray<IrNode> Body, InputSchema? Inputs = null);

public abstract record IrNode(string Name);

/// <summary>Dispatches the selected cohort and waits for its work before the next sibling.</summary>
public sealed record ScopeNode(
    string Name,
    TargetSelector Targets,
    DispatchPolicy Dispatch,
    int? MaxInFlight,
    IReadOnlyList<IrNode> Body,
    FailurePolicy OnFailure) : IrNode(Name)
{
    public ScopeExport? Export { get; init; }

    /// <summary>Allows an ordinary (non-export) scope to match zero targets without failing validation.</summary>
    public bool Optional { get; init; }
}

/// <summary>Runs init and body in one isolated shell, which is closed when the block finishes.</summary>
public sealed record SessionNode(
    string Name,
    ShellKind? Shell,
    IReadOnlyList<IrNode> Init,
    IReadOnlyList<IrNode> Body,
    FailurePolicy OnFailure) : IrNode(Name)
{
    /// <summary>
    /// Use an isolated elevated target connection for this session.
    /// On Linux, opens an elevated root connection; on Windows, opens an isolated connection and verifies Administrator elevation without attempting UAC bypass.
    /// </summary>
    public bool Elevate { get; init; }

    /// <summary>Use an isolated Linux target connection with this effective account.</summary>
    public string? RunAsUser { get; init; }

    internal bool HasScopedIdentity => Elevate || RunAsUser is not null;
}

public enum AssertionGate
{
    Host,
    Cohort
}

public sealed record AssertNode(string Name, Operand<bool> Condition, AssertionGate Gate) : IrNode(Name);

public abstract record ComputeNode(string Name) : IrNode(Name)
{
    public abstract ValueRef Output { get; }
    public abstract IReadOnlyList<ValueRef> Dependencies { get; }
    public abstract object? Evaluate(IValueReader values);
}

public sealed record ComputeNode<T> : ComputeNode
{
    private readonly Func<IValueReader, T> _evaluate;

    internal ComputeNode(
        string name,
        ImmutableArray<ValueRef> dependencies,
        Func<IValueReader, T> evaluate) : base(name)
    {
        Dependencies = dependencies;
        TypedOutput = new ValueRef<T>(name);
        _evaluate = evaluate;
    }

    public ValueRef<T> TypedOutput { get; }
    public override ValueRef Output => TypedOutput;
    public override IReadOnlyList<ValueRef> Dependencies { get; }

    public T EvaluateTyped(IValueReader values) => _evaluate(values);
    public override object? Evaluate(IValueReader values) => EvaluateTyped(values);
}

public sealed record WhenNode(
    string Name,
    Operand<bool> Condition,
    IReadOnlyList<IrNode> ThenBody,
    IReadOnlyList<IrNode> OtherwiseBody) : IrNode(Name)
{
    /// <summary>Routes Linux targets to ThenBody and Windows targets to OtherwiseBody by inventory OS.</summary>
    public bool IsOsBranch { get; internal init; }

    internal string ThenLabel => IsOsBranch ? "Linux" : "Then";
    internal string OtherwiseLabel => IsOsBranch ? "Windows" : "Otherwise";
}
