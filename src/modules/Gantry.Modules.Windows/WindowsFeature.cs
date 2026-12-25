using System.Text;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;

namespace Gantry.Modules.Windows;

/// <summary>The Windows feature API to use. Gantry never switches APIs after an error.</summary>
public enum WindowsFeatureBackend
{
    /// <summary>Windows Server roles, role services and features.</summary>
    ServerManager,

    /// <summary>Online Windows optional features, using the DISM PowerShell cmdlets.</summary>
    Dism
}

/// <summary>Desired installation state of one named Windows feature.</summary>
/// <remarks>The switches and source are options for the installation or removal command.
/// They do not independently reconcile management tools, subfeatures or payload files.</remarks>
public sealed record WindowsFeature(string Name, bool Installed = true)
{
    public WindowsFeatureBackend Backend { get; init; } = WindowsFeatureBackend.ServerManager;
    public bool IncludeManagementTools { get; init; }
    public bool IncludeAllSubFeature { get; init; }
    public string? Source { get; init; }

    /// <summary>Timeout for the installation or removal command. The probe uses the transport default.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(30);
}

public static class WindowsFeatureExtensions
{
    /// <summary>Installs or uninstalls a Windows feature when its current state differs.</summary>
    /// <remarks>Requires an elevated Windows PowerShell target with the selected feature API.
    /// Reports whether the mutation requires a reboot without restarting the computer.
    /// ServerManager's RestartNeeded value of Maybe sets <see cref="ChangeResult.RebootRequired"/>
    /// to true because a reboot may be needed and must not be skipped.
    /// A DISM feature in a pending state must finish its transition before reconciliation.</remarks>
    public static ValueRef<ChangeResult> EnsureWindowsFeature(this StepBuilder s, WindowsFeature feature, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(feature);
        Validate(feature);

        return s.Reconcile<bool>(
            kind: "win-feature",
            name: name ?? $"Ensure Windows feature {feature.Name} {(feature.Installed ? "installed" : "uninstalled")}",
            inspectionDetails: new Dictionary<string, string>
            {
                ["feature"] = feature.Name,
                ["backend"] = feature.Backend.ToString(),
                ["state"] = feature.Installed ? "present" : "absent",
                ["includeManagementTools"] = feature.IncludeManagementTools ? "true" : "false",
                ["includeAllSubFeature"] = feature.IncludeAllSubFeature ? "true" : "false"
            },
            probe: s.Platform.Windows(Probe(feature)),
            decide: (result, _) => Decide(feature, result),
            apply: (_, _) => Mutation(feature),
            result: ParseMutation,
            probeScope: WindowsResourceScript.LiveStateProbe);
    }

