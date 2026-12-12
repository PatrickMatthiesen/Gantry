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

    internal static string FormatOperand(TargetSelector selector) => selector switch
    {
        GroupSelector group => $"group '{EscapeName(group.Group)}'",
        HostSelector host => $"host '{EscapeName(host.Host)}'",
        UnionSelector union => $"union({string.Join(", ", union.Selectors.Select(FormatOperand))})",
        ExactlyOneSelector one => $"exactly one({FormatOperand(one.Inner)})",
        _ => selector.ToString()
    };

    private static string? EscapeName(string? name) =>
        name?.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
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

public sealed record IntersectSelector : TargetSelector
{
    public IntersectSelector(params IEnumerable<TargetSelector> selectors)
    {
        ArgumentNullException.ThrowIfNull(selectors);
        Selectors = [.. selectors];
        if (Selectors.Length < 2 || Selectors.Any(selector => selector is null))
            throw new ArgumentException("Intersection requires at least two non-null selectors.", nameof(selectors));
    }

    public ImmutableArray<TargetSelector> Selectors { get; }

    public override IReadOnlyList<TargetHost> Resolve(IReadOnlyList<TargetHost> inventory)
    {
        var ids = Selectors[0].Resolve(inventory).Select(host => host.Id).ToHashSet(StringComparer.Ordinal);
        for (var index = 1; index < Selectors.Length; index++)
        {
            var matches = Selectors[index].Resolve(inventory).Select(host => host.Id).ToHashSet(StringComparer.Ordinal);
            ids.IntersectWith(matches);
        }

        return inventory.Where(host => ids.Remove(host.Id)).ToImmutableArray();
    }

    public override string ToString() => $"intersect({string.Join(", ", Selectors.Select(FormatOperand))})";
}

public sealed record ExceptSelector : TargetSelector
{
    public ExceptSelector(TargetSelector include, TargetSelector exclude)
    {
        ArgumentNullException.ThrowIfNull(include);
        ArgumentNullException.ThrowIfNull(exclude);
        Include = include;
        Exclude = exclude;
    }

    public TargetSelector Include { get; }
    public TargetSelector Exclude { get; }

    public override IReadOnlyList<TargetHost> Resolve(IReadOnlyList<TargetHost> inventory)
    {
        var ids = Include.Resolve(inventory).Select(host => host.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var host in Exclude.Resolve(inventory))
            ids.Remove(host.Id);

        return inventory.Where(host => ids.Remove(host.Id)).ToImmutableArray();
    }

    public override string ToString() => $"except({FormatOperand(Include)}, {FormatOperand(Exclude)})";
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
