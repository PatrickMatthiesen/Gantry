using System.Text.Json;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Transport.Shared;

internal static class WindowsOsCommands
{
    public static ShellCommand ElevationCheck { get; } = new("""
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        try {
            $principal = [Security.Principal.WindowsPrincipal]::new($identity)
            $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
        } finally { $identity.Dispose() }
        """);

    public static ShellCommand ReadServiceState(WindowsServiceSpec service)
    {
        ArgumentNullException.ThrowIfNull(service);
        return Isolated($$"""
            {{GetService(service.Name)}}
            $status = if ($null -eq $service) { 'Missing' } else { [string]$service.Status }
            @{ state = $status } | ConvertTo-Json -Compress
            """);
    }

    public static ShellCommand ChangeService(WindowsServiceSpec service, ServiceAction action)
    {
        ArgumentNullException.ThrowIfNull(service);
        var command = action switch
        {
            ServiceAction.Start => "Start-Service",
            ServiceAction.Stop => "Stop-Service",
            ServiceAction.Restart => "Restart-Service",
            ServiceAction.Reload => throw new NotSupportedException("Windows services do not support reload."),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        return Isolated($$"""
            {{GetService(service.Name)}}
            if ($null -eq $service) { throw 'The service was not found.' }
            {{command}} -InputObject $service
            """);
    }

    public static ShellCommand SetStartupType(WindowsServiceSpec service)
    {
        ArgumentNullException.ThrowIfNull(service);
        var startupType = service.StartupType switch
        {
            WindowsServiceStartupType.Automatic => "Automatic",
            WindowsServiceStartupType.AutomaticDelayed => "AutomaticDelayedStart",
            WindowsServiceStartupType.Manual => "Manual",
            WindowsServiceStartupType.Disabled => "Disabled",
            _ => throw new ArgumentOutOfRangeException(nameof(service))
        };
        return Isolated($$"""
            {{GetService(service.Name)}}
            if ($null -eq $service) { throw 'The service was not found.' }
            $startup = '{{startupType}}'
            $values = (Get-Command Set-Service).Parameters['StartupType'].ParameterType.GetEnumNames()
            if ($startup -eq 'AutomaticDelayedStart' -and $values -notcontains $startup) {
                sc.exe config $service.Name 'start=' 'delayed-auto'
                if ($LASTEXITCODE -ne 0) { throw 'Could not set delayed automatic startup.' }
            } else {
                Set-Service -InputObject $service -StartupType $startup
            }
            """);
    }

    public static ShellCommand CheckServiceSettings(WindowsServiceSpec service)
    {
        var mode = service.StartupType switch
        {
            WindowsServiceStartupType.Automatic or WindowsServiceStartupType.AutomaticDelayed => "Auto",
            WindowsServiceStartupType.Manual => "Manual",
            WindowsServiceStartupType.Disabled => "Disabled",
            _ => throw new ArgumentOutOfRangeException(nameof(service))
        };
        return Isolated($$"""
            {{GetService(service.Name)}}
            if ($null -eq $service) { throw 'The service was not found.' }
            $config = Get-CimInstance Win32_Service | Where-Object { $_.Name -ieq $service.Name }
            if ($null -eq $config) { throw 'The service configuration was not found.' }
            $key = 'SYSTEM\CurrentControlSet\Services\' + $service.Name
            $delayed = (Get-ItemProperty -LiteralPath ('HKLM:\' + $key)).DelayedAutoStart -eq 1
            $account = {{(service.Account is null ? "$null" : ShellProtocol.QuotePowerShell(service.Account))}}
            if ($null -ne $account -and $account -ine $config.StartName) {
                {{ValidateServiceAccount}}
                '0'
            }
            elseif ($config.StartMode -eq '{{mode}}' -and
                ('{{mode}}' -ne 'Auto' -or $delayed -eq ${{(service.StartupType == WindowsServiceStartupType.AutomaticDelayed ? "true" : "false")}})) { '1' }
            else { '2' }
            """);
    }

    public static ShellCommand SetServiceSettings(WindowsServiceSpec service)
    {
        var startup = SetStartupType(service);
        if (service.Account is null)
            return startup;
        var account = ShellProtocol.QuotePowerShell(service.Account);
        return new ShellCommand(Isolated($$"""
            {{GetService(service.Name)}}
            if ($null -eq $service) { throw 'The service was not found.' }
            $config = Get-CimInstance Win32_Service | Where-Object { $_.Name -ieq $service.Name }
            if ($null -eq $config) { throw 'The service configuration was not found.' }
            $account = {{account}}
            if ($account -ine $config.StartName) {
                {{ValidateServiceAccount}}
                & sc.exe config $service.Name 'obj=' $account
                if ($LASTEXITCODE -ne 0) { throw 'Could not set the service account.' }
            }
            """).Script + "\n" + startup.Script);
    }

    private const string ValidateServiceAccount = """
        if ($account -notmatch '\A(LocalSystem|NT AUTHORITY\\(LocalService|NetworkService)|NT SERVICE\\[^\\]+|[^\\]+\\[^\\]+\$)\z') {
            throw 'The service account requires credentials.'
        }
        """;

    public static ServiceState ParseServiceState(string json) => LinuxOsCommands.ParseServiceState(json);

    public static ShellCommand ReadFileAccess(string path)
    {
        var literal = QuotePath(path);
        return Isolated($$"""
            $acl = Get-Acl -LiteralPath {{literal}}
            $rules = @($acl.Access | ForEach-Object {
                @{
                    identity = $_.IdentityReference.Value
                    rights = [int]$_.FileSystemRights
                    type = [string]$_.AccessControlType
                    inherited = $_.IsInherited
                }
            })
            @{ owner = $acl.Owner; rules = $rules } | ConvertTo-Json -Compress -Depth 4
            """);
    }

    /// <summary>Sets explicit allow rules for the listed identities. Other rules are retained.</summary>
    public static ShellCommand SetFileAccess(string path, NtfsFileAccess access)
    {
        ArgumentNullException.ThrowIfNull(access);
        var literal = QuotePath(path);
        Dictionary<string, List<string>> grants = new(StringComparer.OrdinalIgnoreCase);
        AddRights(access.Read, "Read");
        AddRights(access.Write, "Write");
        AddRights(access.FullControl, "FullControl");

        var setRules = string.Join('\n', grants.Select(grant => $$"""
            $rule = [Security.AccessControl.FileSystemAccessRule]::new(
                {{ShellProtocol.QuotePowerShell(grant.Key)}}, [Security.AccessControl.FileSystemRights]{{ShellProtocol.QuotePowerShell(string.Join(", ", grant.Value))}}, 'Allow')
            $acl.SetAccessRule($rule)
            """));
        return Isolated($$"""
            $acl = Get-Acl -LiteralPath {{literal}}
            {{setRules}}
            Set-Acl -LiteralPath {{literal}} -AclObject $acl
            """);

        void AddRights(IEnumerable<string> identities, string right)
        {
            foreach (var identity in identities)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(identity);
                if (!grants.TryGetValue(identity, out var rights))
                    grants.Add(identity, rights = []);
                if (!rights.Contains(right))
                    rights.Add(right);
            }
        }
    }

