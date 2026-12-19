using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Gantry.Core.Dsl;

/// <summary>Source for a controller-side Jinja template and the explicitly configured Python executable.</summary>
public sealed class JinjaTemplate
{
    private const int MaxSourceLength = 256 * 1024;
    private const int MaxModelDepth = 32;
    private const int MaxModelValues = 10_000;
    private const int MaxModelTextLength = 1024 * 1024;

    private readonly string _source;
    private readonly string _pythonExecutable;

    private JinjaTemplate(string source, string pythonExecutable)
    {
        _source = source;
        _pythonExecutable = pythonExecutable;
    }

    /// <summary>Captures source without starting Python or checking the Jinja syntax.</summary>
    public static JinjaTemplate FromSource(string source, string pythonExecutable)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(pythonExecutable);
        if (!Path.IsPathFullyQualified(pythonExecutable))
            throw new ArgumentException("The Jinja Python executable must be an absolute path.", nameof(pythonExecutable));
        if (source.Length > MaxSourceLength)
            throw new FormatException($"The Jinja template exceeds the {MaxSourceLength} character source limit.");
        if (source.StartsWith("#jinja2:", StringComparison.Ordinal))
            throw new FormatException("Ansible Jinja settings headers are not supported.");
        return new JinjaTemplate(source, pythonExecutable);
    }

    /// <summary>Reads source on the controller. Relative source paths use the process working directory.</summary>
    public static JinjaTemplate Load(string path, string pythonExecutable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var file = File.OpenRead(path);
        // A UTF-8 character takes at most three bytes per UTF-16 code unit. Allow a UTF-8 BOM.
        if (file.Length > MaxSourceLength * 3 + 3)
            throw new FormatException($"The Jinja template exceeds the {MaxSourceLength} character source limit.");
        using var reader = new StreamReader(file, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        var source = reader.ReadToEnd();
        return FromSource(source.StartsWith('\uFEFF') ? source[1..] : source, pythonExecutable);
    }

    internal ReadOnlyMemory<byte> BindVariables(IReadOnlyDictionary<string, object?>? variables)
    {
        var request = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(request);
        writer.WriteStartObject();
        writer.WriteString("source", _source);
        writer.WritePropertyName("variables");
        var remainingValues = MaxModelValues;
        var remainingText = MaxModelTextLength;
        WriteMap(writer, variables, 0, ref remainingValues, ref remainingText);
        writer.WriteEndObject();
        writer.Flush();
        return request.WrittenMemory;
    }

    internal ReadOnlyMemory<byte> Render(ReadOnlyMemory<byte> request) => JinjaPython.Render(_pythonExecutable, request);

    private static void WriteMap(Utf8JsonWriter writer, IReadOnlyDictionary<string, object?>? values, int depth,
        ref int remainingValues, ref int remainingText)
    {
        writer.WriteStartObject();
        if (values is not null)
        {
            foreach (var (name, value) in values)
            {
                if (name is null)
                    throw VariablesException.NullMapKey();
                CountText(name, ref remainingText);
                writer.WritePropertyName(name);
                WriteValue(writer, value, depth + 1, ref remainingValues, ref remainingText);
            }
        }
        writer.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value, int depth, ref int remainingValues,
        ref int remainingText)
    {
        if (depth > MaxModelDepth || --remainingValues < 0)
            throw VariablesException.ModelLimit();

        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string text:
                CountText(text, ref remainingText);
                writer.WriteStringValue(text);
                break;
            case bool boolean:
                writer.WriteBooleanValue(boolean);
                break;
            case byte or sbyte or short or ushort or int or uint or long:
                writer.WriteNumberValue(Convert.ToInt64(value));
                break;
            case ulong integer:
                writer.WriteNumberValue(integer);
                break;
            case float number when float.IsFinite(number):
                WriteReal(writer, number.ToString("R", CultureInfo.InvariantCulture));
                break;
            case double number when double.IsFinite(number):
                WriteReal(writer, number.ToString("R", CultureInfo.InvariantCulture));
                break;
            case decimal number:
                WriteReal(writer, number.ToString(CultureInfo.InvariantCulture));
                break;
            case IReadOnlyDictionary<string, object?> map:
                WriteMap(writer, map, depth, ref remainingValues, ref remainingText);
                break;
            case IList list:
                writer.WriteStartArray();
                foreach (var item in list)
                    WriteValue(writer, item, depth + 1, ref remainingValues, ref remainingText);
                writer.WriteEndArray();
                break;
            default:
                throw VariablesException.UnsupportedValue();
        }
    }

    private static void WriteReal(Utf8JsonWriter writer, string number)
    {
        // Python's JSON parser uses the fraction or exponent to distinguish floats from integers.
        writer.WriteRawValue(number.AsSpan().IndexOfAny('.', 'E', 'e') < 0 ? number + ".0" : number);
    }

    private static void CountText(string value, ref int remaining)
    {
        remaining -= value.Length;
        if (remaining < 0)
            throw VariablesException.TextLimit();
    }

    // Only fixed validation messages may cross the diagnostics boundary.
    internal sealed class VariablesException : ArgumentException
    {
        internal const string Code = "JINJA_VARIABLES_INVALID";

        private VariablesException(string message) : base(message) { }

        internal static VariablesException UnsupportedValue() => new(
            "RenderJinja variables must contain only non-secret scalars, string-keyed maps, or lists. " +
            "Use Dictionary<string, object?> for nested C# objects and pass only finite numbers.");

        internal static VariablesException NullMapKey() => new(
            "RenderJinja variable map keys must be non-null strings. Replace null keys with string keys.");

        internal static VariablesException ModelLimit() => new(
            $"RenderJinja variables exceed the model limit. Use at most {MaxModelDepth} levels of nesting and {MaxModelValues} values.");

        internal static VariablesException TextLimit() => new(
            $"RenderJinja variables exceed the text limit. Use at most {MaxModelTextLength} characters across map keys and string values.");
    }
}