    private static void Validate(WindowsFeature feature)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(feature.Name);
        if (feature.Name != feature.Name.Trim() || feature.Name.ContainsAnyWildcard() || feature.Name.Any(char.IsControl))
            throw new ArgumentException("Expected one exact Windows feature name without wildcards or control characters.", nameof(feature));
        if (!Enum.IsDefined(feature.Backend))
            throw new ArgumentOutOfRangeException(nameof(feature), "Unknown Windows feature backend.");
        if (feature.Source is { } source && (string.IsNullOrWhiteSpace(source) || source.Any(char.IsControl)))
            throw new ArgumentException("Expected a nonblank feature source without control characters.", nameof(feature));
        if (!feature.Installed && (feature.IncludeAllSubFeature || feature.Source is not null))
            throw new ArgumentException("IncludeAllSubFeature and Source are installation options.", nameof(feature));
        if (feature.Backend == WindowsFeatureBackend.Dism && (feature.IncludeAllSubFeature || feature.IncludeManagementTools))
            throw new ArgumentException("DISM optional features do not support IncludeAllSubFeature or IncludeManagementTools.", nameof(feature));
        if (feature.Timeout <= TimeSpan.Zero || feature.Timeout > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(feature), "Timeout must be positive and at most one day.");
    }

    private static bool ContainsAnyWildcard(this string value) => value.IndexOfAny(['*', '?', '[', ']']) >= 0;

    private static ShellCommand Probe(WindowsFeature feature)
    {
        var literal = Literal(feature.Name);
        var body = feature.Backend == WindowsFeatureBackend.ServerManager
            ? $$"""
                $feature = @(Get-WindowsFeature -Name {{literal}} -ErrorAction Stop)
                if ($feature.Count -ne 1 -or $feature[0].Name -ne {{literal}}) { throw 'Expected exactly one matching Windows feature.' }
                switch ([string]$feature[0].InstallState) {
                    'Installed' { 'installed' }
                    'Available' { 'uninstalled' }
                    'Removed' { 'uninstalled' }
                    default { throw 'Unexpected Windows feature installation state.' }
                }
                """
            : $$"""
                $feature = @(Get-WindowsOptionalFeature -Online -FeatureName {{literal}} -ErrorAction Stop)
                if ($feature.Count -ne 1 -or $feature[0].FeatureName -ne {{literal}}) { throw 'Expected exactly one matching Windows optional feature.' }
                switch ([string]$feature[0].State) {
                    'Enabled' { 'installed' }
                    'Disabled' { 'uninstalled' }
                    'DisabledWithPayloadRemoved' { 'uninstalled' }
                    'EnablePending' { throw 'Windows optional feature enablement is pending a reboot.' }
                    'DisablePending' { throw 'Windows optional feature disablement is pending a reboot.' }
                    default { throw 'Unexpected Windows optional feature state.' }
                }
                """;
        return Script(body);
    }

    private static ReconcilePlan<bool> Decide(WindowsFeature feature, CommandResult result)
    {
        var installed = ReadOutput(result, "probe") switch
        {
            "installed" => true,
            "uninstalled" => false,
            _ => throw new InvalidOperationException("Unexpected Windows feature probe output.")
        };
        var changed = installed != feature.Installed;
        var summary = changed
            ? feature.Installed ? "Feature is uninstalled. Install feature." : "Feature is installed. Uninstall feature."
            : installed ? "Feature is installed." : "Feature is uninstalled.";
        return new ReconcilePlan<bool>(changed, installed, summary);
    }

    private static ShellCommand Mutation(WindowsFeature feature)
    {
        var literal = Literal(feature.Name);
        var source = feature.Source is { } path ? $" -Source {Literal(path)}" : "";
        if (feature.Backend == WindowsFeatureBackend.Dism)
        {
            var command = feature.Installed ? "Enable-WindowsOptionalFeature" : "Disable-WindowsOptionalFeature";
            return Script($$"""
                $result = @({{command}} -Online -FeatureName {{literal}}{{source}} -NoRestart -ErrorAction Stop)
                if ($result.Count -ne 1 -or $result[0].RestartNeeded -isnot [bool]) { throw 'Invalid Windows optional feature result.' }
                if ($result[0].RestartNeeded) { 'changed reboot-required' } else { 'changed' }
                """, feature.Timeout);
        }

        var verb = feature.Installed ? "Install" : "Uninstall";
        var management = feature.IncludeManagementTools ? " -IncludeManagementTools" : "";
        var subfeatures = feature.IncludeAllSubFeature ? " -IncludeAllSubFeature" : "";
        return Script($$"""
            $result = @({{verb}}-WindowsFeature -Name {{literal}}{{management}}{{subfeatures}}{{source}} -Confirm:$false -ErrorAction Stop)
            if ($result.Count -ne 1 -or $result[0].Success -isnot [bool] -or -not $result[0].Success) { throw 'Windows feature operation failed.' }
            $code = [string]$result[0].ExitCode
            $restart = [string]$result[0].RestartNeeded
            if ($code -notin @('Success', 'SuccessRestartRequired', 'NoChangeNeeded') -or $restart -notin @('Yes', 'No', 'Maybe')) { throw 'Invalid Windows feature operation result.' }
            # Treat Maybe as a potential reboot requirement rather than losing that signal.
            $reboot = $restart -in @('Yes', 'Maybe') -or $code -eq 'SuccessRestartRequired'
            if ($code -eq 'NoChangeNeeded') {
                if ($reboot) { 'unchanged reboot-required' } else { 'unchanged' }
            } else {
                if ($reboot) { 'changed reboot-required' } else { 'changed' }
            }
            """, feature.Timeout);
    }

    private static ChangeResult ParseMutation(CommandResult result) => ReadOutput(result, "mutation") switch
    {
        "changed" => new ChangeResult(true),
        "changed reboot-required" => new ChangeResult(true) { RebootRequired = true },
        "unchanged" => new ChangeResult(false),
        "unchanged reboot-required" => new ChangeResult(false) { RebootRequired = true },
        _ => throw new InvalidOperationException("Unexpected Windows feature mutation output.")
    };

    private static string ReadOutput(CommandResult result, string phase)
    {
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.StandardError))
            throw new InvalidOperationException($"Windows feature {phase} failed (exit code {result.ExitCode}).");
        // The scripts produce exactly one protocol token, followed by a transport line ending.
        return result.StandardOutput.EndsWith("\r\n", StringComparison.Ordinal) ? result.StandardOutput[..^2]
            : result.StandardOutput.EndsWith('\n') ? result.StandardOutput[..^1]
            : result.StandardOutput;
    }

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
