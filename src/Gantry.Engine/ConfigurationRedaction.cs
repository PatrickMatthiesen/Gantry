using System.Collections;
using System.Globalization;
using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Secrets;

namespace Gantry.Engine;

internal sealed class ConfigurationRedaction(EngineRequest request, IReadOnlyList<TargetHost> targets) : IDisposable
{
    private readonly HashSet<string> _sensitiveInputs = SensitiveFields([request.Environment.EnvironmentSchema, request.Pipeline.Inputs]);
    private readonly Dictionary<TargetHost, HashSet<string>> _sensitiveVariables = new(ReferenceEqualityComparer.Instance);
    private readonly List<(SecretLease Lease, IDisposable Registration)> _registrations = [];
    private SecretRedactor? _textRedactor;

    public bool OmitCommands => request.RedactConfigurationValues;

    public bool MaskInput(string key) => request.RedactConfigurationValues || _sensitiveInputs.Contains(key);

    public bool MaskVariable(TargetHost target, string key)
    {
        if (request.RedactConfigurationValues)
            return true;
        if (request.Environment.TargetSchemas.Count == 0)
            return false;

        if (!_sensitiveVariables.TryGetValue(target, out var fields))
        {
            fields = SensitiveFields(TargetSchemas(request.Environment, target));
            _sensitiveVariables.Add(target, fields);
        }

        return fields.Contains(key);
    }

    public static IEnumerable<InputSchema> TargetSchemas(EnvironmentConfig environment, TargetHost target) =>
        environment.TargetSchemas
            .Where(rule => string.IsNullOrEmpty(rule.Group) || target.Groups.Contains(rule.Group, StringComparer.Ordinal))
            .Select(rule => rule.Schema);

    public static ResolvedValueInfo DisplayValue(string key, string scope, object? value, ConfigOrigin origin, bool masked) =>
        masked ? new ResolvedValueInfo(key, scope, "[redacted]", origin) : ResolvedValueInfo.FromValue(key, scope, value, origin);

    public string RedactText(string text) => (_textRedactor ??= CreateTextRedactor()).Redact(text);

    private SecretRedactor CreateTextRedactor()
    {
        var redactor = new SecretRedactor();
        if (!request.RedactConfigurationValues && _sensitiveInputs.Count == 0 && request.Environment.TargetSchemas.Count == 0)
            return redactor;

        var literals = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);

        foreach (var (key, value) in request.Environment.Inputs)
        {
            if (MaskInput(key))
                Collect(value);
        }

        foreach (var target in targets)
        foreach (var (key, value) in target.Variables)
        {
            if (MaskVariable(target, key))
                Collect(value);
        }

        foreach (var literal in literals)
        {
            var lease = new SecretLease(Encoding.UTF8.GetBytes(literal));
            _registrations.Add((lease, redactor.Register(lease)));
        }

        return redactor;

        void Collect(object? value)
        {
            switch (value)
            {
                case string { Length: > 0 } text:
                    literals.Add(text);
                    break;
                case SecretRef reference:
                    literals.Add(reference.Key);
                    break;
                case bool boolean:
                    literals.Add(boolean.ToString());
                    literals.Add(boolean ? "true" : "false");
                    break;
                case IFormattable number when value is sbyte or byte or short or ushort or int or uint or long or ulong
                    or float or double or decimal:
                    literals.Add(number.ToString(null, CultureInfo.InvariantCulture));
                    literals.Add(number.ToString(null, CultureInfo.CurrentCulture));
                    break;
                case IEnumerable<KeyValuePair<string, object?>> map when visited.Add(value):
                    foreach (var entry in map)
                        Collect(entry.Value);
                    break;
                case IEnumerable collection when visited.Add(value):
                    foreach (var item in collection)
                        Collect(item);
                    break;
            }
        }
    }

    public void Dispose()
    {
        foreach (var (lease, registration) in _registrations)
        {
            registration.Dispose();
            lease.Dispose();
        }
    }

    private static HashSet<string> SensitiveFields(IEnumerable<InputSchema?> schemas) => schemas
        .OfType<InputSchema>()
        .SelectMany(schema => schema.Fields)
        .Where(field => field.Sensitive)
        .Select(field => field.Name)
        .ToHashSet(StringComparer.Ordinal);
}
