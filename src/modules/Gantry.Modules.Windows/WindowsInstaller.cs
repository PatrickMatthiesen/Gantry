using System.Globalization;
using System.Text;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;

namespace Gantry.Modules.Windows;

/// <summary>Installs a machine-wide Windows package from an existing target-local MSI or EXE.</summary>
/// <remarks>
/// The caller must verify the provenance of the installer and all its dependencies. Use a fixed local
/// drive and an administrator-controlled directory tree, with no writable ancestor directories for
/// untrusted users. Arguments must be noninteractive and prevent automatic reboot. Do not pass secrets
/// as arguments. An EXE must wait for installation to finish and return its installer exit code.
/// Registry presence is the desired state, not evidence of a particular version or installation health.
/// On timeout, direct execution attempts to stop the process tree on supported runtimes, with a
/// fallback to stopping just the installer process if tree termination is unavailable or fails.
/// Services and detached processes may continue independently.
/// </remarks>
public sealed record WindowsInstaller(string Path)
{
    /// <summary>MSI product GUID, with or without braces. Supply exactly one detection identifier.</summary>
    public string? ProductCode { get; init; }

    /// <summary>Exact immediate subkey name under the machine-wide Uninstall key, not DisplayName.</summary>
    public string? UninstallKeyName { get; init; }

    /// <summary>
    /// Individual native arguments, not a shell command line. MSI always uses /quiet and /norestart.
    /// Supply additional public MSI properties as NAME=value, without surrounding quotes; literal double
    /// quotes in values, values containing whitespace and ending in a backslash, and overrides of the
    /// reboot policy are not supported. Redundant /quiet, /qn and
    /// /norestart switches are allowed, but other switches are not. For EXE, supply the vendor's silent
    /// arguments explicitly, including at least one nonblank argument.
    /// </summary>
    public IReadOnlyList<string>? SilentArguments { get; init; }

    internal static readonly IReadOnlyList<int> DefaultRebootRequiredExitCodes = Array.AsReadOnly(new[] { 3010 });

    /// <summary>Installer exit codes that count as success.</summary>
    public IReadOnlyList<int> AcceptedExitCodes { get; init; } = Array.AsReadOnly(new[] { 0, 3010 });

    /// <summary>Accepted exit codes that report a pending reboot and defer registry verification until the next probe.</summary>
    /// <remarks>Defaults to code 3010. Use an empty list to disable reboot classification.</remarks>
    public IReadOnlyList<int> RebootRequiredExitCodes { get; init; } = DefaultRebootRequiredExitCodes;

    /// <summary>Runs the installer under SYSTEM from an already elevated administrator session.</summary>
    /// <remarks>
    /// Does not elevate the session or bypass UAC. Only use for trusted, machine-wide installers.
    /// The task has a single time trigger, a short start window and a scheduler-enforced execution limit.
    /// Demand start is disabled. Gantry removes the task after the run; Scheduler also expires it.
    /// If the session disconnects abruptly, the task may still run within that window and its outcome
    /// is unknown. If automatic cleanup fails, an administrator may need to remove the expired task.
    /// Installers that delegate work to services or detached subprocesses may outlive a timeout.
    /// Task Scheduler reserves percent and argument substitution syntax, which is not supported here.
    /// </remarks>
    public bool RunAsAdmin { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(30);
}

public static class WindowsInstallerExtensions
{
    private const string Kind = "win-package";
    private const string Installed = "gantry.package=installed";
    private const string Missing = "gantry.package=missing";
    private const string ExitPrefix = "gantry.package.exit=";

    /// <summary>Installs a package only if neither machine-wide registry view has its detection key.</summary>
    public static ValueRef<ChangeResult> EnsurePackage(this StepBuilder s, WindowsInstaller installer, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(installer);
        var spec = Snapshot(installer);
        return s.Reconcile(Kind, name ?? $"Ensure package {spec.Key}",
            inspectionDetails: new Dictionary<string, string>
            {
                [installer.ProductCode is null ? "uninstallKeyName" : "productCode"] = spec.Key,
                ["installerType"] = spec.IsMsi ? "msi" : "exe",
                ["state"] = "present",
                ["runAsAdmin"] = spec.RunAsAdmin ? "true" : "false",
                ["timeoutSeconds"] = spec.TimeoutSeconds.ToString(CultureInfo.InvariantCulture)
            },
            probe: s.Platform.Windows(Probe(spec.Key)),
            decide: (result, _) => ReadLine(result) switch
            {
                Installed => new ReconcilePlan<bool>(false, false, "Package is installed."),
                Missing => new ReconcilePlan<bool>(true, true, "Package was missing."),
                _ => throw new InvalidOperationException("The Windows package probe returned an invalid status.")
            },
            apply: (_, _) => Install(spec),
            result: result => MapResult(result, spec),
            probeScope: WindowsResourceScript.LiveStateProbe);
    }

