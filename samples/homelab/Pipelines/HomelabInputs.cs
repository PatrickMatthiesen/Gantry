using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;

namespace Gantry.Samples.Homelab;

internal static class HomelabInputs
{
    public static InputSchema Schema { get; } = new([
        Text("sharePointAdminUrl"), Text("sharePointClientId"), Text("sharePointTenantId"), Text("sharePointThumbprint"),
        new("sharePointSites", InputFieldType.Array, NonEmpty: true),
        new("adGuardRewrites", InputFieldType.Array), new("adGuardRemovals", InputFieldType.Array),
        Text("pelicanPanelUrl"), Text("pelicanPanelSha256"), Text("pelicanWingsUrl"), Text("pelicanWingsSha256"),
        Text("pelicanWingsVersion"), Text("pelicanMinimumWingsVersion"), Text("pelicanHealthUrl"),
        Text("metricsLinuxUrl"), Text("metricsLinuxSha256"), Text("metricsWindowsUrl"), Text("metricsWindowsSha256"),
        new("metricsSecret", InputFieldType.SecretRef, NonEmpty: true)
    ]);

    public static ArtifactSpec Artifact(PipelineInputs inputs, string prefix, ArtifactSpec fallback) =>
        fallback with
        {
            Source = inputs.Parse(prefix + "Url", fallback.Source, HttpUri),
            Sha256 = inputs.Parse(prefix + "Sha256", fallback.Sha256,
                value => value.Length == 64 && value.All(char.IsAsciiHexDigit) ? value : null)
        };

    public static Uri? HttpUri(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.Host.Length != 0
            ? uri : null;

    public static Guid Guid(PipelineInputs inputs, string key) =>
        inputs.Get<string?>(key, null) is not { } value ? System.Guid.Empty :
        System.Guid.TryParse(value, out var guid) ? guid : throw new PipelineInputException(key);

    public static IReadOnlyList<Uri>? Sites(PipelineInputs inputs)
    {
        const string key = "sharePointSites";
        return inputs.Get<IReadOnlyList<object?>?>(key, null)?.Select(value =>
            value is string text && HttpUri(text) is { } uri ? uri : throw new PipelineInputException(key)).ToArray();
    }

    public static IReadOnlyList<DnsRewrite>? Rewrites(PipelineInputs inputs, string key, bool removals)
    {
        var entries = inputs.Get<IReadOnlyList<object?>?>(key, null);
        var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return entries?.Select(value =>
        {
            if (removals && value is string removed && Domain(removed))
                return new DnsRewrite(removed, "");
            if (!removals && value is IReadOnlyDictionary<string, object?> map && map.Count == 2 &&
                map.GetValueOrDefault("domain") is string domain && Domain(domain) &&
                map.GetValueOrDefault("answer") is string answer && !string.IsNullOrWhiteSpace(answer))
                return new DnsRewrite(domain, answer);
            throw new PipelineInputException(key);
        }).ToArray();

        bool Domain(string value) => value.Trim().TrimEnd('.') is { Length: > 0 } normalized && domains.Add(normalized);
    }

    private static InputField Text(string name) => new(name, InputFieldType.String, NonEmpty: true);
}
