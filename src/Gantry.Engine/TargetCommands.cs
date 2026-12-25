using System.Globalization;
using System.Text.Json;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Transport.Shared;

namespace Gantry.Engine;

internal static class TargetCommands
{
    public const string OperationKey = "GANTRY_ENGINE_OPERATION";
    public const string PathKey = "GANTRY_ENGINE_PATH";
    public const string NameKey = "GANTRY_ENGINE_SERVICE";
    public const string ArgumentKey = "GANTRY_ENGINE_ARGUMENT";
    public const string GroupKey = "GANTRY_ENGINE_GROUP";
    public const string DigestKey = "GANTRY_ENGINE_SHA256";
    public const string DestinationKey = "GANTRY_ENGINE_DESTINATION";
    public const string BackupKey = "GANTRY_ENGINE_BACKUP";
    public const string FormatKey = "GANTRY_ENGINE_FORMAT";
    public const string ArtifactReceipt = ".gantry-artifact-sha256";

    public static ShellCommand ReadService(ServiceSpec service) =>
        TagService(service switch
        {
            SystemdServiceSpec linux => LinuxOsCommands.ReadServiceState(linux),
            WindowsServiceSpec windows => WindowsOsCommands.ReadServiceState(windows),
            _ => throw new ArgumentException("Unsupported service specification.", nameof(service))
        }, "service-read", service.Name);

    public static ShellCommand ChangeService(ServiceSpec service, ServiceAction action) =>
        TagService(service switch
        {
            SystemdServiceSpec linux => LinuxOsCommands.ChangeService(linux, action),
            WindowsServiceSpec windows => WindowsOsCommands.ChangeService(windows, action),
            _ => throw new ArgumentException("Unsupported service specification.", nameof(service))
        }, "service-change", service.Name, action.ToString());

    public static ShellCommand CheckServiceSettings(ServiceSpec service) => ServiceSettings(service, apply: false);

    public static ShellCommand SetServiceSettings(ServiceSpec service) => ServiceSettings(service, apply: true);

    private static ShellCommand ServiceSettings(ServiceSpec service, bool apply)
    {
        var command = service switch
        {
            SystemdServiceSpec linux => apply ? LinuxOsCommands.SetServiceSettings(linux) : LinuxOsCommands.CheckServiceSettings(linux),
            WindowsServiceSpec windows => apply ? WindowsOsCommands.SetServiceSettings(windows) : WindowsOsCommands.CheckServiceSettings(windows),
            _ => throw new ArgumentException("Unsupported service specification.", nameof(service))
        };
        return TagService(command, apply ? "service-settings-set" : "service-settings-check", service.Name,
            JsonSerializer.Serialize(service, service.GetType()));
    }

    private static ShellCommand TagService(ShellCommand command, string operation, string name, string argument = "") =>
        command with
        {
            Environment = new Dictionary<string, string>
            {
                [OperationKey] = operation,
                [NameKey] = name,
                [ArgumentKey] = argument
            }
        };

    public static ShellCommand PosixIdentity(string path) =>
        Command("posix-read", """stat --printf='%U\n%G\n%u\n%g\n' -- "$GANTRY_ENGINE_PATH" """,
            [(PathKey, path)]);

    public static bool PosixIdentityMatches(string[] lines, PosixFileAccess access) =>
        lines.Length == 4 && Matches(access.Owner, lines[0], lines[2]) &&
        Matches(access.Group, lines[1], lines[3]);

    private static bool Matches(string? desired, string name, string id) =>
        desired is null || (TryPosixId(desired, out var desiredId)
            ? TryPosixId(id, out var actualId) && desiredId == actualId
            : string.Equals(desired, name, StringComparison.Ordinal));

    internal static bool TryPosixId(string identity, out uint id) =>
        uint.TryParse(identity.StartsWith('+') ? identity.AsSpan(1) : identity.AsSpan(),
            NumberStyles.None, CultureInfo.InvariantCulture, out id);

    private static string PosixIdentityArgument(string? identity) =>
        identity is null ? "" : TryPosixId(identity, out var id)
            ? "+" + id.ToString(CultureInfo.InvariantCulture)
            : identity;

    public static ShellCommand SetPosixIdentity(string path, PosixFileAccess access) =>
        Command("posix-set", """
            (
                if [ -n "$GANTRY_ENGINE_ARGUMENT" ]; then
                    chown -- "$GANTRY_ENGINE_ARGUMENT" "$GANTRY_ENGINE_PATH" || exit $?
                fi
                if [ -n "$GANTRY_ENGINE_GROUP" ]; then
                    chgrp -- "$GANTRY_ENGINE_GROUP" "$GANTRY_ENGINE_PATH" || exit $?
                fi
            )
            """, [(PathKey, path), (ArgumentKey, PosixIdentityArgument(access.Owner)),
                (GroupKey, PosixIdentityArgument(access.Group))]);

