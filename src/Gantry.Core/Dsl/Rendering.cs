using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;

namespace Gantry.Core.Dsl;

public abstract partial class StepBuilder
{
    /// <summary>Renders UTF-8 text during plan and apply for use with WriteFile.</summary>
    public ValueRef<ReadOnlyMemory<byte>> RenderText(Func<string> render, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(render);
        return Compute<ReadOnlyMemory<byte>>(() => Encoding.UTF8.GetBytes(render()), StepName(name, "Render text"));
    }

    /// <summary>Renders UTF-8 text using a value resolved for the current target.</summary>
    public ValueRef<ReadOnlyMemory<byte>> RenderText<T>(ValueRef<T> input, Func<T, string> render, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(render);
        return Compute<T, ReadOnlyMemory<byte>>(input, value => Encoding.UTF8.GetBytes(render(RenderInput(value))),
            StepName(name, "Render text"));
    }

    /// <summary>Renders bytes during plan and apply for use with WriteFile.</summary>
    public ValueRef<ReadOnlyMemory<byte>> RenderBytes(Func<ReadOnlyMemory<byte>> render, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(render);
        return Compute<ReadOnlyMemory<byte>>(() => render().ToArray(), StepName(name, "Render bytes"));
    }

    /// <summary>Renders bytes using a value resolved for the current target.</summary>
    public ValueRef<ReadOnlyMemory<byte>> RenderBytes<T>(ValueRef<T> input, Func<T, ReadOnlyMemory<byte>> render,
        string? name = null)
    {
        ArgumentNullException.ThrowIfNull(render);
        return Compute<T, ReadOnlyMemory<byte>>(input, value => render(RenderInput(value)).ToArray(),
            StepName(name, "Render bytes"));
    }

    /// <summary>Renders a Liquid template with a snapshot of the supplied variables.</summary>
    public ValueRef<ReadOnlyMemory<byte>> RenderLiquid(LiquidTemplate template,
        IReadOnlyDictionary<string, object?>? variables = null, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        var boundVariables = LiquidTemplate.BindVariables(variables);
        return Compute(() => template.Render(boundVariables), StepName(name, "Render Liquid template"));
    }

    /// <summary>Renders a Liquid template using variables projected from a value for the current target.</summary>
    public ValueRef<ReadOnlyMemory<byte>> RenderLiquid<T>(LiquidTemplate template, ValueRef<T> input,
        Func<T, IReadOnlyDictionary<string, object?>> variables, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(variables);
        return Compute(input, value => template.Render(LiquidTemplate.BindVariables(variables(RenderInput(value)))),
            StepName(name, "Render Liquid template"));
    }

    internal static T RenderInput<T>(T value) => value is SecretRef or SecretLease
        ? throw new ArgumentException("Configuration rendering accepts only non-secret inputs.")
        : value;
}

public static class RenderingExtensions
{
    /// <summary>Renders UTF-8 text combining two resolved values (for example, a controller ScopeOutput and a per-target value).</summary>
    public static ValueRef<ReadOnlyMemory<byte>> RenderText<TFirst, TSecond>(
        this StepBuilder builder,
        ValueRef<TFirst> first,
        ValueRef<TSecond> second,
        Func<TFirst, TSecond, string> render,
        string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(render);
        return builder.Compute<TFirst, TSecond, ReadOnlyMemory<byte>>(first, second,
            (firstValue, secondValue) => Encoding.UTF8.GetBytes(render(
                StepBuilder.RenderInput(firstValue), StepBuilder.RenderInput(secondValue))),
            StepBuilder.StepName(name, "Render text"));
    }

    /// <summary>Renders bytes combining two resolved values (for example, a controller ScopeOutput and a per-target value).</summary>
    public static ValueRef<ReadOnlyMemory<byte>> RenderBytes<TFirst, TSecond>(
        this StepBuilder builder,
        ValueRef<TFirst> first,
        ValueRef<TSecond> second,
        Func<TFirst, TSecond, ReadOnlyMemory<byte>> render,
        string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(render);
        return builder.Compute<TFirst, TSecond, ReadOnlyMemory<byte>>(first, second,
            (firstValue, secondValue) => render(
                StepBuilder.RenderInput(firstValue), StepBuilder.RenderInput(secondValue)).ToArray(),
            StepBuilder.StepName(name, "Render bytes"));
    }

    /// <summary>Renders a Liquid template using variables projected from two resolved values.</summary>
    public static ValueRef<ReadOnlyMemory<byte>> RenderLiquid<TFirst, TSecond>(
        this StepBuilder builder,
        LiquidTemplate template,
        ValueRef<TFirst> first,
        ValueRef<TSecond> second,
        Func<TFirst, TSecond, IReadOnlyDictionary<string, object?>> variables,
        string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(variables);
        return builder.Compute(first, second,
            (firstValue, secondValue) => template.Render(LiquidTemplate.BindVariables(variables(
                StepBuilder.RenderInput(firstValue), StepBuilder.RenderInput(secondValue)))),
            StepBuilder.StepName(name, "Render Liquid template"));
    }
}
