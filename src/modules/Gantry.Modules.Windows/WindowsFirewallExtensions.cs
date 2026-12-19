using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;

namespace Gantry.Modules.Windows;

/// <summary>Traffic direction for a Windows Firewall rule.</summary>
public enum WindowsFirewallDirection
{
    Inbound,
    Outbound
}

/// <summary>Enforcement action for a Windows Firewall rule.</summary>
public enum WindowsFirewallAction
{
    Allow,
    Block
}

/// <summary>Transport or network protocol matched by a Windows Firewall rule.</summary>
public enum WindowsFirewallProtocol
{
    Any,
    Tcp,
    Udp,
    IcmpV4,
    IcmpV6
}

/// <summary>Windows Firewall profiles to which a rule applies.</summary>
[Flags]
public enum WindowsFirewallProfiles
{
    Domain = 1,
    Private = 2,
    Public = 4,
    Any = Domain | Private | Public
}

/// <summary>Desired state of one explicitly named Windows Firewall rule.</summary>
/// <remarks>
/// Gantry reconciles only the single rule identified by <see cref="Name"/> and never flushes or resets
/// other firewall rules. To guard against accidental management lockout (WinRM, SSH, RDP), inbound
/// <see cref="WindowsFirewallAction.Block"/> rules for <see cref="WindowsFirewallProtocol.Tcp"/> or
/// <see cref="WindowsFirewallProtocol.Any"/> are rejected unless scoped by <see cref="LocalPorts"/>,
/// <see cref="RemoteAddresses"/>, or <see cref="Program"/>, or explicitly permitted via
/// <see cref="AllowBroadInboundBlock"/>.
/// </remarks>
public sealed record WindowsFirewallRule(string Name, bool Installed = true)
{
    public WindowsFirewallDirection Direction { get; init; } = WindowsFirewallDirection.Inbound;
    public WindowsFirewallAction Action { get; init; } = WindowsFirewallAction.Allow;
    public WindowsFirewallProtocol Protocol { get; init; } = WindowsFirewallProtocol.Tcp;

    /// <summary>Local ports or port ranges (e.g. "443", "8000-8080"), or null/empty/"Any" for any port.</summary>
    public IReadOnlyList<string>? LocalPorts { get; init; }

    /// <summary>Remote ports or port ranges (e.g. "443", "8000-8080"), or null/empty/"Any" for any port.</summary>
    public IReadOnlyList<string>? RemotePorts { get; init; }

    /// <summary>Remote IP addresses or CIDR prefixes (e.g. "10.0.0.0/24", "2001:db8::/32"), or null/empty/"Any".</summary>
    public IReadOnlyList<string>? RemoteAddresses { get; init; }

    public WindowsFirewallProfiles Profiles { get; init; } = WindowsFirewallProfiles.Any;
    public bool Enabled { get; init; } = true;

    /// <summary>Optional absolute local Windows executable path to scope the rule.</summary>
    public string? Program { get; init; }

    /// <summary>Optional rule description. When null, existing descriptions are left unchanged.</summary>
    public string? Description { get; init; }

    /// <summary>
    /// Explicitly permits an inbound block rule for TCP or Any protocol when LocalPorts, RemoteAddresses,
    /// and Program are all unconstrained. Defaults to <see langword="false"/> to prevent management lockout.
    /// </summary>
    public bool AllowBroadInboundBlock { get; init; }

    /// <summary>Timeout for the firewall mutation command. The probe uses the transport default.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(2);
}

public static class WindowsFirewallExtensions
{
    private const string Kind = "win-firewall-rule";
    private const string AbsentToken = "absent";

    /// <summary>Creates, updates, or removes one named Windows Firewall rule when its current state differs.</summary>
    /// <remarks>
    /// Requires an elevated Windows PowerShell target with the NetSecurity module. Uses exact rule name
    /// matching and never modifies or flushes unrelated firewall rules.
    /// </remarks>
    public static ValueRef<ChangeResult> EnsureWindowsFirewallRule(
        this StepBuilder s, WindowsFirewallRule rule, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(rule);
        var spec = ValidateAndSnapshot(rule);

        return s.Reconcile<FirewallMutation>(
            kind: Kind,
            name: name ?? $"Ensure Windows firewall rule {spec.Name} {(spec.Installed ? "installed" : "removed")}",
            probe: s.Platform.Windows(Probe(spec)),
            decide: (result, _) => Decide(spec, result),
            apply: (mutation, _) => Mutation(spec, mutation),
            result: ParseMutation);
    }