    private sealed record InstallerSpec(string Path, bool IsMsi, string Key, string Arguments,
        int[] AcceptedCodes, int[] RebootCodes, bool RunAsAdmin, int TimeoutSeconds);

    private static InstallerSpec Snapshot(WindowsInstaller installer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installer.Path);
        var path = installer.Path.Replace('/', '\\');
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path[3..].Split('\\').Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(character => char.IsControl(character) || "<>:\"|?*".Contains(character))))
            throw new ArgumentException("Installer Path must be an absolute local Windows file path.", nameof(installer));

        var isMsi = path.EndsWith(".msi", StringComparison.OrdinalIgnoreCase);
        if (!isMsi && !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Installer Path must refer to an MSI or EXE.", nameof(installer));

        if ((installer.ProductCode is null) == (installer.UninstallKeyName is null))
            throw new ArgumentException("Supply exactly one ProductCode or UninstallKeyName.", nameof(installer));
        string key;
        if (installer.ProductCode is not null)
        {
            if (!Guid.TryParse(installer.ProductCode, out var productCode) || productCode == Guid.Empty)
                throw new ArgumentException("ProductCode must be a nonempty MSI product GUID.", nameof(installer));
            key = productCode.ToString("B").ToUpperInvariant();
        }
        else
        {
            key = installer.UninstallKeyName!;
            if (string.IsNullOrWhiteSpace(key) || key.Length > 255 ||
                key.Any(character => char.IsControl(character) || character == '\\'))
                throw new ArgumentException("UninstallKeyName must be one exact registry subkey name.", nameof(installer));
        }

        var args = installer.SilentArguments?.ToArray();
        if (args is null)
        {
            if (!isMsi)
                throw new ArgumentException("An EXE requires explicit SilentArguments.", nameof(installer));
            args = [];
        }
        if (args.Any(argument => argument is null || argument.Any(char.IsControl)))
            throw new ArgumentException("SilentArguments cannot contain null entries or control characters.", nameof(installer));
        if (!isMsi && args.All(string.IsNullOrWhiteSpace))
            throw new ArgumentException("An EXE requires at least one nonblank silent argument.", nameof(installer));
        if (installer.RunAsAdmin && (ContainsTaskSubstitution(path) || args.Any(ContainsTaskSubstitution)))
            throw new ArgumentException("Task Scheduler substitution syntax is not supported in installer paths or arguments.", nameof(installer));

        ArgumentNullException.ThrowIfNull(installer.AcceptedExitCodes);
        var codes = installer.AcceptedExitCodes.Distinct().ToArray();
        // Installer success codes are Win32 codes. Restrict the range so Task Scheduler status/HRESULT
        // values cannot be accidentally classified as success.
        if (codes.Length == 0 || codes.Any(code => code is < 0 or > ushort.MaxValue))
            throw new ArgumentException("AcceptedExitCodes must contain Win32 exit codes (0 through 65535).", nameof(installer));
        ArgumentNullException.ThrowIfNull(installer.RebootRequiredExitCodes);
        var rebootCodes = installer.RebootRequiredExitCodes.Distinct().ToArray();
        if (rebootCodes.Any(code => code is < 0 or > ushort.MaxValue))
            throw new ArgumentException("RebootRequiredExitCodes must contain Win32 exit codes (0 through 65535).", nameof(installer));
        if (!ReferenceEquals(installer.RebootRequiredExitCodes, WindowsInstaller.DefaultRebootRequiredExitCodes))
        {
            if (rebootCodes.Any(code => !codes.Contains(code)))
                throw new ArgumentException("RebootRequiredExitCodes must be a subset of AcceptedExitCodes.", nameof(installer));
        }
        else
        {
            rebootCodes = rebootCodes.Where(codes.Contains).ToArray();
        }

        if (installer.Timeout <= TimeSpan.Zero || installer.Timeout > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(installer), "Timeout must be positive and at most one day.");

        var commandLine = isMsi ? BuildMsiCommandLine(path, args) : string.Join(' ', args.Select(QuoteNativeArgument));
        if (commandLine.Length > 30_000)
            throw new ArgumentException("The installer command line is too long.", nameof(installer));

        return new InstallerSpec(path, isMsi, key, commandLine, codes, rebootCodes, installer.RunAsAdmin,
            (int)Math.Ceiling(installer.Timeout.TotalSeconds));
    }

    private static bool ContainsTaskSubstitution(string value) =>
        value.Contains('%') || value.Contains("$(", StringComparison.Ordinal);

    private static string BuildMsiCommandLine(string path, string[] args)
    {
        var command = new StringBuilder().Append("/i \"").Append(path).Append("\" /quiet /norestart");
        foreach (var argument in args)
        {
            if (argument.Equals("/quiet", StringComparison.OrdinalIgnoreCase) ||
                argument.Equals("/qn", StringComparison.OrdinalIgnoreCase) ||
                argument.Equals("/norestart", StringComparison.OrdinalIgnoreCase))
                continue;

            var separator = argument.IndexOf('=');
            if (separator < 1)
                throw new ArgumentException("Additional MSI arguments must be public properties or redundant silent switches.", nameof(args));
            var name = argument[..separator];
            var value = argument[(separator + 1)..];
            if (!(char.IsAsciiLetterUpper(name[0]) || name[0] == '_') ||
                name.Any(character => !(char.IsAsciiLetterUpper(character) || char.IsAsciiDigit(character) || character is '_' or '.')) ||
                name is "REBOOT" or "REBOOTPROMPT" || value.Contains('"'))
                throw new ArgumentException("MSI properties must have public names, must not override reboot policy and cannot contain literal double quotes.", nameof(args));
            if (value.EndsWith('\\') && value.Any(char.IsWhiteSpace))
                throw new ArgumentException("MSI property values containing whitespace must not end in a backslash.", nameof(args));

            // MSI parses PROPERTY="value with spaces" rather than a quoted PROPERTY=value argv token.
            command.Append(' ').Append(name).Append('=');
            if (value.Length == 0 || value.Any(char.IsWhiteSpace))
                command.Append('"').Append(value).Append('"');
            else
                command.Append(value);
        }
        return command.ToString();
    }

    private static string RegistryProbe(string key) => $$"""
        $keyName = {{QuotePowerShell(key)}}
        $installed = $false
        foreach ($view in @([Microsoft.Win32.RegistryView]::Registry32, [Microsoft.Win32.RegistryView]::Registry64)) {
            $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, $view)
            try {
                $uninstall = $base.OpenSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', $false)
                if ($null -ne $uninstall) {
                    try {
                        $entry = $uninstall.OpenSubKey($keyName, $false)
                        if ($null -ne $entry) {
                            $entry.Dispose()
                            $installed = $true
                        }
                    } finally { $uninstall.Dispose() }
                }
            } finally { $base.Dispose() }
        }
        """;

    private static ShellCommand Probe(string key) => Isolated($$"""
        {{RegistryProbe(key)}}
        if ($installed) { '{{Installed}}' } else { '{{Missing}}' }
        $global:LASTEXITCODE = 0
        """);

    private static ShellCommand Install(InstallerSpec spec) => Isolated($$"""
        $path = {{QuotePowerShell(spec.Path)}}
        $arguments = {{QuotePowerShell(spec.Arguments)}}
        $timeoutSeconds = {{spec.TimeoutSeconds.ToString(CultureInfo.InvariantCulture)}}
        $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($path))
        if ($drive.DriveType -ne [IO.DriveType]::Fixed) { throw 'The installer must be on a fixed local drive.' }
        $file = [IO.FileInfo]::new($path)
        if (-not $file.Exists) { throw 'The installer file does not exist or is inaccessible.' }
        if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'The installer must not be a reparse point.'
        }
        for ($directory = $file.Directory; $null -ne $directory; $directory = $directory.Parent) {
            if (($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw 'The installer directory must not be a reparse point.'
            }
        }
        $workingDirectory = $file.DirectoryName
        $executable = {{(spec.IsMsi ? "[IO.Path]::Combine([Environment]::SystemDirectory, 'msiexec.exe')" : "$path")}}
        {{(spec.RunAsAdmin ? ScheduledInstall : DirectInstall)}}
        if (@({{string.Join(", ", spec.AcceptedCodes.Select(code => code.ToString(CultureInfo.InvariantCulture)))}}) -notcontains $installerExitCode) {
            if ($installerExitCode -eq 0) { $global:LASTEXITCODE = 65536; return }
            # Keep reserved wrapper statuses distinct from actual native exit codes.
            if ($installerExitCode -in @(65536, 65537)) { $global:LASTEXITCODE = 65538; return }
            $global:LASTEXITCODE = $installerExitCode
            return
        }
        # A reboot-required installation may not publish its registry key until after the reboot.
        if (@({{string.Join(", ", spec.RebootCodes.Select(code => code.ToString(CultureInfo.InvariantCulture)))}}) -notcontains $installerExitCode) {
            {{RegistryProbe(spec.Key)}}
            if (-not $installed) { $global:LASTEXITCODE = 65537; return }
        }
        $global:LASTEXITCODE = 0
        '{{ExitPrefix}}' + $installerExitCode.ToString([Globalization.CultureInfo]::InvariantCulture)
        """, TimeSpan.FromSeconds(spec.TimeoutSeconds) + TimeSpan.FromMinutes(2));

    private const string DirectInstall = """
        $start = [Diagnostics.ProcessStartInfo]::new()
        $start.FileName = $executable
        $start.Arguments = $arguments
        $start.WorkingDirectory = $workingDirectory
        $start.UseShellExecute = $false
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.RedirectStandardInput = $true
        $start.CreateNoWindow = $true
        $process = [Diagnostics.Process]::new()
        $started = $false
        try {
            $process.StartInfo = $start
            $started = $process.Start()
            if (-not $started) { throw 'The installer process did not start.' }
            $process.StandardInput.Close()
            # Drain both streams without letting installer output pollute the result protocol.
            $stdout = $process.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
            $stderr = $process.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
            if (-not $process.WaitForExit($timeoutSeconds * 1000)) {
                throw 'The installer timed out.'
            }
            $installerExitCode = $process.ExitCode
        } finally {
            try {
                if ($started -and -not $process.HasExited) {
                    try {
                        if ($null -ne [Diagnostics.Process].GetMethod('Kill', [type[]]@([bool]))) {
                            try { $process.Kill($true) }
                            catch { if (-not $process.HasExited) { $process.Kill() } }
                        } else {
                            # Windows PowerShell's .NET Framework only supports killing the root process.
                            $process.Kill()
                        }
                    } catch {
                        if (-not $process.HasExited) { throw 'The installer process could not be stopped.' }
                    }
                    if (-not $process.WaitForExit(5000)) { throw 'The installer process did not stop.' }
                }
            } finally {
                # Do not await the copy tasks: descendants can retain the pipe handles indefinitely.
                if ($started) {
                    $process.StandardOutput.Dispose()
                    $process.StandardError.Dispose()
                }
                $process.Dispose()
            }
        }
        """;

    // A single executable action avoids elevated shell scripts, temporary files, and writable status files.
    // This operation requires an already elevated token; it must never be used to obtain elevation.
    private const string ScheduledInstall = """
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        try {
            $principal = [Security.Principal.WindowsPrincipal]::new($identity)
            if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
                throw 'RunAsAdmin requires an already elevated administrator session.'
            }
        } finally { $identity.Dispose() }
        $scheduler = New-Object -ComObject 'Schedule.Service'
        $scheduler.Connect()
        $folder = $scheduler.GetFolder('\')
        $definition = $scheduler.NewTask(0)
        $definition.Principal.UserId = 'SYSTEM'
        $definition.Principal.LogonType = 5
        $definition.Principal.RunLevel = 1
        # ExecutionTimeLimit is ignored for on-demand runs. Use a one-time trigger instead.
        $definition.Settings.AllowDemandStart = $false
        $definition.Settings.StartWhenAvailable = $false
        $definition.Settings.AllowHardTerminate = $true
        $definition.Settings.DisallowStartIfOnBatteries = $false
        $definition.Settings.StopIfGoingOnBatteries = $false
        $definition.Settings.MultipleInstances = 2
        $definition.Settings.ExecutionTimeLimit = 'PT' + $timeoutSeconds + 'S'
        # Leave time for a running task to finish and for the caller to read its final status.
        $definition.Settings.DeleteExpiredTaskAfter = 'PT' + ($timeoutSeconds + 60) + 'S'
        $action = $definition.Actions.Create(0)
        if ($executable -match '\s') {
            $action.Path = '"' + $executable + '"'
        } else {
            $action.Path = $executable
        }
        $action.Arguments = $arguments
        $action.WorkingDirectory = $workingDirectory
        $taskName = 'Gantry-Installer-' + [Guid]::NewGuid().ToString('N')
        $task = $null
        $finished = $false
        $trigger = $definition.Triggers.Create(1)
        $trigger.ExecutionTimeLimit = $definition.Settings.ExecutionTimeLimit
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $startBoundary = [DateTimeOffset]::UtcNow.AddSeconds(5)
        $endBoundary = $startBoundary.AddSeconds(25)
        $trigger.StartBoundary = $startBoundary.ToString('yyyy-MM-ddTHH:mm:sszzz', [Globalization.CultureInfo]::InvariantCulture)
        $trigger.EndBoundary = $endBoundary.ToString('yyyy-MM-ddTHH:mm:sszzz', [Globalization.CultureInfo]::InvariantCulture)
        try {
            # TASK_CREATE only. Never replace an existing task. Only SYSTEM and Administrators may access it.
            $task = $folder.RegisterTaskDefinition($taskName, $definition, 2, 'SYSTEM', $null, 5,
                'D:P(A;;GA;;;SY)(A;;GA;;;BA)')
            do {
                # Scheduler enforces the execution limit; this watchdog includes the start window and cleanup grace.
                if ($clock.Elapsed.TotalSeconds -ge ($timeoutSeconds + 50)) { throw 'The installer task timed out.' }
                $current = $folder.GetTask($taskName)
                # A fresh last-run timestamp and non-pending result are required even for very fast installers.
                $freshRun = $current.LastRunTime -ge $startBoundary.LocalDateTime.AddSeconds(-1)
                if ($current.State -eq 3 -and $current.GetInstances(0).Count -eq 0 -and
                    $freshRun -and
                    $current.LastTaskResult -ne 0x41303 -and $current.LastTaskResult -ne 0x41301) {
                    $installerExitCode = [int]$current.LastTaskResult
                    $finished = $true
                    break
                }
                if (-not $freshRun -and $clock.Elapsed.TotalSeconds -ge 35) {
                    throw 'Task Scheduler did not start the installer within its scheduled window.'
                }
                Start-Sleep -Milliseconds 200
            } while ($true)
        } finally {
            if ($null -ne $task) {
                try {
                    if (-not $finished) {
                        # Disable the trigger before stopping to avoid a start racing cleanup.
                        $task.Enabled = $false
                        $task.Stop(0)
                    }
                } finally { $folder.DeleteTask($taskName, 0) }
            }
        }
        """;

    private static ShellCommand Isolated(string script, TimeSpan? timeout = null) => new($$"""
        & {
            $ErrorActionPreference = 'Stop'
            $WarningPreference = 'SilentlyContinue'
            $ProgressPreference = 'SilentlyContinue'
            $InformationPreference = 'SilentlyContinue'
            $VerbosePreference = 'SilentlyContinue'
            $DebugPreference = 'SilentlyContinue'
            $WhatIfPreference = $false
            $ConfirmPreference = 'None'
            {{script}}
        }
        """, Timeout: timeout);

    private static string ReadLine(CommandResult result)
    {
        if (result.ExitCode != 0 || result.StandardError.Length != 0)
            throw new InvalidOperationException("The Windows package command failed.");
        var output = result.StandardOutput;
        if (output.EndsWith("\r\n", StringComparison.Ordinal))
            return output[..^2];
        return output.EndsWith('\n') ? output[..^1] : output;
    }

    private static ChangeResult MapResult(CommandResult result, InstallerSpec spec)
    {
        var line = ReadLine(result);
        if (!line.StartsWith(ExitPrefix, StringComparison.Ordinal) ||
            !int.TryParse(line.AsSpan(ExitPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var code) ||
            line != ExitPrefix + code.ToString(CultureInfo.InvariantCulture) ||
            !spec.AcceptedCodes.Contains(code))
            throw new InvalidOperationException("The Windows installer returned an invalid exit-code record.");
        return new ChangeResult(true) { RebootRequired = spec.RebootCodes.Contains(code) };
    }

    private static string QuotePowerShell(string value)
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

    // Standard Windows CommandLineToArgvW/C runtime quoting, including embedded quotes and trailing backslashes.
    // Leave ordinary EXE arguments unquoted for installers with custom switch parsers.
    private static string QuoteNativeArgument(string value)
    {
        if (value.Length != 0 && !value.Any(character => char.IsWhiteSpace(character) || character == '"'))
            return value;
        var quoted = new StringBuilder(value.Length + 2).Append('"');
        var backslashes = 0;
        foreach (var character in value)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }
            quoted.Append('\\', character == '"' ? backslashes * 2 + 1 : backslashes);
            quoted.Append(character);
            backslashes = 0;
        }
        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }
}
