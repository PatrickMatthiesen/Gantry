using System.Text.RegularExpressions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using static Gantry.Modules.Windows.WindowsResourceScript;

namespace Gantry.Modules.Windows;

/// <summary>Desired state and optionally managed attributes of a local Windows user.</summary>
/// <remarks>New users are created without a password and disabled; setting <see cref="Enabled"/> to true
/// is refused on creation and requires an existing account with a configured required password
/// (<c>PasswordLastSet</c> set and <c>PasswordRequired</c> true).
/// Omitted attributes on existing users are preserved. Manage passwords separately.</remarks>
public sealed record WindowsLocalUser(string Name, WindowsResourceState State = WindowsResourceState.Present)
{
    public string? Description { get; init; }
    public string? FullName { get; init; }
    public bool? Enabled { get; init; }
    public bool? PasswordNeverExpires { get; init; }
}

public static partial class WindowsAccountExtensions
{
    /// <summary>Ensures a local Windows user has the specified attributes or is absent.</summary>
    /// <remarks>Requires the LocalAccounts module and administrative access. Use a 64-bit PowerShell
    /// process on 64-bit Windows. Removing the account preserves the profile directory.</remarks>
    public static ValueRef<ChangeResult> EnsureWindowsLocalUser(this StepBuilder s, WindowsLocalUser user, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(user);
        ValidateAccountName(user.Name, 20, nameof(user));
        ValidateField(user.Description, 48, nameof(user.Description));
        ValidateField(user.FullName, 256, nameof(user.FullName));
        ValidateState(user.State);

        var setup = $$"""
            Import-Module Microsoft.PowerShell.LocalAccounts
            $name = {{Literal(user.Name)}}
            function Get-User { Get-LocalUser | Where-Object { $_.Name -ieq $name } }
            """;
        var label = name ?? $"Ensure local Windows user {user.Name} {user.State}";
        var details = new Dictionary<string, string>
        {
            ["user"] = user.Name,
            ["state"] = user.State.ToString().ToLowerInvariant()
        };
        if (user.State == WindowsResourceState.Absent)
        {
            if (user.Description is not null || user.FullName is not null || user.Enabled is not null ||
                user.PasswordNeverExpires is not null)
                throw new ArgumentException("Local user attributes require Present state.", nameof(user));
            return WindowsResourceScript.Reconcile(s, "win-local-user", label, details,
                setup + "\nfunction Test-State { return ($null -eq (Get-User)) }",
                "$current = Get-User\nif ($null -ne $current) { Remove-LocalUser -SID $current.SID }",
                probeScope: LiveStateProbe);
        }

        var fields = "";
        var conditions = "";
        if (user.Description is { } description)
        {
            fields += $"\n$attributes.Description = {Literal(description)}";
            conditions += "\nif (-not [string]::Equals([string]$current.Description, $attributes.Description, [StringComparison]::Ordinal)) { return $false }";
        }
        if (user.FullName is { } fullName)
        {
            fields += $"\n$attributes.FullName = {Literal(fullName)}";
            conditions += "\nif (-not [string]::Equals([string]$current.FullName, $attributes.FullName, [StringComparison]::Ordinal)) { return $false }";
        }
        if (user.PasswordNeverExpires is { } neverExpires)
        {
            fields += $"\n$attributes.PasswordNeverExpires = {Boolean(neverExpires)}";
            conditions += """

                $entry = [ADSI]("WinNT://$env:COMPUTERNAME/$name,user")
                try { $neverExpires = ([int]$entry.Properties['UserFlags'].Value -band 0x10000) -ne 0 }
                finally { $entry.Dispose() }
                if ($neverExpires -ne $attributes.PasswordNeverExpires) { return $false }
                """;
        }
        if (user.Enabled is { } enabled)
        {
            details["enabled"] = enabled ? "true" : "false";
            conditions += $"\nif ($current.Enabled -ne {Boolean(enabled)}) {{ return $false }}";
        }
        setup += "\n" + $$"""
            $attributes = @{}
            {{fields}}
            function Test-State {
                $current = Get-User
                if ($null -eq $current) { return $false }
                {{conditions}}
                return $true
            }
            """;
        var changeEnabled = user.Enabled switch
        {
            true => "if (-not $current.Enabled) { Enable-LocalUser -SID $current.SID }",
            false => "if ($current.Enabled) { Disable-LocalUser -SID $current.SID }",
            null => ""
        };
        var enableGuard = user.Enabled == true
            ? "if (-not $current.Enabled -and ($null -eq $current.PasswordLastSet -or -not $current.PasswordRequired)) { throw 'Cannot enable a local user without a configured required password. Configure a password separately before enabling the account.' }"
            : "";
        return WindowsResourceScript.Reconcile(s, "win-local-user", label, details, setup, $$"""
            $current = Get-User
            if ($null -eq $current) {
                {{(user.Enabled == true ? "throw 'Cannot enable a newly created local user without a password. Set Enabled to false or null on creation, configure a password separately, and then enable the account.'" : """
                $creation = $attributes.Clone()
                $creation.Remove('PasswordNeverExpires')
                $current = New-LocalUser -Name $name -NoPassword -Disabled @creation
                if ($attributes.ContainsKey('PasswordNeverExpires')) {
                    Set-LocalUser -SID $current.SID -PasswordNeverExpires $attributes.PasswordNeverExpires
                }
                """)}}
            } else {
                {{enableGuard}}
                if ($attributes.Count -gt 0) {
                    Set-LocalUser -SID $current.SID @attributes
                }
            }
            {{changeEnabled}}
            """, probeScope: LiveStateProbe);
    }

