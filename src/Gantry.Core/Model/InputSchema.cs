using System.Collections;
using System.Collections.Immutable;

namespace Gantry.Core.Model;

public enum InputFieldType
{
    String,
    Int,
    Bool,
    Object,
    Array,
    SecretRef
}

public sealed record InputField(
    string Name,
    InputFieldType Type,
    bool Required = false,
    bool NonEmpty = false);

public sealed record InputValidationResult(IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool IsValid => Diagnostics.All(diagnostic => diagnostic.Severity != DiagnosticSeverity.Error);
}

public sealed class InputSchema
{
    private readonly ImmutableHashSet<string> _fieldNames;

    public InputSchema(IEnumerable<InputField> fields)
    {
        Fields = [.. fields];
        var names = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        foreach (var field in Fields)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(field.Name);
            if (!names.Add(field.Name))
                throw new ArgumentException($"Duplicate input field '{field.Name}'.", nameof(fields));

            if (!Enum.IsDefined(field.Type)
                || field.NonEmpty && field.Type is InputFieldType.Int or InputFieldType.Bool)
            {
                throw new ArgumentException($"Invalid schema for input '{field.Name}'.", nameof(fields));
            }
        }

        _fieldNames = names.ToImmutable();
    }

    public ImmutableArray<InputField> Fields { get; }

    /// <summary>Validates native manifest values. Source lines are one-based.</summary>
    public InputValidationResult Validate(
        IReadOnlyDictionary<string, object?> inputs,
        string? filePath = null,
        IReadOnlyDictionary<string, int>? lines = null)
    {
        var entries = inputs.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        var diagnostics = new List<Diagnostic>();
        foreach (var field in Fields)
        {
            if (!entries.TryGetValue(field.Name, out var value) || value is null)
            {
                if (field.Required || field.NonEmpty && entries.ContainsKey(field.Name))
                {
                    Add("INPUT_REQUIRED", field.Name, $"Input '{field.Name}' requires a value.",
                        "Supply a value for this input.");
                }
            }
            else if (!MatchesType(value, field.Type))
            {
                Add("INPUT_TYPE", field.Name, $"Input '{field.Name}' must be of type {field.Type}.",
                    $"Supply a {field.Type} value.");
            }
            else if (field.NonEmpty && IsEmpty(value))
            {
                Add("INPUT_EMPTY", field.Name, $"Input '{field.Name}' must not be empty.",
                    "Supply a non-empty value.");
            }
        }

        foreach (var key in entries.Keys.Order(StringComparer.Ordinal))
        {
            if (!_fieldNames.Contains(key))
                Add("INPUT_UNKNOWN", key, $"Unknown input '{key}'.", "Remove the key or add it to the input schema.");
        }

        return new InputValidationResult(diagnostics.ToImmutableArray());

        void Add(string code, string key, string message, string suggestion)
        {
            int? line = lines is not null && lines.TryGetValue(key, out var number) ? number : null;
            diagnostics.Add(new Diagnostic(code, DiagnosticSeverity.Error, message, filePath, line, suggestion));
        }
    }

    private static bool MatchesType(object value, InputFieldType type) => type switch
    {
        InputFieldType.String => value is string,
        InputFieldType.Int => value is sbyte or byte or short or ushort or int or uint or long
            or ulong and <= long.MaxValue,
        InputFieldType.Bool => value is bool,
        InputFieldType.Object => value is IReadOnlyDictionary<string, object?> or IDictionary<string, object?>,
        InputFieldType.Array => value is Array { Rank: 1 } or IList and not Array or IReadOnlyList<object?>,
        InputFieldType.SecretRef => value is SecretRef,
        _ => false
    };

    private static bool IsEmpty(object value) => value switch
    {
        string text => string.IsNullOrWhiteSpace(text),
        ICollection collection => collection.Count == 0,
        IReadOnlyDictionary<string, object?> map => map.Count == 0,
        IReadOnlyList<object?> list => list.Count == 0,
        _ => false
    };
}