    private const string DesiredNtfs = """
        $desired = @{}
        # Windows PowerShell 5.1 emits a JSON array as one pipeline object.
        # Enumerate the assigned result directly on both PowerShell editions.
        $grants = ConvertFrom-Json -InputObject $env:GANTRY_ENGINE_ARGUMENT
        foreach ($grant in $grants) {
            $account = [Security.Principal.NTAccount]::new([string]$grant.Identity)
            $sid = $account.Translate([Security.Principal.SecurityIdentifier])
            $rights = [Enum]::Parse([Security.AccessControl.FileSystemRights], [string]$grant.Rights)
            $rule = [Security.AccessControl.FileSystemAccessRule]::new($sid, $rights, 'Allow')
            $desired[$sid.Value] = $rule
        }
        $acl = Get-Acl -LiteralPath $env:GANTRY_ENGINE_PATH
        """;

    public static ShellCommand SetNtfs(string path, NtfsFileAccess access) =>
        Ntfs("ntfs-set", path, access, access.Mode == NtfsAccessMode.Grant ? """
        foreach ($rule in $desired.Values) { $acl.AddAccessRule($rule) }
        Set-Acl -LiteralPath $env:GANTRY_ENGINE_PATH -AclObject $acl
        """ : """
        $acl.SetAccessRuleProtection($true, $false)
        foreach ($rule in @($acl.Access)) { $acl.RemoveAccessRuleSpecific($rule) }
        foreach ($rule in $desired.Values) { $acl.AddAccessRule($rule) }
        Set-Acl -LiteralPath $env:GANTRY_ENGINE_PATH -AclObject $acl
        """);

    public static ShellCommand CheckNtfs(string path, NtfsFileAccess access) =>
        Ntfs("ntfs-read", path, access, access.Mode == NtfsAccessMode.Grant ? """
        $rules = @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]))
        $matches = $true
        foreach ($entry in $desired.GetEnumerator()) {
            $effective = 0
            foreach ($rule in $rules) {
                if ($rule.IdentityReference.Value -eq $entry.Key -and
                    $rule.AccessControlType -eq 'Allow' -and
                    (([int]$rule.PropagationFlags -band [int][Security.AccessControl.PropagationFlags]::InheritOnly) -eq 0)) {
                    $effective = $effective -bor [int]$rule.FileSystemRights
                }
            }
            $required = [int]$entry.Value.FileSystemRights
            if (($effective -band $required) -ne $required) { $matches = $false }
        }
        if ($matches) { '1' } else { '0' }
        """ : """
        $rules = @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]))
        $matches = $acl.AreAccessRulesProtected -and $rules.Count -eq $desired.Count
        foreach ($rule in $rules) {
            $expected = $desired[$rule.IdentityReference.Value]
            if ($null -eq $expected -or $rule.AccessControlType -ne 'Allow' -or
                $rule.FileSystemRights -ne $expected.FileSystemRights -or
                $rule.InheritanceFlags -ne 'None' -or $rule.PropagationFlags -ne 'None') { $matches = $false }
        }
        if ($matches) { '1' } else { '0' }
        """);

    private static ShellCommand Ntfs(string verb, string path, NtfsFileAccess access, string script)
    {
        var grants = new SortedDictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        Add(access.Read, "Read");
        Add(access.Write, "Write");
        Add(access.FullControl, "FullControl");
        var serialized = JsonSerializer.Serialize(grants.Select(grant => new
        {
            Identity = grant.Key.ToUpperInvariant(),
            Rights = string.Join(", ", grant.Value)
        }));
        // The SSH transport accepts SFTP-style drive paths, but PowerShell ACL
        // cmdlets require the corresponding native Windows path.
        path = path.Replace('/', '\\');
        if (path.Length >= 4 && path[0] == '\\' && char.IsAsciiLetter(path[1]) && path[2] == ':' && path[3] == '\\')
            path = path[1..];
        var mode = access.Mode == NtfsAccessMode.Grant ? "grant" : "exact";
        return Command(verb, PowerShell(DesiredNtfs + "\n" + script),
            [(PathKey, path), (ArgumentKey, serialized), (FormatKey, mode)]);

        void Add(IEnumerable<string> identities, string rights)
        {
            foreach (var identity in identities.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(identity);
                if (!grants.TryGetValue(identity, out var previous))
                    grants.Add(identity, previous = []);
                if (rights == "FullControl")
                    previous.Clear();
                previous.Add(rights);
            }
        }
    }

