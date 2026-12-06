using Gantry.Core.Model;

namespace Gantry.Core.Ir;

/// <summary>An identity-based handle for an output or an inventory value.</summary>
public abstract class ValueRef
{
    private protected ValueRef(string name, bool isTargetValue = false, string? targetVariableName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        IsTargetValue = isTargetValue;
        TargetVariableName = targetVariableName;
    }

    public string Name { get; }
    public bool IsTargetValue { get; }
    public string? TargetVariableName { get; }
    public abstract Type ValueType { get; }

    internal static ValueRef<TargetHost> ForTarget() => new("Target", targetVariableName: null);

    internal static ValueRef<T> ForTargetVariable<T>(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new ValueRef<T>($"Target variable {name}", name);
    }

    public override string ToString() => Name;
}

public class ValueRef<T> : ValueRef
{
    public ValueRef(string name) : base(name) { }

    internal ValueRef(string name, string? targetVariableName) : base(name, true, targetVariableName) { }

    public sealed override Type ValueType => typeof(T);
}

/// <summary>A typed value exported by a completed top-level target scope.</summary>
public sealed class ScopeOutput<T> : ValueRef<T>
{
    internal ScopeOutput(string name) : base(name) { }
}

/// <summary>Resolves values in the current target and execution scope.</summary>
public interface IValueReader
{
    T Read<T>(ValueRef<T> reference);
}

/// <summary>A literal or a value reference used as an operation argument.</summary>
public abstract record Operand<T>
{
    private Operand() { }

    public sealed record Literal(T Value) : Operand<T>
    {
        public override T Resolve(IValueReader values) => Value;
    }

    public sealed record Reference(ValueRef<T> Value) : Operand<T>
    {
        public override T Resolve(IValueReader values) => values.Read(Value);
    }

    public abstract T Resolve(IValueReader values);

    public static implicit operator Operand<T>(T value) => new Literal(value);

    public static implicit operator Operand<T>(ValueRef<T> reference) => new Reference(reference);
}
