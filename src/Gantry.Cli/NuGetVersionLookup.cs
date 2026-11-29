using System.Text.Json;
using NuGet.Versioning;

namespace Gantry.Cli;

internal static class NuGetVersionLookup
{
    public static async Task<string> LatestAsync(HttpClient client, string package, CancellationToken cancellationToken)
    {
        var url = $"https://api.nuget.org/v3-flatcontainer/{package.ToLowerInvariant()}/index.json";
        using var response = await client.GetAsync(url, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidOperationException($"Package '{package}' was not found on NuGet.org.");
        response.EnsureSuccessStatusCode();

        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var index = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
        if (index.RootElement.ValueKind != JsonValueKind.Object ||
            !index.RootElement.TryGetProperty("versions", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"NuGet.org returned an invalid version index for '{package}'.");

        var versions = entries.EnumerateArray()
            .Select(entry => entry.ValueKind == JsonValueKind.String && NuGetVersion.TryParse(entry.GetString(), out var version)
                ? version : null)
            .OfType<NuGetVersion>()
            .ToArray();
        var latest = versions.Where(version => !version.IsPrerelease).Max() ?? versions.Max();
        return latest?.ToNormalizedString() ??
            throw new InvalidOperationException($"No versions of '{package}' were found on NuGet.org.");
    }
}
