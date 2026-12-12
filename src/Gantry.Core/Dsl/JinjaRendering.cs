using Gantry.Core.Ir;

namespace Gantry.Core.Dsl;

public abstract partial class StepBuilder
{
    /// <summary>Renders a Jinja template with a snapshot of the supplied non-secret variables.</summary>
    public ValueRef<ReadOnlyMemory<byte>> RenderJinja(JinjaTemplate template,
        IReadOnlyDictionary<string, object?>? variables = null, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        var request = template.BindVariables(variables);
        return RenderBytes(() => template.Render(request), StepName(name, "Render Jinja template"));
    }

    /// <summary>Renders a Jinja template using non-secret variables projected for the current target.</summary>
    public ValueRef<ReadOnlyMemory<byte>> RenderJinja<T>(JinjaTemplate template, ValueRef<T> input,
        Func<T, IReadOnlyDictionary<string, object?>> variables, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(variables);
        return RenderBytes(input, value => template.Render(template.BindVariables(variables(value))),
            StepName(name, "Render Jinja template"));
    }
}
