using System.Collections;
using System.Globalization;
using System.Text;
using Fluid;
using Fluid.Values;

namespace Gantry.Core.Dsl;

/// <summary>A parsed Liquid template for controller-side configuration rendering.</summary>
public sealed class LiquidTemplate
{
    private const int MaxSourceLength = 256 * 1024;
    private const int MaxModelDepth = 32;
    private const int MaxModelValues = 10_000;

    private static readonly FluidParser Parser = new();
    private static readonly TemplateOptions Options = new TemplateOptionsBuilder()
        .WithModelNamesComparer(StringComparer.Ordinal)
        .WithCultureInfo(CultureInfo.InvariantCulture)
        .WithTimeZone(TimeZoneInfo.Utc)
        .WithStrictVariables()
        .WithStrictFilters()
        .WithMaxSteps(100_000)
        .WithMaxOutputSize(1_048_576)
        .WithMaxCollectionSize(MaxModelValues)
        .Build();

    private readonly IFluidTemplate _template;

    private LiquidTemplate(IFluidTemplate template) => _template = template;

    /// <summary>Parses Liquid source into a reusable template.</summary>
    public static LiquidTemplate Parse(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return ParseSource(source, "Liquid template");
    }

    private static readonly AsyncLocal<string?> SolutionDirectory = new();

    internal sealed class SolutionScope : IDisposable
    {
        private readonly string? _previous = SolutionDirectory.Value;

        public SolutionScope(string directory) => SolutionDirectory.Value = Path.GetFullPath(directory);

        public void Dispose() => SolutionDirectory.Value = _previous;
    }

    /// <summary>Loads a template relative to the active solution, or the working directory outside Gantry.</summary>
    public static LiquidTemplate Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (SolutionDirectory.Value is { } directory)
            path = Path.GetFullPath(path, directory);
        return ParseSource(File.ReadAllText(path), $"Liquid template '{path}'");
    }

    private static LiquidTemplate ParseSource(string source, string description)
    {
        if (source.Length > MaxSourceLength)
            throw new FormatException($"{description} exceeds the {MaxSourceLength} character source limit.");
        if (!Parser.TryParse(source, out var template, out var error))
            throw new FormatException($"{description} has invalid syntax. {error}");
        return new LiquidTemplate(template);
    }

    internal static IReadOnlyDictionary<string, FluidValue> BindVariables(IReadOnlyDictionary<string, object?>? variables)
    {
        var remaining = MaxModelValues;
        return BindMap(variables, 0, ref remaining);
    }

    internal ReadOnlyMemory<byte> Render(IReadOnlyDictionary<string, FluidValue> variables)
    {
        var context = new TemplateContext(Options);
        foreach (var (name, value) in variables)
            context.SetValue(name, value);

        return Encoding.UTF8.GetBytes(_template.Render(context));
    }

    private static Dictionary<string, FluidValue> BindMap(IReadOnlyDictionary<string, object?>? values, int depth,
        ref int remaining)
    {
        var map = new Dictionary<string, FluidValue>(StringComparer.Ordinal);
        if (values is not null)
        {
            foreach (var (key, value) in values)
                map.Add(key, BindValue(value, depth + 1, ref remaining));
        }
        return map;
    }

    private static FluidValue BindValue(object? value, int depth, ref int remaining)
    {
        if (depth > MaxModelDepth || --remaining < 0)
            throw new ArgumentException("Liquid variables exceed the model size or nesting limit.");

        return value switch
        {
            null => NilValue.Instance,
            string or bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
                => FluidValue.Create(value, Options),
            IReadOnlyDictionary<string, object?> map => FluidValue.Create(BindMap(map, depth, ref remaining), Options),
            IList list => BindList(list, depth, ref remaining),
            _ => throw new ArgumentException("Liquid variables must contain only non-secret scalar values, maps, or lists.")
        };
    }

    private static ArrayValue BindList(IList values, int depth, ref int remaining)
    {
        if (values.Count > remaining)
            throw new ArgumentException("Liquid variables exceed the model size or nesting limit.");

        var list = new List<FluidValue>(values.Count);
        foreach (var value in values)
            list.Add(BindValue(value, depth + 1, ref remaining));

        return ArrayValue.Create(list);
    }
}