    public static ShellCommand ReadDigest(TargetOs os, string path) => Command("digest", os == TargetOs.Linux ? """
        (
            if [ -f "$GANTRY_ENGINE_PATH" ]; then
                digest=$(sha256sum < "$GANTRY_ENGINE_PATH") || exit $?
                printf '%s\n' "${digest%% *}"
            fi
        )
        """ : PowerShell("""
        if ([IO.File]::Exists($env:GANTRY_ENGINE_PATH)) {
            (Get-FileHash -LiteralPath $env:GANTRY_ENGINE_PATH -Algorithm SHA256).Hash
        }
        """), [(PathKey, path)]);

    public static ShellCommand Download(TargetOs os, Uri source, string path) => Command("download", os == TargetOs.Linux ? """
        curl --fail --silent --show-error --location --proto '=http,https' --proto-redir '=http,https' --output "$GANTRY_ENGINE_PATH" -- "$GANTRY_ENGINE_ARGUMENT"
        """ : PowerShell("""
        Invoke-WebRequest -UseBasicParsing -Uri $env:GANTRY_ENGINE_ARGUMENT -OutFile $env:GANTRY_ENGINE_PATH | Out-Null
        """), [(PathKey, path), (ArgumentKey, source.AbsoluteUri)], TimeSpan.FromMinutes(5));

    public static ShellCommand Extract(TargetOs os, ArtifactSpec artifact, string archive, string directory)
    {
        var zip = artifact.Source.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        return Command("extract", os == TargetOs.Linux ? """
            (
                mkdir -- "$GANTRY_ENGINE_DESTINATION" || exit $?
                if [ "$GANTRY_ENGINE_FORMAT" = zip ]; then
                    unzip -oq "$GANTRY_ENGINE_PATH" -d "$GANTRY_ENGINE_DESTINATION" || exit $?
                else
                    tar --extract --file "$GANTRY_ENGINE_PATH" --directory "$GANTRY_ENGINE_DESTINATION" || exit $?
                fi
                receipt="$GANTRY_ENGINE_DESTINATION/.gantry-artifact-sha256"
                rm -f -- "$receipt" || exit $?
                printf '%s\n' "$GANTRY_ENGINE_SHA256" > "$receipt"
            )
            """ : PowerShell("""
            [IO.Directory]::CreateDirectory($env:GANTRY_ENGINE_DESTINATION) | Out-Null
            if ($env:GANTRY_ENGINE_FORMAT -eq 'zip') {
                [IO.Compression.ZipFile]::ExtractToDirectory($env:GANTRY_ENGINE_PATH, $env:GANTRY_ENGINE_DESTINATION)
            } else {
                & tar.exe -xf $env:GANTRY_ENGINE_PATH -C $env:GANTRY_ENGINE_DESTINATION
                if ($LASTEXITCODE -ne 0) { throw 'Could not extract the archive.' }
            }
            $receipt = Join-Path $env:GANTRY_ENGINE_DESTINATION '.gantry-artifact-sha256'
            [IO.File]::Delete($receipt)
            [IO.File]::WriteAllText($receipt, $env:GANTRY_ENGINE_SHA256)
            """), [(PathKey, archive), (DestinationKey, directory), (DigestKey, artifact.Sha256),
                (FormatKey, zip ? "zip" : "tar")], TimeSpan.FromMinutes(5));
    }

    public static ShellCommand PublishDirectory(TargetOs os, string stage, string destination, string backup) =>
        Command("publish-directory", os == TargetOs.Linux ? """
        (
            saved=no
            if [ -e "$GANTRY_ENGINE_DESTINATION" ] || [ -L "$GANTRY_ENGINE_DESTINATION" ]; then
                test -d "$GANTRY_ENGINE_DESTINATION" && test ! -L "$GANTRY_ENGINE_DESTINATION" || exit 1
                cp -an -- "$GANTRY_ENGINE_DESTINATION/." "$GANTRY_ENGINE_PATH/" || exit $?
                mv -T -- "$GANTRY_ENGINE_DESTINATION" "$GANTRY_ENGINE_BACKUP" || exit $?
                saved=yes
            fi
            if ! mv -T -- "$GANTRY_ENGINE_PATH" "$GANTRY_ENGINE_DESTINATION"; then
                if [ "$saved" = yes ]; then mv -T -- "$GANTRY_ENGINE_BACKUP" "$GANTRY_ENGINE_DESTINATION"; fi
                exit 1
            fi
            if [ "$saved" = yes ]; then rm -rf -- "$GANTRY_ENGINE_BACKUP"; fi
        )
        """ : PowerShell("""
        $saved = [IO.Directory]::Exists($env:GANTRY_ENGINE_DESTINATION)
        if ($saved) {
            $item = Get-Item -LiteralPath $env:GANTRY_ENGINE_DESTINATION -Force
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Refusing to replace a link.' }
            & robocopy.exe $env:GANTRY_ENGINE_DESTINATION $env:GANTRY_ENGINE_PATH /E /XC /XN /XO /SL /SJ /R:0 /W:0 | Out-Null
            if ($LASTEXITCODE -ge 8) { throw 'Could not preserve files outside the archive.' }
            $global:LASTEXITCODE = 0
            [IO.Directory]::Move($env:GANTRY_ENGINE_DESTINATION, $env:GANTRY_ENGINE_BACKUP)
        }
        try { [IO.Directory]::Move($env:GANTRY_ENGINE_PATH, $env:GANTRY_ENGINE_DESTINATION) }
        catch {
            if ($saved) { [IO.Directory]::Move($env:GANTRY_ENGINE_BACKUP, $env:GANTRY_ENGINE_DESTINATION) }
            throw
        }
        if ($saved) { Remove-Item -LiteralPath $env:GANTRY_ENGINE_BACKUP -Recurse -Force }
        """), [(PathKey, stage), (DestinationKey, destination), (BackupKey, backup)], TimeSpan.FromMinutes(5));