    /// <summary>Ensures a resolvable local or domain principal is a member of a local Windows group or is absent from it.</summary>
    /// <remarks>Requires the LocalAccounts module and administrative access. Use a 64-bit PowerShell process
    /// on 64-bit Windows. Qualify local members with a machine name or .\ to distinguish them from domain accounts.</remarks>
    public static ValueRef<ChangeResult> EnsureWindowsLocalGroupMember(this StepBuilder s, string group, string member,
        WindowsResourceState state = WindowsResourceState.Present, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(s);
        ValidateAccountName(group, 256, nameof(group));
        ValidatePrincipal(member, nameof(member));
        ValidateState(state);

        var setup = $$"""
            Import-Module Microsoft.PowerShell.LocalAccounts
            $groupName = {{Literal(group)}}
            $group = Get-LocalGroup | Where-Object { $_.Name -ieq $groupName }
            if ($null -eq $group) { throw 'Local group does not exist.' }
            {{ResolveSid(member)}}
            function Test-State {
                $adsi = [ADSI]("WinNT://./$($group.Name),group")
                try {
                    $contains = $false
                    foreach ($entry in @($adsi.psbase.Invoke('Members'))) {
                        $rawSid = $entry.GetType().InvokeMember('ObjectSid', 'GetProperty', $null, $entry, $null)
                        $memberSid = [Security.Principal.SecurityIdentifier]::new([byte[]]$rawSid, 0)
                        if ($memberSid -eq $sid) {
                            $contains = $true
                            break
                        }
                    }
                    return ($contains -eq {{Boolean(state == WindowsResourceState.Present)}})
                } finally {
                    $adsi.Dispose()
                }
            }
            """;
        var command = state == WindowsResourceState.Present ? "Add-LocalGroupMember" : "Remove-LocalGroupMember";
        return WindowsResourceScript.Reconcile(s, "win-local-group-member",
            name ?? $"Ensure local Windows group {group} member {member} {state}",
            new Dictionary<string, string>
            {
                ["group"] = group,
                ["member"] = member,
                ["state"] = state.ToString().ToLowerInvariant()
            }, setup, $"{command} -SID $group.SID -Member $sid -Confirm:$false",
            probeScope: LiveStateProbe);
    }

