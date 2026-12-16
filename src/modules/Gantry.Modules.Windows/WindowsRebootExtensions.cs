using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Modules.Windows;

public static class WindowsRebootExtensions
{
    /// <summary>Reads whether Windows servicing or Windows Update requires a reboot.</summary>
    /// <remarks>
    /// The read-only probe checks for HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending
    /// and HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired.
    /// Both Changed and RebootRequired are true when either registry key exists.
    /// Pass the result to Reboot(ifChanged: ...) to reboot only when required.
    /// </remarks>
    public static ValueRef<ChangeResult> ReadWindowsRebootRequired(this StepBuilder builder, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        name ??= "Read Windows reboot required";
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var probe = builder.ReadExec(PlatformProfile<ShellCommand>.WindowsOnly(new ShellCommand("""
            & {
                $ErrorActionPreference = 'Stop'
                $registry = [Microsoft.Win32.RegistryKey]::OpenBaseKey(
                    [Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
                try {
                    $pending = $false
                    foreach ($path in @(
                        'SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending'
                        'SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired'
                    )) {
                        $marker = $registry.OpenSubKey($path, $false)
                        if ($null -ne $marker) {
                            $marker.Dispose()
                            $pending = $true
                        }
                    }
                    if ($pending) { 'gantry.reboot=pending' } else { 'gantry.reboot=clear' }
                } finally {
                    $registry.Dispose()
                }
            }
            """)), name: $"{name} probe");
        return builder.Compute(probe, result =>
        {
            if (result.ExitCode != 0 || result.StandardError.Length != 0)
                throw new InvalidOperationException("The Windows reboot probe failed.");

            var output = result.StandardOutput;
            if (output.EndsWith("\r\n", StringComparison.Ordinal))
                output = output[..^2];
            else if (output.EndsWith('\n'))
                output = output[..^1];

            var pending = output switch
            {
                "gantry.reboot=pending" => true,
                "gantry.reboot=clear" => false,
                _ => throw new InvalidOperationException("The Windows reboot probe returned an invalid status.")
            };
            return new ChangeResult(pending) { RebootRequired = pending };
        }, name: name);
    }
}
