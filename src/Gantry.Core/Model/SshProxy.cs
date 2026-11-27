using System.Globalization;
using System.Text.RegularExpressions;

namespace Gantry.Core.Model;

public enum SshProxyKind
{
    PamProxy,
    ProxyJump
}

public enum PamProxyPreset
{
    Custom,
    CyberArkPsmp,
    BeyondTrust,
    Wallix,
    Safeguard
}

public enum FileTransferMode
{
    Auto,
    Sftp,
    Shell
}

public sealed record SshProxyConfig(string Id, SshProxyKind Kind, string Host)
{
    public int Port { get; init; } = 22;
    public string? HostKeySha256 { get; init; }
    public PamProxyPreset Preset { get; init; } = PamProxyPreset.Custom;
    public string? VaultUser { get; init; }
    public string? User { get; init; }
    public string? Domain { get; init; }
    public string? Service { get; init; }
    public string? IdentityKey { get; init; }
    public string? UsernameTemplate { get; init; }
    public FileTransferMode FileTransfer { get; init; } = FileTransferMode.Auto;
    public int ConnectTimeoutSeconds { get; init; } = 30;

    public string? ResolveIdentityKeyPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (IdentityKey is "~")
            return home;
        if (IdentityKey is [ '~', '/', .. ] or [ '~', '\\', .. ])
            return Path.Join(home, IdentityKey.AsSpan(2));
        return IdentityKey;
    }
}

public static class PamUsernameFormatter
{
    private static readonly Regex TemplateToken = new(@"\{([^{}]*)\}|[{}]", RegexOptions.NonBacktracking);
    private static readonly HashSet<string> Placeholders = new(StringComparer.Ordinal)
    {
        "vaultUser", "targetUser", "targetAddress", "targetPort", "domain", "service"
    };

    public static string Format(SshProxyConfig proxy, string targetUser, string targetAddress, int targetPort = 22)
    {
        ArgumentNullException.ThrowIfNull(proxy);
        if (proxy.Kind != SshProxyKind.PamProxy)
            throw new ArgumentException("A PAM proxy is required.", nameof(proxy));

        var vaultUser = proxy.VaultUser ?? Environment.GetEnvironmentVariable("GANTRY_PAM_USER");
        if (string.IsNullOrWhiteSpace(vaultUser))
            vaultUser = Environment.UserName;

        var domain = proxy.Domain ?? "";
        var port = targetPort.ToString(CultureInfo.InvariantCulture);
        return proxy.Preset switch
        {
            PamProxyPreset.CyberArkPsmp =>
                $"{vaultUser}@{targetUser}{(domain.Length == 0 ? "" : "#" + domain)}@{targetAddress}{(targetPort == 22 ? "" : "#" + port)}",
            PamProxyPreset.BeyondTrust =>
                $"{vaultUser}+{targetUser}{(domain.Length == 0 ? "" : "@" + domain)}+{targetAddress}",
            PamProxyPreset.Wallix => $"{targetUser}@{domain}@{targetAddress}+{proxy.Service ?? "OpenSSH"}:{vaultUser}",
            PamProxyPreset.Safeguard => $"{vaultUser}%{targetUser}@{targetAddress}",
            PamProxyPreset.Custom => FormatCustom(proxy.UsernameTemplate, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["vaultUser"] = vaultUser,
                ["targetUser"] = targetUser,
                ["targetAddress"] = targetAddress,
                ["targetPort"] = port,
                ["domain"] = domain,
                ["service"] = proxy.Service ?? ""
            }),
            _ => throw new ArgumentOutOfRangeException(nameof(proxy), proxy.Preset, "Unknown PAM proxy preset.")
        };
    }

    /// <summary>Returns unknown placeholder names and messages for invalid template syntax.</summary>
    public static IReadOnlyList<string> ValidateTemplate(string template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (template.Length == 0)
            return ["The username template is empty."];
        if (template.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return ["The username template contains whitespace or control characters."];

        var errors = new List<string>();
        foreach (Match token in TemplateToken.Matches(template))
        {
            var name = token.Groups[1].Value;
            if (name.Length == 0)
                errors.Add("The username template contains an unmatched brace or empty placeholder.");
            else if (!Placeholders.Contains(name))
                errors.Add(name);
        }
        return errors;
    }

    private static string FormatCustom(string? template, IReadOnlyDictionary<string, string> values)
    {
        ArgumentException.ThrowIfNullOrEmpty(template);
        var errors = ValidateTemplate(template);
        if (errors.Count > 0)
            throw new ArgumentException($"Invalid username template: {string.Join(", ", errors)}", nameof(template));

        return TemplateToken.Replace(template, token => values[token.Groups[1].Value]);
    }
}
