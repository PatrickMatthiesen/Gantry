using System.Collections;
using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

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

public enum InputFormat
{
    None,
    IpAddress,
    Ipv4,
    Ipv6,
    Fqdn,
    Uri
}

public sealed record InputField(
    string Name,
    InputFieldType Type,
    bool Required = false,
    bool NonEmpty = false,
    InputFormat Format = InputFormat.None,
    string? Pattern = null)
{
    /// <summary>Masks the field's value in configuration inspection and provenance.</summary>
    public bool Sensitive { get; init; }
}

public sealed record InputValidationResult(IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool IsValid => Diagnostics.All(diagnostic => diagnostic.Severity != DiagnosticSeverity.Error);
}

public sealed class InputSchema
{
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(100);
    private readonly ImmutableHashSet<string> _fieldNames;
    private readonly Dictionary<string, Regex> _patterns = new(StringComparer.Ordinal);

    public InputSchema(IEnumerable<InputField> fields, bool allowUnknownKeys = false)
    {
        Fields = [.. fields];
        AllowUnknownKeys = allowUnknownKeys;
        var names = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        foreach (var field in Fields)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(field.Name);
            if (!names.Add(field.Name))
                throw new ArgumentException($"Duplicate input field '{field.Name}'.", nameof(fields));

            if (!Enum.IsDefined(field.Type)
                || !Enum.IsDefined(field.Format)
                || field.NonEmpty && field.Type is InputFieldType.Int or InputFieldType.Bool
                || field.Type != InputFieldType.String && (field.Format != InputFormat.None || field.Pattern is not null))
            {
                throw new ArgumentException($"Invalid schema for input '{field.Name}'.", nameof(fields));
            }

            if (field.Pattern is not null)
            {
                try
                {
                    _patterns.Add(field.Name, new Regex(field.Pattern, RegexOptions.CultureInvariant, PatternTimeout));
                }
                catch (RegexParseException)
                {
                    throw new ArgumentException($"Invalid regex pattern for input '{field.Name}'.", nameof(fields));
                }
            }
        }

        _fieldNames = names.ToImmutable();
    }

    public ImmutableArray<InputField> Fields { get; }
    public bool AllowUnknownKeys { get; }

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
            else if (value is string text)
            {
                var suggestion = FormatSuggestion(text, field.Format);
                if (suggestion is not null)
                {
                    Add("INPUT_FORMAT", field.Name, $"Input '{field.Name}' has an invalid {field.Format} format.", suggestion);
                }
                else if (_patterns.TryGetValue(field.Name, out var pattern))
                {
                    try
                    {
                        if (!pattern.IsMatch(text))
                            Add("INPUT_FORMAT", field.Name, $"Input '{field.Name}' does not match its schema pattern.",
                                "Supply a string that matches the schema pattern.");
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        Add("INPUT_FORMAT", field.Name, $"Pattern validation timed out for input '{field.Name}'.",
                            "Supply a shorter value or simplify the schema pattern.");
                    }
                }
            }
        }

        if (!AllowUnknownKeys)
        {
            foreach (var key in entries.Keys.Order(StringComparer.Ordinal))
            {
                if (!_fieldNames.Contains(key))
                    Add("INPUT_UNKNOWN", key, $"Unknown input '{key}'.", "Remove the key or add it to the input schema.");
            }
        }

        return new InputValidationResult(diagnostics.ToImmutableArray());

        void Add(string code, string key, string message, string suggestion)
        {
            int? line = lines is not null && lines.TryGetValue(key, out var number) ? number : null;
            diagnostics.Add(new Diagnostic(code, DiagnosticSeverity.Error, message, filePath, line, suggestion));
        }
    }

    private static string? FormatSuggestion(string value, InputFormat format) => format switch
    {
        InputFormat.IpAddress when !IsIpv4(value) && !IsIpv6(value) => "Supply an IPv4 or IPv6 address.",
        InputFormat.Ipv4 when !IsIpv4(value) => "Supply an IPv4 address such as 192.0.2.10.",
        InputFormat.Ipv6 when !IsIpv6(value) => "Supply an IPv6 address such as 2001:db8::10.",
        InputFormat.Fqdn when !IsFqdn(value) => "Supply a fully qualified host name such as host.example.com.",
        InputFormat.Uri when !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString()
            => "Supply an absolute URI such as https://example.com/path.",
        _ => null
    };

    private static bool IsIpv4(string value) =>
        IPAddress.TryParse(value, out var address) && address.AddressFamily == AddressFamily.InterNetwork
        && value == address.ToString();

    private static bool IsIpv6(string value) =>
        !value.Contains('[') && !value.Contains(']') && !value.Contains('%')
        && IPAddress.TryParse(value, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6;

    private static bool IsFqdn(string value)
    {
        var name = value.EndsWith('.') ? value[..^1] : value;
        if (name.Length > 253 || !name.Contains('.'))
            return false;

        var labels = name.Split('.');
        return labels[^1].Any(char.IsAsciiLetter) && labels.All(label => label.Length is >= 1 and <= 63
            && char.IsAsciiLetterOrDigit(label[0]) && char.IsAsciiLetterOrDigit(label[^1])
            && label.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'));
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
