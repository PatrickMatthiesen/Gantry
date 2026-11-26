namespace Gantry.Core.Ir;

/// <summary>An identity-based handle. Store outputs per target and execution scope.</summary>
public abstract class ValueRef
{
    private protected ValueRef(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
    }

    public string Name { get; }
    public abstract Type ValueType { get; }

    public override string ToString() => Name;
}

public sealed class ValueRef<T> : ValueRef
{
    public ValueRef(string name) : base(name) { }

    public override Type ValueType => typeof(T);
}

/// <summary>Resolves outputs in the current target and execution scope.</summary>
public interface IValueReader
{
    T Read<T>(ValueRef<T> reference);
}

/// <summary>A literal or an output reference used as an operation argument.</summary>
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
