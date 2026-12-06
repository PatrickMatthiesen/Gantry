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
/// </remarks>
public sealed record WindowsInstaller(string Path)
{
    /// <summary>MSI product GUID, with or without braces. Supply exactly one detection identifier.</summary>
    public string? ProductCode { get; init; }

    /// <summary>Exact immediate subkey name under the machine-wide Uninstall key, not DisplayName.</summary>
    public string? UninstallKeyName { get; init; }

    /// <summary>
    /// Individual native arguments, not a shell command line. Defaults to /quiet and /norestart for MSI.
    /// For EXE, supply the vendor's silent arguments explicitly.
    /// </summary>
    public IReadOnlyList<string>? SilentArguments { get; init; }

    public IReadOnlyList<int> AcceptedExitCodes { get; init; } = Array.AsReadOnly(new[] { 0, 3010 });

    /// <summary>Runs the installer under SYSTEM from an already elevated administrator session.</summary>
    /// <remarks>
    /// Does not elevate the session or bypass UAC. Only use for trusted, machine-wide installers.
    /// The task has no triggers, has a bounded execution time and is removed after the run.
    /// If the host or session terminates abruptly, manual removal of the inert task may be necessary.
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
            s.Platform.Windows(Probe(spec.Key)),
            (result, _) => ReadLine(result) switch
            {
                Installed => new ReconcilePlan<bool>(false, false, "Package is installed."),
                Missing => new ReconcilePlan<bool>(true, true, "Package is missing."),
                _ => throw new InvalidOperationException("The Windows package probe returned an invalid status.")
            },
            (_, _) => Install(spec),
            result: result => MapResult(result, spec.AcceptedCodes));
    }

    private sealed record InstallerSpec(string Path, bool IsMsi, string Key, string Arguments,
        int[] AcceptedCodes, bool RunAsAdmin, int TimeoutSeconds);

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
            args = ["/quiet", "/norestart"];
        }
        if (args.Any(argument => argument is null || argument.Any(char.IsControl)))
            throw new ArgumentException("SilentArguments cannot contain null entries or control characters.", nameof(installer));
        if (installer.RunAsAdmin && (ContainsTaskSubstitution(path) || args.Any(ContainsTaskSubstitution)))
            throw new ArgumentException("Task Scheduler substitution syntax is not supported in installer paths or arguments.", nameof(installer));

        ArgumentNullException.ThrowIfNull(installer.AcceptedExitCodes);
        var codes = installer.AcceptedExitCodes.Distinct().ToArray();
        // Installer success codes are Win32 codes. Restrict the range so Task Scheduler status/HRESULT
        // values cannot be accidentally classified as success.
        if (codes.Length == 0 || codes.Any(code => code is < 0 or > ushort.MaxValue))
            throw new ArgumentException("AcceptedExitCodes must contain Win32 exit codes (0 through 65535).", nameof(installer));
        if (installer.Timeout <= TimeSpan.Zero || installer.Timeout > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(installer), "Timeout must be positive and at most one day.");

        var arguments = isMsi ? new[] { "/i", path }.Concat(args) : args;
        var commandLine = string.Join(' ', arguments.Select(QuoteNativeArgument));
        if (commandLine.Length > 30_000)
            throw new ArgumentException("The installer command line is too long.", nameof(installer));

        return new InstallerSpec(path, isMsi, key, commandLine, codes, installer.RunAsAdmin,
            (int)Math.Ceiling(installer.Timeout.TotalSeconds));
    }

    private static bool ContainsTaskSubstitution(string value) =>
        value.Contains('%') || value.Contains("$(", StringComparison.Ordinal);

    private static ShellCommand Probe(string key) => Isolated($$"""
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
        if ($installed) { '{{Installed}}' } else { '{{Missing}}' }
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
            throw ('The installer returned exit code ' + $installerExitCode + '.')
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
        $start.CreateNoWindow = $true
        $process = [Diagnostics.Process]::new()
        try {
            $process.StartInfo = $start
            if (-not $process.Start()) { throw 'The installer process did not start.' }
            # Drain both streams without letting installer output pollute the result protocol.
            $stdout = $process.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
            $stderr = $process.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
            if (-not $process.WaitForExit($timeoutSeconds * 1000)) {
                $process.Kill()
                throw 'The installer timed out.'
            }
            $installerExitCode = $process.ExitCode
        } finally { $process.Dispose() }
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
        $definition.Settings.AllowDemandStart = $true
        $definition.Settings.DisallowStartIfOnBatteries = $false
        $definition.Settings.StopIfGoingOnBatteries = $false
        $definition.Settings.MultipleInstances = 2
        $definition.Settings.ExecutionTimeLimit = 'PT' + $timeoutSeconds + 'S'
        $action = $definition.Actions.Create(0)
        $action.Path = $executable
        $action.Arguments = $arguments
        $action.WorkingDirectory = $workingDirectory
        $taskName = 'Gantry-Installer-' + [Guid]::NewGuid().ToString('N')
        $task = $null
        $finished = $false
        try {
            # TASK_CREATE only. Never replace an existing task. Only SYSTEM and Administrators may access it.
            $task = $folder.RegisterTaskDefinition($taskName, $definition, 2, 'SYSTEM', $null, 5,
                'D:P(A;;GA;;;SY)(A;;GA;;;BA)')
            $previousRun = $task.LastRunTime
            if ($task.LastTaskResult -ne 0x41303) { throw 'The new installer task has an unexpected initial status.' }
            $clock = [Diagnostics.Stopwatch]::StartNew()
            $instance = $task.Run($null)
            if ($null -eq $instance) { throw 'Task Scheduler did not start the installer task.' }
            do {
                if ($clock.Elapsed.TotalSeconds -ge $timeoutSeconds) { throw 'The installer task timed out.' }
                $current = $folder.GetTask($taskName)
                # A fresh last-run timestamp and non-pending result are required even for very fast installers.
                if ($current.State -eq 3 -and $current.GetInstances(0).Count -eq 0 -and
                    $current.LastRunTime -gt $previousRun -and
                    $current.LastTaskResult -ne 0x41303 -and $current.LastTaskResult -ne 0x41301) {
                    $installerExitCode = [int]$current.LastTaskResult
                    $finished = $true
                    break
                }
                Start-Sleep -Milliseconds 200
            } while ($true)
        } finally {
            if ($null -ne $task) {
                try {
                    if (-not $finished) { $task.Stop(0) }
                } finally { $folder.DeleteTask($taskName, 0) }
            }
        }
        """;

    private static ShellCommand Isolated(string script, TimeSpan? timeout = null) =>
        new($"& {{\n$ErrorActionPreference = 'Stop'\n{script}\n}}", Timeout: timeout);

    private static string ReadLine(CommandResult result)
    {
        if (result.ExitCode != 0 || result.StandardError.Length != 0)
            throw new InvalidOperationException("The Windows package command failed.");
        var output = result.StandardOutput;
        if (output.EndsWith("\r\n", StringComparison.Ordinal))
            return output[..^2];
        return output.EndsWith('\n') ? output[..^1] : output;
    }

    private static ChangeResult MapResult(CommandResult result, int[] acceptedCodes)
    {
        var line = ReadLine(result);
        if (!line.StartsWith(ExitPrefix, StringComparison.Ordinal) ||
            !int.TryParse(line.AsSpan(ExitPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var code) ||
            line != ExitPrefix + code.ToString(CultureInfo.InvariantCulture) ||
            !acceptedCodes.Contains(code))
            throw new InvalidOperationException("The Windows installer returned an invalid exit-code record.");
        return new ChangeResult(true) { RebootRequired = code == 3010 };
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
    private static string QuoteNativeArgument(string value)
    {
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
