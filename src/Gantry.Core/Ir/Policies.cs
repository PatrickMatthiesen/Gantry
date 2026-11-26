using System.Collections.Immutable;
using Gantry.Core.Model;

namespace Gantry.Core.Ir;

public abstract record DispatchPolicy
{
    private DispatchPolicy() { }

    public sealed record All : DispatchPolicy;

    public sealed record Batch : DispatchPolicy
    {
        public Batch(int size)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
            Size = size;
        }

        public int Size { get; }
    }

    public sealed record Serial : DispatchPolicy;
}

public abstract record FailurePolicy
{
    private FailurePolicy() { }

    public sealed record Stop : FailurePolicy;
    public sealed record Continue : FailurePolicy;

    public sealed record Rescue(IReadOnlyList<IrNode> Body, RescueReport Report) : FailurePolicy;
}

public enum RescueReport
{
    FailRun,
    Recovered
}

public abstract record TargetSelector
{
    public abstract IReadOnlyList<TargetHost> Resolve(IReadOnlyList<TargetHost> inventory);
}

public sealed record AllTargets : TargetSelector
{
    public override IReadOnlyList<TargetHost> Resolve(IReadOnlyList<TargetHost> inventory) => inventory;

    public override string ToString() => "all targets";
}

public sealed record GroupSelector(string Group) : TargetSelector
{
    public override IReadOnlyList<TargetHost> Resolve(IReadOnlyList<TargetHost> inventory) =>
        inventory.Where(host => host.Groups.Contains(Group, StringComparer.Ordinal)).ToImmutableArray();

    public override string ToString() => $"group '{Group}'";
}

public sealed record HostSelector(string Host) : TargetSelector
{
    public override IReadOnlyList<TargetHost> Resolve(IReadOnlyList<TargetHost> inventory) =>
        inventory.Where(host => StringComparer.Ordinal.Equals(host.Id, Host)).ToImmutableArray();

    public override string ToString() => $"host '{Host}'";
}

public sealed record UnionSelector : TargetSelector
{
    public UnionSelector(params IEnumerable<TargetSelector> selectors)
    {
        Selectors = [.. selectors];
    }

    public ImmutableArray<TargetSelector> Selectors { get; }

    public override IReadOnlyList<TargetHost> Resolve(IReadOnlyList<TargetHost> inventory)
    {
        var ids = Selectors.SelectMany(selector => selector.Resolve(inventory))
            .Select(host => host.Id)
            .ToHashSet(StringComparer.Ordinal);
        return inventory.Where(host => ids.Remove(host.Id)).ToImmutableArray();
    }

    public override string ToString() => string.Join(", ", Selectors);
}

public sealed record ExactlyOneSelector(TargetSelector Inner) : TargetSelector
{
    public override IReadOnlyList<TargetHost> Resolve(IReadOnlyList<TargetHost> inventory)
    {
        var matches = Inner.Resolve(inventory);
        if (matches.Count != 1)
            throw new InvalidOperationException($"Selector '{Inner}' requires exactly one target, found {matches.Count}.");

        return matches;
    }

    public override string ToString() => $"exactly one of {Inner}";
}