    /// <summary>Ensures a resolvable principal is assigned or removed from a local Windows user right.</summary>
    /// <remarks>Requires administrative access and secedit. Preserves other assignments to the same right.
    /// Domain Group Policy can override local assignments.</remarks>
    public static ValueRef<ChangeResult> EnsureWindowsUserRight(this StepBuilder s, string right, string principal,
        WindowsResourceState state = WindowsResourceState.Present, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentException.ThrowIfNullOrWhiteSpace(right);
        if (!RightName().IsMatch(right))
            throw new ArgumentException("Expected a user right name that starts with Se and contains only ASCII letters and digits.", nameof(right));
        ValidatePrincipal(principal, nameof(principal));
        ValidateState(state);
        var present = state == WindowsResourceState.Present;
        var setup = $$"""
            $temp = $null
            {{ResolveSid(principal)}}
            $assignment = '*' + $sid.Value
            $right = {{Literal(right)}}
            $secedit = Join-Path $env:SystemRoot 'System32\secedit.exe'
            $temp = Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
            [void][IO.Directory]::CreateDirectory($temp)
            $export = Join-Path $temp 'export.inf'
            $log = Join-Path $temp 'secedit.log'
            function Get-Assignments {
                if ([IO.File]::Exists($export)) { [IO.File]::Delete($export) }
                & $secedit /export /cfg $export /areas USER_RIGHTS /log $log /quiet | Out-Null
                if ($LASTEXITCODE -ne 0) { throw "secedit export failed ($LASTEXITCODE)." }
                $section = ''
                foreach ($line in [IO.File]::ReadAllLines($export)) {
                    if ($line -match '^\s*\[([^\]]+)\]\s*$') { $section = $Matches[1] }
                    if ($section -eq 'Privilege Rights' -and $line -match ('^\s*' + $right + '\s*=(.*)$')) {
                        $Matches[1].Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ }
                        return
                    }
                }
            }
            function Test-Assignment($entry) {
                if ($entry.StartsWith('*')) { return ($entry -ieq $assignment) }
                if ($entry -ieq $sid.Value) { return $true }
                if ($entry -match '^S-\d-') { return $false }
                try {
                    $identity = [Security.Principal.NTAccount]::new($entry)
                    return ($identity.Translate([Security.Principal.SecurityIdentifier]) -eq $sid)
                } catch [Security.Principal.IdentityNotMappedException] { return $false }
            }
            function Test-State {
                $contains = @(Get-Assignments | Where-Object { Test-Assignment $_ }).Count -gt 0
                return ($contains -eq {{Boolean(present)}})
            }
            """;
        var update = present ? """
            if (@($entries | Where-Object { Test-Assignment $_ }).Count -eq 0) { $entries += $assignment }
            """ : "$entries = @($entries | Where-Object { -not (Test-Assignment $_) })";
        return WindowsResourceScript.Reconcile(s, "win-user-right",
            name ?? $"Ensure Windows user right {right} for {principal} {state}",
            new Dictionary<string, string>
            {
                ["right"] = right,
                ["principal"] = principal,
                ["state"] = present ? "present" : "absent"
            }, setup, $$"""
            $entries = @(Get-Assignments)
            {{update}}
            $policy = Join-Path $temp 'policy.inf'
            $database = Join-Path $temp 'policy.sdb'
            $lines = @('[Unicode]', 'Unicode=yes', '[Version]', 'signature="$CHICAGO$"',
                'Revision=1', '[Privilege Rights]', ($right + ' = ' + ($entries -join ',')))
            [IO.File]::WriteAllLines($policy, [string[]]$lines, [Text.Encoding]::Unicode)
            & $secedit /configure /db $database /cfg $policy /overwrite /areas USER_RIGHTS /log $log /quiet | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "secedit configure failed ($LASTEXITCODE)." }
            """, "if ($temp -and [IO.Directory]::Exists($temp)) { [IO.Directory]::Delete($temp, $true) }",
            probeScope: LiveStateProbe);
    }

    private static string ResolveSid(string principal) => $$"""
        $principal = {{Literal(principal)}}
        if ($principal.StartsWith('.\')) { $principal = $env:COMPUTERNAME + $principal.Substring(1) }
        $account = [Security.Principal.NTAccount]::new($principal)
        $sid = $account.Translate([Security.Principal.SecurityIdentifier])
        """;

    private static void ValidatePrincipal(string principal, string parameter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(principal, parameter);
        var segments = principal.Split('\\');
        if (segments.Length > 2 || principal.IndexOfAny([',', ';', '=', '*', '?', '[', ']']) >= 0)
            throw new ArgumentException("Expected one exact local or domain principal.", parameter);
        if (segments.Length == 2 && segments[0] != ".")
            ValidateAccountName(segments[0], 256, parameter);
        ValidateAccountName(segments[^1], 256, parameter);
    }

    private static void ValidateAccountName(string value, int limit, string parameter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameter);
        if (value.Length > limit || value != value.Trim() || value.All(character => character == '.') ||
            value.Any(char.IsControl) || value.IndexOfAny(['"', '/', '\\', '[', ']', ':', ';', '|', '=', ',', '+', '*', '?', '<', '>', '@']) >= 0)
            throw new ArgumentException("Expected one exact Windows account name.", parameter);
    }

    private static void ValidateField(string? value, int limit, string parameter)
    {
        if (value is not null && (value.Length > limit || value.Any(char.IsControl)))
            throw new ArgumentException($"Expected at most {limit} characters without control characters.", parameter);
    }

    private static string Boolean(bool value) => value ? "$true" : "$false";

    [GeneratedRegex(@"\ASe[A-Za-z0-9]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex RightName();
}