    private enum FirewallMutation
    {
        None,
        Create,
        Update,
        Remove
    }

    private sealed record FirewallRuleSpec(
        string Name,
        bool Installed,
        WindowsFirewallDirection Direction,
        WindowsFirewallAction Action,
        WindowsFirewallProtocol Protocol,
        string[] LocalPorts,
        string[] RemotePorts,
        string[] RemoteAddresses,
        WindowsFirewallProfiles Profiles,
        bool Enabled,
        string? Program,
        string? Description,
        TimeSpan Timeout);

    private static FirewallRuleSpec ValidateAndSnapshot(WindowsFirewallRule rule)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.Name);
        if (rule.Name != rule.Name.Trim() || rule.Name.Length > 256 ||
            rule.Name.IndexOfAny(['*', '?', '[', ']']) >= 0 || rule.Name.Any(char.IsControl))
            throw new ArgumentException("Expected one exact Windows firewall rule name without wildcards or control characters.", nameof(rule));

        if (!Enum.IsDefined(rule.Direction))
            throw new ArgumentOutOfRangeException(nameof(rule), "Unknown Windows firewall direction.");
        if (!Enum.IsDefined(rule.Action))
            throw new ArgumentOutOfRangeException(nameof(rule), "Unknown Windows firewall action.");
        if (!Enum.IsDefined(rule.Protocol))
            throw new ArgumentOutOfRangeException(nameof(rule), "Unknown Windows firewall protocol.");
        if (rule.Profiles == 0 || (rule.Profiles & ~WindowsFirewallProfiles.Any) != 0)
            throw new ArgumentOutOfRangeException(nameof(rule), "Unknown Windows firewall profile.");
        if (rule.Timeout <= TimeSpan.Zero || rule.Timeout > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(rule), "Timeout must be positive and at most one day.");

        var localPorts = NormalizePorts(rule.LocalPorts, nameof(rule.LocalPorts));
        var remotePorts = NormalizePorts(rule.RemotePorts, nameof(rule.RemotePorts));
        var remoteAddresses = NormalizeAddresses(rule.RemoteAddresses, nameof(rule.RemoteAddresses));

        var supportsPorts = rule.Protocol is WindowsFirewallProtocol.Tcp or WindowsFirewallProtocol.Udp;
        if (!supportsPorts && (!IsAnyList(localPorts) || !IsAnyList(remotePorts)))
            throw new ArgumentException("LocalPorts and RemotePorts require TCP or UDP protocol.", nameof(rule));

        string? program = null;
        if (rule.Program is not null)
        {
            program = ValidateLocalWindowsPath(rule.Program, nameof(rule.Program));
        }

        if (rule.Description is not null && rule.Description.Any(char.IsControl))
            throw new ArgumentException("Description cannot contain control characters.", nameof(rule));

        // Guard against accidental management lockout (WinRM, SSH, RDP).
        var isBroadInboundBlock = rule.Installed
            && rule.Direction == WindowsFirewallDirection.Inbound
            && rule.Action == WindowsFirewallAction.Block
            && rule.Protocol is WindowsFirewallProtocol.Any or WindowsFirewallProtocol.Tcp
            && CoversManagementOrAllPorts(localPorts)
            && IsUnconstrainedAddresses(remoteAddresses)
            && program is null;
        if (isBroadInboundBlock && !rule.AllowBroadInboundBlock)
        {
            throw new ArgumentException(
                "Inbound Block rules for TCP or Any protocol that cover all ports or standard management ports (22, 3389, 5985, 5986) must scope LocalPorts, RemoteAddresses, or Program, or set AllowBroadInboundBlock = true explicitly.",
                nameof(rule));
        }

        return new FirewallRuleSpec(
            rule.Name,
            rule.Installed,
            rule.Direction,
            rule.Action,
            rule.Protocol,
            localPorts,
            remotePorts,
            remoteAddresses,
            rule.Profiles,
            rule.Enabled,
            program,
            rule.Description,
            rule.Timeout);
    }

    private static string[] NormalizePorts(IReadOnlyList<string>? ports, string paramName)
    {
        if (ports is null || ports.Count == 0)
            return ["Any"];

        var normalized = new SortedSet<string>(StringComparer.Ordinal);
        var sawAny = false;
        foreach (var entry in ports)
        {
            if (string.IsNullOrWhiteSpace(entry) || entry != entry.Trim() || entry.Any(char.IsControl))
                throw new ArgumentException($"{paramName} contains an empty or malformed port entry.", paramName);

            if (entry.Equals("Any", StringComparison.OrdinalIgnoreCase))
            {
                sawAny = true;
                continue;
            }

            var dash = entry.IndexOf('-');
            if (dash >= 0)
            {
                var startText = entry[..dash];
                var endText = entry[(dash + 1)..];
                if (!TryParsePort(startText, out var start) || !TryParsePort(endText, out var end) || start > end)
                    throw new ArgumentException($"{paramName} contains an invalid port range '{entry}'.", paramName);
                normalized.Add(start == end
                    ? start.ToString(CultureInfo.InvariantCulture)
                    : $"{start.ToString(CultureInfo.InvariantCulture)}-{end.ToString(CultureInfo.InvariantCulture)}");
            }
            else
            {
                if (!TryParsePort(entry, out var port))
                    throw new ArgumentException($"{paramName} contains an invalid port '{entry}'.", paramName);
                normalized.Add(port.ToString(CultureInfo.InvariantCulture));
            }
        }

        if (sawAny)
        {
            if (normalized.Count > 0)
                throw new ArgumentException($"{paramName} cannot combine 'Any' with specific ports.", paramName);
            return ["Any"];
        }

        return [.. normalized];
    }

    private static bool TryParsePort(string text, out ushort port)
    {
        if (text.Length == 0 || text[0] == '0' ||
            !ushort.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port == 0)
        {
            port = 0;
            return false;
        }
        return true;
    }

    private static string[] NormalizeAddresses(IReadOnlyList<string>? addresses, string paramName)
    {
        if (addresses is null || addresses.Count == 0)
            return ["Any"];

        var normalized = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var sawAny = false;
        foreach (var entry in addresses)
        {
            if (string.IsNullOrWhiteSpace(entry) || entry != entry.Trim() || entry.Any(char.IsControl))
                throw new ArgumentException($"{paramName} contains an empty or malformed address entry.", paramName);

            if (entry.Equals("Any", StringComparison.OrdinalIgnoreCase))
            {
                sawAny = true;
                continue;
            }

            if (!TryNormalizeAddress(entry, allowNetmask: false, out var canonical))
                throw new ArgumentException($"{paramName} contains an invalid IP address or CIDR prefix '{entry}'.", paramName);
            normalized.Add(canonical);
        }

        if (sawAny)
        {
            if (normalized.Count > 0)
                throw new ArgumentException($"{paramName} cannot combine 'Any' with specific addresses.", paramName);
            return ["Any"];
        }

        return [.. normalized];
    }

    private static bool TryNormalizeAddress(string raw, bool allowNetmask, out string canonical)
    {
        canonical = string.Empty;
        if (string.IsNullOrWhiteSpace(raw) || raw.Contains('%') || raw.Any(char.IsWhiteSpace))
            return false;

        var slash = raw.IndexOf('/');
        if (slash < 0)
        {
            if (!TryParseStrictIp(raw, out var ip))
                return false;
            canonical = ip.ToString();
            return true;
        }

        var ipPart = raw[..slash];
        var prefixPart = raw[(slash + 1)..];
        if (prefixPart.Length == 0 || !TryParseStrictIp(ipPart, out var address))
            return false;

        var maxPrefix = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (int.TryParse(prefixPart, NumberStyles.None, CultureInfo.InvariantCulture, out var prefix))
        {
            if (prefix < 0 || prefix > maxPrefix || (prefixPart.Length > 1 && prefixPart[0] == '0'))
                return false;
            canonical = FormatCanonicalCidr(address, prefix, maxPrefix);
            return true;
        }

        if (allowNetmask && address.AddressFamily == AddressFamily.InterNetwork &&
            TryParseStrictIp(prefixPart, out var maskIp) &&
            maskIp.AddressFamily == AddressFamily.InterNetwork &&
            TryConvertIpv4MaskToPrefix(maskIp, out var maskPrefix))
        {
            canonical = FormatCanonicalCidr(address, maskPrefix, maxPrefix);
            return true;
        }

        return false;
    }

    private static string FormatCanonicalCidr(IPAddress address, int prefix, int maxPrefix)
    {
        if (prefix == maxPrefix)
            return address.ToString();

        var bytes = address.GetAddressBytes();
        var fullBytes = prefix / 8;
        var remainingBits = prefix % 8;
        if (fullBytes < bytes.Length)
        {
            if (remainingBits > 0)
            {
                bytes[fullBytes] &= (byte)(0xFF << (8 - remainingBits));
                fullBytes++;
            }
            for (var i = fullBytes; i < bytes.Length; i++)
                bytes[i] = 0;
        }
        return $"{new IPAddress(bytes)}/{prefix.ToString(CultureInfo.InvariantCulture)}";
    }

    private static bool TryParseStrictIp(string raw, out IPAddress address)
    {
        address = IPAddress.None;
        if (!IPAddress.TryParse(raw, out var parsed))
            return false;
        if (parsed.AddressFamily == AddressFamily.InterNetwork)
        {
            // Reject shorthand IPv4 notations like "10" or "10.1" that IPAddress.TryParse accepts.
            if (raw.Count(c => c == '.') != 3)
                return false;
        }
        else if (parsed.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (parsed.ScopeId != 0 || raw.Contains('%'))
                return false;
        }
        else
        {
            return false;
        }

        address = parsed;
        return true;
    }

    private static bool TryConvertIpv4MaskToPrefix(IPAddress mask, out int prefix)
    {
        var bytes = mask.GetAddressBytes();
        uint value = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        prefix = 0;
        var seenZero = false;
        for (var bit = 31; bit >= 0; bit--)
        {
            var isOne = (value & (1u << bit)) != 0;
            if (isOne)
            {
                if (seenZero)
                    return false;
                prefix++;
            }
            else
            {
                seenZero = true;
            }
        }
        return true;
    }

    private static string ValidateLocalWindowsPath(string path, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path, paramName);
        var normalized = path.Replace('/', '\\');
        if (normalized.Length < 4 || !char.IsAsciiLetter(normalized[0]) || normalized[1] != ':' || normalized[2] != '\\' ||
            normalized[3..].Split('\\').Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(character => char.IsControl(character) || "<>:\"|?*".Contains(character))))
            throw new ArgumentException($"{paramName} must be an absolute local Windows file path.", paramName);
        return normalized;
    }

    private static bool IsAnyList(string[] values) =>
        values.Length == 1 && values[0].Equals("Any", StringComparison.OrdinalIgnoreCase);

    private static readonly int[] ManagementPorts = [22, 3389, 5985, 5986];

    private static bool CoversManagementOrAllPorts(string[] ports)
    {
        if (IsAnyList(ports))
            return true;

        var intervals = new List<(int Start, int End)>(ports.Length);
        foreach (var entry in ports)
        {
            var dash = entry.IndexOf('-');
            if (dash < 0)
            {
                if (int.TryParse(entry, NumberStyles.None, CultureInfo.InvariantCulture, out var single))
                    intervals.Add((single, single));
            }
            else if (int.TryParse(entry.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out var start) &&
                int.TryParse(entry.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var end))
            {
                intervals.Add((start, end));
            }
        }

        if (intervals.Count == 0)
            return false;

        foreach (var (start, end) in intervals)
        {
            foreach (var port in ManagementPorts)
            {
                if (port >= start && port <= end)
                    return true;
            }
        }

        intervals.Sort(static (left, right) =>
        {
            var byStart = left.Start.CompareTo(right.Start);
            return byStart != 0 ? byStart : left.End.CompareTo(right.End);
        });

        var currentStart = intervals[0].Start;
        var currentEnd = intervals[0].End;
        for (var i = 1; i < intervals.Count; i++)
        {
            var next = intervals[i];
            if (next.Start <= currentEnd + 1)
            {
                if (next.End > currentEnd)
                    currentEnd = next.End;
            }
            else
            {
                if (currentStart == 1 && currentEnd == 65535)
                    return true;
                currentStart = next.Start;
                currentEnd = next.End;
            }
        }

        return currentStart == 1 && currentEnd == 65535;
    }

    private static bool IsUnconstrainedAddresses(string[] addresses) =>
        IsAnyList(addresses) ||
        addresses.Contains("0.0.0.0/0", StringComparer.OrdinalIgnoreCase) ||
        addresses.Contains("::/0", StringComparer.OrdinalIgnoreCase);

    private static ShellCommand Probe(FirewallRuleSpec spec)
    {
        var ruleName = Literal(spec.Name);
        return Script($$"""
            $ruleName = {{ruleName}}
            $rules = @()
            try {
                $rules = @(Get-NetFirewallRule -Name $ruleName -ErrorAction Stop)
            } catch {
                if ($_.CategoryInfo.Category -ne [System.Management.Automation.ErrorCategory]::ObjectNotFound) {
                    throw
                }
            }
            $rules = @($rules | Where-Object { $_.Name -eq $ruleName })
            if ($rules.Count -eq 0) {
                '{{AbsentToken}}'
            } elseif ($rules.Count -ne 1) {
                throw 'Expected at most one matching Windows firewall rule.'
            } else {
                $rule = $rules[0]
                $portFilter = @($rule | Get-NetFirewallPortFilter -ErrorAction Stop)
                $addressFilter = @($rule | Get-NetFirewallAddressFilter -ErrorAction Stop)
                $appFilter = @($rule | Get-NetFirewallApplicationFilter -ErrorAction Stop)
                if ($portFilter.Count -ne 1 -or $addressFilter.Count -ne 1 -or $appFilter.Count -ne 1) {
                    throw 'Expected exactly one port, address, and application filter for firewall rule.'
                }
                [ordered]@{
                    direction = [string]$rule.Direction
                    action = [string]$rule.Action
                    enabled = [string]$rule.Enabled
                    profile = [string]$rule.Profile
                    protocol = [string]$portFilter[0].Protocol
                    localPort = @($portFilter[0].LocalPort | ForEach-Object { [string]$_ })
                    remotePort = @($portFilter[0].RemotePort | ForEach-Object { [string]$_ })
                    remoteAddress = @($addressFilter[0].RemoteAddress | ForEach-Object { [string]$_ })
                    program = if ($null -eq $appFilter[0].Program) { 'Any' } else { [string]$appFilter[0].Program }
                    description = if ($null -eq $rule.Description) { '' } else { [string]$rule.Description }
                } | ConvertTo-Json -Compress
            }
            """);
    }

    private static ReconcilePlan<FirewallMutation> Decide(FirewallRuleSpec spec, CommandResult result)
    {
        var output = ReadOutput(result, "probe");
        if (output == AbsentToken)
        {
            return spec.Installed
                ? new ReconcilePlan<FirewallMutation>(true, FirewallMutation.Create, "Firewall rule is absent. Create rule.")
                : new ReconcilePlan<FirewallMutation>(false, FirewallMutation.None, "Firewall rule is absent.");
        }

        if (!spec.Installed)
        {
            // Still validate that the probe returned a valid JSON payload before deciding to remove.
            ParseProbeState(output);
            return new ReconcilePlan<FirewallMutation>(true, FirewallMutation.Remove, "Firewall rule is present. Remove rule.");
        }

        var current = ParseProbeState(output);
        var drifts = new List<string>();

        if (!string.Equals(current.Direction, FormatDirection(spec.Direction), StringComparison.OrdinalIgnoreCase))
            drifts.Add("direction");
        if (!string.Equals(current.Action, FormatAction(spec.Action), StringComparison.OrdinalIgnoreCase))
            drifts.Add("action");
        if (current.Enabled != spec.Enabled)
            drifts.Add("enabled");
        if (current.Profiles != spec.Profiles)
            drifts.Add("profiles");
        if (!string.Equals(current.Protocol, FormatProtocol(spec.Protocol), StringComparison.OrdinalIgnoreCase))
            drifts.Add("protocol");
        if (!SequenceSetEqual(current.LocalPorts, spec.LocalPorts, StringComparer.OrdinalIgnoreCase))
            drifts.Add("localPorts");
        if (!SequenceSetEqual(current.RemotePorts, spec.RemotePorts, StringComparer.OrdinalIgnoreCase))
            drifts.Add("remotePorts");
        if (!SequenceSetEqual(current.RemoteAddresses, spec.RemoteAddresses, StringComparer.OrdinalIgnoreCase))
            drifts.Add("remoteAddresses");
        if (!string.Equals(current.Program ?? "Any", spec.Program ?? "Any", StringComparison.OrdinalIgnoreCase))
            drifts.Add("program");
        if (spec.Description is not null && !string.Equals(current.Description, spec.Description, StringComparison.Ordinal))
            drifts.Add("description");

        if (drifts.Count == 0)
            return new ReconcilePlan<FirewallMutation>(false, FirewallMutation.None, "Firewall rule matches desired configuration.");

        return new ReconcilePlan<FirewallMutation>(
            true,
            FirewallMutation.Update,
            $"Firewall rule configuration differs ({string.Join(", ", drifts)}). Update rule.");
    }

    private sealed record ProbedRuleState(
        string Direction,
        string Action,
        bool Enabled,
        WindowsFirewallProfiles Profiles,
        string Protocol,
        string[] LocalPorts,
        string[] RemotePorts,
        string[] RemoteAddresses,
        string? Program,
        string Description);

    private static ProbedRuleState ParseProbeState(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Unexpected Windows firewall probe output.");

            var root = document.RootElement;
            var direction = ReadRequiredString(root, "direction");
            var action = ReadRequiredString(root, "action");
            var enabledText = ReadRequiredString(root, "enabled");
            var enabled = enabledText.Equals("True", StringComparison.OrdinalIgnoreCase) ? true
                : enabledText.Equals("False", StringComparison.OrdinalIgnoreCase) ? false
                : throw new InvalidOperationException("Unexpected Windows firewall enabled state.");
            var profiles = ParseProfiles(ReadRequiredString(root, "profile"));
            var protocol = ReadRequiredString(root, "protocol");
            var localPorts = NormalizeProbedPorts(ReadStringArray(root, "localPort"));
            var remotePorts = NormalizeProbedPorts(ReadStringArray(root, "remotePort"));
            var remoteAddresses = NormalizeProbedAddresses(ReadStringArray(root, "remoteAddress"));
            var rawProgram = ReadRequiredString(root, "program");
            var program = string.IsNullOrWhiteSpace(rawProgram) || rawProgram.Equals("Any", StringComparison.OrdinalIgnoreCase)
                ? null
                : rawProgram.Replace('/', '\\');
            var description = ReadRequiredString(root, "description");

            return new ProbedRuleState(
                direction, action, enabled, profiles, protocol,
                localPorts, remotePorts, remoteAddresses, program, description);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Unexpected Windows firewall probe output.", ex);
        }
    }

    private static string ReadRequiredString(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException($"Windows firewall probe output is missing '{property}'.");
        return value.GetString()!;
    }

    private static string[] ReadStringArray(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var value))
            throw new InvalidOperationException($"Windows firewall probe output is missing '{property}'.");

        if (value.ValueKind == JsonValueKind.String)
            return [value.GetString()!];

        if (value.ValueKind == JsonValueKind.Array)
        {
            var items = new List<string>();
            foreach (var element in value.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException($"Windows firewall probe output '{property}' contains a non-string element.");
                items.Add(element.GetString()!);
            }
            return [.. items];
        }

        throw new InvalidOperationException($"Windows firewall probe output '{property}' has an invalid type.");
    }

    private static WindowsFirewallProfiles ParseProfiles(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException("Windows firewall probe output has an empty profile.");

        WindowsFirewallProfiles result = 0;
        foreach (var token in raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Equals("Any", StringComparison.OrdinalIgnoreCase))
                result |= WindowsFirewallProfiles.Any;
            else if (token.Equals("Domain", StringComparison.OrdinalIgnoreCase))
                result |= WindowsFirewallProfiles.Domain;
            else if (token.Equals("Private", StringComparison.OrdinalIgnoreCase))
                result |= WindowsFirewallProfiles.Private;
            else if (token.Equals("Public", StringComparison.OrdinalIgnoreCase))
                result |= WindowsFirewallProfiles.Public;
            else
                return 0; // Unrecognized profile (e.g. NotApplicable) forces an update.
        }
        return result;
    }

    private static string[] NormalizeProbedPorts(string[] raw)
    {
        if (raw.Length == 0)
            return ["Any"];
        var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in raw)
        {
            var trimmed = item.Trim();
            if (trimmed.Length == 0 || trimmed.Equals("Any", StringComparison.OrdinalIgnoreCase))
                return ["Any"];
            set.Add(trimmed);
        }
        return [.. set];
    }

    private static string[] NormalizeProbedAddresses(string[] raw)
    {
        if (raw.Length == 0)
            return ["Any"];
        var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in raw)
        {
            var trimmed = item.Trim();
            if (trimmed.Length == 0 || trimmed.Equals("Any", StringComparison.OrdinalIgnoreCase))
                return ["Any"];
            set.Add(TryNormalizeAddress(trimmed, allowNetmask: true, out var canonical) ? canonical : trimmed);
        }
        return [.. set];
    }

    private static bool SequenceSetEqual(string[] left, string[] right, StringComparer comparer)
    {
        if (left.Length != right.Length)
            return false;
        var set = new HashSet<string>(left, comparer);
        return right.All(set.Contains);
    }

    private static ShellCommand Mutation(FirewallRuleSpec spec, FirewallMutation mutation)
    {
        var ruleName = Literal(spec.Name);
        return mutation switch
        {
            FirewallMutation.Create => CreateCommand(spec, ruleName),
            FirewallMutation.Update => UpdateCommand(spec, ruleName),
            FirewallMutation.Remove => RemoveCommand(spec, ruleName),
            _ => throw new InvalidOperationException("Unexpected Windows firewall mutation state.")
        };
    }

    private static ShellCommand CreateCommand(FirewallRuleSpec spec, string ruleName)
    {
        var args = new StringBuilder();
        args.Append(" -Name $ruleName -DisplayName $ruleName");
        args.Append(" -Direction ").Append(Literal(FormatDirection(spec.Direction)));
        args.Append(" -Action ").Append(Literal(FormatAction(spec.Action)));
        args.Append(" -Protocol ").Append(Literal(FormatProtocol(spec.Protocol)));
        args.Append(" -Profile ").Append(FormatProfileArray(spec.Profiles));
        args.Append(" -Enabled ").Append(spec.Enabled ? "'True'" : "'False'");
        if (spec.Protocol is WindowsFirewallProtocol.Tcp or WindowsFirewallProtocol.Udp)
        {
            args.Append(" -LocalPort ").Append(FormatStringArray(spec.LocalPorts));
            args.Append(" -RemotePort ").Append(FormatStringArray(spec.RemotePorts));
        }
        args.Append(" -RemoteAddress ").Append(FormatStringArray(spec.RemoteAddresses));
        if (spec.Program is not null)
            args.Append(" -Program ").Append(Literal(spec.Program));
        if (spec.Description is not null)
            args.Append(" -Description ").Append(Literal(spec.Description));

        return Script($$"""
            $ruleName = {{ruleName}}
            $null = New-NetFirewallRule{{args}} -ErrorAction Stop
            $verify = @(Get-NetFirewallRule -Name $ruleName -ErrorAction Stop | Where-Object { $_.Name -eq $ruleName })
            if ($verify.Count -ne 1) { throw 'Windows firewall rule verification failed after creation.' }
            'changed'
            """, spec.Timeout);
    }

    private static ShellCommand UpdateCommand(FirewallRuleSpec spec, string ruleName)
    {
        var args = new StringBuilder();
        args.Append(" -Name $ruleName");
        args.Append(" -Direction ").Append(Literal(FormatDirection(spec.Direction)));
        args.Append(" -Action ").Append(Literal(FormatAction(spec.Action)));
        args.Append(" -Profile ").Append(FormatProfileArray(spec.Profiles));
        args.Append(" -Enabled ").Append(spec.Enabled ? "'True'" : "'False'");
        if (spec.Protocol is WindowsFirewallProtocol.Tcp or WindowsFirewallProtocol.Udp)
        {
            args.Append(" -Protocol ").Append(Literal(FormatProtocol(spec.Protocol)));
            args.Append(" -LocalPort ").Append(FormatStringArray(spec.LocalPorts));
            args.Append(" -RemotePort ").Append(FormatStringArray(spec.RemotePorts));
        }
        else
        {
            args.Append(" -LocalPort 'Any' -RemotePort 'Any'");
            args.Append(" -Protocol ").Append(Literal(FormatProtocol(spec.Protocol)));
        }
        args.Append(" -RemoteAddress ").Append(FormatStringArray(spec.RemoteAddresses));
        args.Append(" -Program ").Append(spec.Program is not null ? Literal(spec.Program) : "'Any'");
        if (spec.Description is not null)
            args.Append(" -Description ").Append(Literal(spec.Description));

        return Script($$"""
            $ruleName = {{ruleName}}
            $null = Set-NetFirewallRule{{args}} -ErrorAction Stop
            $verify = @(Get-NetFirewallRule -Name $ruleName -ErrorAction Stop | Where-Object { $_.Name -eq $ruleName })
            if ($verify.Count -ne 1) { throw 'Windows firewall rule verification failed after update.' }
            'changed'
            """, spec.Timeout);
    }

    private static ShellCommand RemoveCommand(FirewallRuleSpec spec, string ruleName) => Script($$"""
        $ruleName = {{ruleName}}
        $null = Remove-NetFirewallRule -Name $ruleName -ErrorAction Stop
        $remaining = @()
        try {
            $remaining = @(Get-NetFirewallRule -Name $ruleName -ErrorAction Stop | Where-Object { $_.Name -eq $ruleName })
        } catch {
            if ($_.CategoryInfo.Category -ne [System.Management.Automation.ErrorCategory]::ObjectNotFound) {
                throw
            }
        }
        if ($remaining.Count -ne 0) { throw 'Windows firewall rule verification failed after removal.' }
        'changed'
        """, spec.Timeout);

    private static ChangeResult ParseMutation(CommandResult result) => ReadOutput(result, "mutation") switch
    {
        "changed" => new ChangeResult(true),
        "unchanged" => new ChangeResult(false),
        _ => throw new InvalidOperationException("Unexpected Windows firewall mutation output.")
    };

    private static string ReadOutput(CommandResult result, string phase)
    {
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.StandardError))
            throw new InvalidOperationException($"Windows firewall {phase} failed (exit code {result.ExitCode}).");
        return result.StandardOutput.EndsWith("\r\n", StringComparison.Ordinal) ? result.StandardOutput[..^2]
            : result.StandardOutput.EndsWith('\n') ? result.StandardOutput[..^1]
            : result.StandardOutput;
    }

    private static string FormatDirection(WindowsFirewallDirection direction) => direction switch
    {
        WindowsFirewallDirection.Inbound => "Inbound",
        WindowsFirewallDirection.Outbound => "Outbound",
        _ => throw new ArgumentOutOfRangeException(nameof(direction))
    };

    private static string FormatAction(WindowsFirewallAction action) => action switch
    {
        WindowsFirewallAction.Allow => "Allow",
        WindowsFirewallAction.Block => "Block",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private static string FormatProtocol(WindowsFirewallProtocol protocol) => protocol switch
    {
        WindowsFirewallProtocol.Any => "Any",
        WindowsFirewallProtocol.Tcp => "TCP",
        WindowsFirewallProtocol.Udp => "UDP",
        WindowsFirewallProtocol.IcmpV4 => "ICMPv4",
        WindowsFirewallProtocol.IcmpV6 => "ICMPv6",
        _ => throw new ArgumentOutOfRangeException(nameof(protocol))
    };

    private static string FormatProfileArray(WindowsFirewallProfiles profiles)
    {
        if (profiles == WindowsFirewallProfiles.Any)
            return "'Any'";
        var names = new List<string>(3);
        if (profiles.HasFlag(WindowsFirewallProfiles.Domain))
            names.Add("'Domain'");
        if (profiles.HasFlag(WindowsFirewallProfiles.Private))
            names.Add("'Private'");
        if (profiles.HasFlag(WindowsFirewallProfiles.Public))
            names.Add("'Public'");
        return names.Count == 1 ? names[0] : $"@({string.Join(", ", names)})";
    }

    private static string FormatStringArray(string[] values) =>
        values.Length == 1
            ? Literal(values[0])
            : $"@({string.Join(", ", values.Select(Literal))})";

    private static ShellCommand Script(string body, TimeSpan? timeout = null) => new($$"""
        & {
            $ErrorActionPreference = 'Stop'
            $WarningPreference = 'SilentlyContinue'
            $ProgressPreference = 'SilentlyContinue'
            $InformationPreference = 'SilentlyContinue'
            $VerbosePreference = 'SilentlyContinue'
            $DebugPreference = 'SilentlyContinue'
            $WhatIfPreference = $false
            $ConfirmPreference = 'None'
            {{body}}
            $global:LASTEXITCODE = 0
        }
        """, Timeout: timeout);

    // PowerShell recognizes typographic single quotes as delimiters, too.
    private static string Literal(string value)
    {
        var literal = new StringBuilder(value.Length + 2).Append('\'');
        foreach (var character in value)
        {
            if (character is '\'' or '\u2018' or '\u2019' or '\u201a' or '\u201b')
                literal.Append(character);
            literal.Append(character);
        }
        return literal.Append('\'').ToString();
    }
}