    public static ShellCommand WindowsSecretTempDirectory() => Command("windows-secret-temp", PowerShell("""
        $localAppData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
        $candidate = if (-not [string]::IsNullOrWhiteSpace($localAppData)) { Join-Path $localAppData 'Temp' } else { [IO.Path]::GetTempPath() }
        $full = [IO.Path]::GetFullPath($candidate).TrimEnd('\')
        $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($full))
        if ($drive.DriveType -ne [IO.DriveType]::Fixed) { throw 'Secret staging parent must be on a fixed local drive.' }
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        try {
            $trustedSids = @(
                $identity.User.Value,
                'S-1-5-18',
                'S-1-5-32-544',
                'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'
            )
            $rootReplaceRights = [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor
                [Security.AccessControl.FileSystemRights]::Delete -bor
                [Security.AccessControl.FileSystemRights]::ChangePermissions -bor
                [Security.AccessControl.FileSystemRights]::TakeOwnership
            $mutateRights = $rootReplaceRights -bor
                [Security.AccessControl.FileSystemRights]::CreateFiles -bor
                [Security.AccessControl.FileSystemRights]::AppendData -bor
                [Security.AccessControl.FileSystemRights]::WriteExtendedAttributes -bor
                [Security.AccessControl.FileSystemRights]::WriteAttributes
            function Assert-TrustedDirectory([IO.DirectoryInfo] $directory) {
                if (($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                    throw 'Secret staging parent must not traverse a reparse point.'
                }
                $acl = Get-Acl -LiteralPath $directory.FullName
                $ownerSid = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
                if ($trustedSids -notcontains $ownerSid) {
                    throw 'Secret staging parent is not owned by a trusted principal.'
                }
                $disallowed = if ($null -eq $directory.Parent) { $rootReplaceRights } else { $mutateRights }
                foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
                    if ($rule.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow -and
                        ($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -eq 0 -and
                        ($rule.FileSystemRights -band $disallowed) -ne 0 -and
                        $trustedSids -notcontains $rule.IdentityReference.Value) {
                        throw 'Secret staging parent grants mutation rights to an untrusted principal.'
                    }
                }
            }
            $probe = [IO.DirectoryInfo]::new($full)
            while ($null -ne $probe -and -not $probe.Exists) { $probe = $probe.Parent }
            if ($null -eq $probe) { throw 'Secret staging parent root does not exist.' }
            for ($dir = $probe; $null -ne $dir; $dir = $dir.Parent) {
                Assert-TrustedDirectory $dir
            }
            if (-not [IO.Directory]::Exists($full)) {
                [void][IO.Directory]::CreateDirectory($full)
                for ($dir = [IO.DirectoryInfo]::new($full); $null -ne $dir -and -not [string]::Equals($dir.FullName.TrimEnd('\'), $probe.FullName.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase); $dir = $dir.Parent) {
                    Assert-TrustedDirectory $dir
                }
            }
        } finally { $identity.Dispose() }
        $full
        """), []);

    public static ShellCommand RemoveDirectory(TargetOs os, string path) =>
        Command("remove-directory", os == TargetOs.Linux ? """rm -rf -- "$GANTRY_ENGINE_PATH" """ : PowerShell("""
            if ([IO.Directory]::Exists($env:GANTRY_ENGINE_PATH)) {
                Remove-Item -LiteralPath $env:GANTRY_ENGINE_PATH -Recurse -Force
            }
            """), [(PathKey, path)]);

    private static string PowerShell(string script) => $"& {{ $ErrorActionPreference = 'Stop';\n{script}\n}}";

    private static ShellCommand Command(string operation, string script, (string Key, string Value)[] arguments,
        TimeSpan? timeout = null)
    {
        var environment = arguments.ToDictionary(argument => argument.Key, argument => argument.Value, StringComparer.Ordinal);
        environment.Add(OperationKey, operation);
        return new ShellCommand(script, environment, timeout);
    }
}
