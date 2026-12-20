using System.Collections.Immutable;
using System.Globalization;
using Gantry.Core.Abstractions;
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

    /// <summary>Selects targets whose <see cref="TargetHost.Variables"/> contain <paramref name="variable"/> equal to <paramref name="value"/>.</summary>
    public static TargetVarSelector WhereVar(string variable, object? value) => new(variable, value);

    internal static string FormatOperand(TargetSelector selector) => selector switch
    {
        GroupSelector group => $"group '{EscapeName(group.Group)}'",
        HostSelector host => $"host '{EscapeName(host.Host)}'",
        TargetVarSelector variable => $"var '{EscapeName(variable.Variable)}' == {variable.FormatValue()}",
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

/// <summary>Selects targets with the specified inventory operating system.</summary>
public sealed record OsSelector(TargetOs Os) : TargetSelector
{
    public override IReadOnlyList<TargetHost> Resolve(IReadOnlyList<TargetHost> inventory) =>
        inventory.Where(host => host.Os == Os).ToImmutableArray();

    public override string ToString() => $"os '{Os.ToString().ToLowerInvariant()}'";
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

/// <summary>Selects targets whose inventory variables contain <see cref="Variable"/> equal to <see cref="Value"/>.</summary>
public sealed record TargetVarSelector : TargetSelector
{
    public TargetVarSelector(string variable, object? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(variable);
        if (value is SecretRef or SecretLease)
            throw new ArgumentException("Target variable selectors accept only non-secret values.", nameof(value));
        Variable = variable;
        Value = value;
    }

    public string Variable { get; }
    public object? Value { get; }

    public override IReadOnlyList<TargetHost> Resolve(IReadOnlyList<TargetHost> inventory) =>
        inventory.Where(host => host.Variables.TryGetValue(Variable, out var actual) && ValuesEqual(actual, Value))
            .ToImmutableArray();

    public override string ToString() => $"var '{Variable}' == {FormatValue()}";

    internal string FormatValue() => Value switch
    {
        null => "null",
        string text => $"'{text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal)}'",
        bool flag => flag ? "true" : "false",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => Value.ToString() ?? ""
    };

    private static bool ValuesEqual(object? actual, object? expected)
    {
        if (actual is null || expected is null)
            return actual is null && expected is null;
        if (actual is string leftText && expected is string rightText)
            return StringComparer.Ordinal.Equals(leftText, rightText);
        if (actual is bool leftBool && expected is bool rightBool)
            return leftBool == rightBool;
        if (TryToNumeric(actual, out var leftNumber) && TryToNumeric(expected, out var rightNumber))
            return NumericEquals(leftNumber, rightNumber);
        return Equals(actual, expected);
    }

    private readonly record struct NumericValue(decimal? Exact, double Approx);

    private static bool TryToNumeric(object value, out NumericValue result)
    {
        switch (value)
        {
            case sbyte n: result = new(n, n); return true;
            case byte n: result = new(n, n); return true;
            case short n: result = new(n, n); return true;
            case ushort n: result = new(n, n); return true;
            case int n: result = new(n, n); return true;
            case uint n: result = new(n, n); return true;
            case long n: result = new(n, n); return true;
            case ulong n: result = new(n, n); return true;
            case decimal n: result = new(n, (double)n); return true;
            case float n:
                result = float.IsNaN(n) || float.IsInfinity(n) ? new(null, n) : new(null, n);
                return true;
            case double n:
                result = new(null, n);
                return true;
            default:
                result = default;
                return false;
        }
    }

    private static bool NumericEquals(NumericValue left, NumericValue right)
    {
        if (left.Exact is { } leftExact && right.Exact is { } rightExact)
            return leftExact == rightExact;
        if (double.IsNaN(left.Approx) || double.IsNaN(right.Approx))
            return false;
        return left.Approx == right.Approx;
    }
}
