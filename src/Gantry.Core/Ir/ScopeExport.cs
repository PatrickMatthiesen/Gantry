using System.Collections.ObjectModel;

namespace Gantry.Core.Ir;

/// <summary>Collects a target scope's exported values into one controller-side value.</summary>
public abstract class ScopeExport
{
    private protected ScopeExport(ValueRef source, ValueRef output, bool redacted)
    {
        Source = source;
        Output = output;
        Redacted = redacted;
    }

    public ValueRef Source { get; }
    public ValueRef Output { get; }
    public abstract bool IsSingle { get; }
    public bool Redacted { get; }

    public abstract object? Collect(IReadOnlyDictionary<string, object?> values);
}

internal sealed class SingleScopeExport<T>(
    ValueRef<T> source, ScopeOutput<T> output, bool redacted) : ScopeExport(source, output, redacted)
{
    public override bool IsSingle => true;

    public override object? Collect(IReadOnlyDictionary<string, object?> values) =>
        (T)values.Values.Single()!;
}

internal sealed class MultipleScopeExport<T>(
    ValueRef<T> source, ScopeOutput<IReadOnlyDictionary<string, T>> output, bool redacted)
    : ScopeExport(source, output, redacted)
{
    public override bool IsSingle => false;

    public override object Collect(IReadOnlyDictionary<string, object?> values) =>
        new ReadOnlyDictionary<string, T>(
            values.ToDictionary(pair => pair.Key, pair => (T)pair.Value!, StringComparer.Ordinal));
}