    public static NtfsAclState ParseFileAccess(string json)
    {
        using var document = JsonDocument.Parse(json);
        var acl = document.RootElement;
        var owner = acl.GetProperty("owner").GetString() ?? throw new JsonException("The ACL owner is missing.");
        var rules = acl.GetProperty("rules").EnumerateArray().Select(rule => new NtfsAclRule(
            rule.GetProperty("identity").GetString() ?? throw new JsonException("The ACL identity is missing."),
            rule.GetProperty("rights").GetInt32(),
            rule.GetProperty("type").GetString() switch
            {
                "Allow" => "Allow",
                "Deny" => "Deny",
                _ => throw new JsonException("The ACL rule type is invalid.")
            },
            rule.GetProperty("inherited").GetBoolean())).ToArray();
        return new NtfsAclState(owner, rules);
    }

    private static string GetService(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return $"$service = Get-Service -ErrorAction Stop | Where-Object {{ $_.Name -ieq {ShellProtocol.QuotePowerShell(name)} }}";
    }

    private static string QuotePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return ShellProtocol.QuotePowerShell(path);
    }

    private static ShellCommand Isolated(string script) => new($"& {{ $ErrorActionPreference = 'Stop';\n{script}\n}}");
}

internal sealed record NtfsAclState(string Owner, IReadOnlyList<NtfsAclRule> Rules);

internal sealed record NtfsAclRule(string Identity, int Rights, string Type, bool Inherited);
