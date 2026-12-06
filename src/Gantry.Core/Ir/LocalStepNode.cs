using System.Collections.Immutable;

namespace Gantry.Core.Ir;

/// <summary>Invokes an asynchronous delegate on the controller.</summary>
public abstract record LocalStepNode(string Name) : IrNode(Name)
{
    public abstract ValueRef Output { get; }
    public abstract IReadOnlyList<ValueRef> Dependencies { get; }
    public abstract bool IsReadOnly { get; }
    public bool Redacted { get; init; }
    public abstract ValueTask<object?> InvokeAsync(IValueReader values, CancellationToken token);
}

internal sealed record LocalStepNode<T> : LocalStepNode
{
    private readonly Func<IValueReader, CancellationToken, ValueTask<T>> _invoke;

    internal LocalStepNode(
        string name,
        ImmutableArray<ValueRef> dependencies,
        bool isReadOnly,
        Func<IValueReader, CancellationToken, ValueTask<T>> invoke) : base(name)
    {
        Dependencies = dependencies;
        IsReadOnly = isReadOnly;
        TypedOutput = new ValueRef<T>(name);
        _invoke = invoke;
    }

    public ValueRef<T> TypedOutput { get; }
    public override ValueRef Output => TypedOutput;
    public override IReadOnlyList<ValueRef> Dependencies { get; }
    public override bool IsReadOnly { get; }

    public override async ValueTask<object?> InvokeAsync(IValueReader values, CancellationToken token) =>
        await _invoke(values, token).ConfigureAwait(false);
}
