using System.Globalization;
using System.Text;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;

namespace Gantry.Modules.Windows;

/// <summary>The Windows registry hive to open on the target.</summary>
public enum WindowsRegistryHive
{
    LocalMachine,
    CurrentUser,
    ClassesRoot,
    Users
}

/// <summary>The registry view to open independently of the PowerShell process bitness.</summary>
public enum WindowsRegistryView
{
    Registry64,
    Registry32
}

/// <summary>The native registry value type.</summary>
public enum WindowsRegistryValueKind
{
    String,
    ExpandString,
    DWord,
    QWord,
    MultiString,
    Binary
}

/// <summary>The desired presence of a Windows resource.</summary>
public enum WindowsResourceState
{
    Present,
    Absent
}

/// <summary>Desired state of a registry value. An empty value name selects the default value.</summary>
/// <remarks>Use a string for String and ExpandString, int or uint for DWord, long or ulong for QWord,
/// a string array for MultiString, and a byte array for Binary. Absent state ignores Kind and requires a null Value.</remarks>
public sealed record WindowsRegistryValue(WindowsRegistryHive Hive, WindowsRegistryView View, string KeyPath,
    string ValueName, WindowsRegistryValueKind Kind = WindowsRegistryValueKind.String, object? Value = null,
    WindowsResourceState State = WindowsResourceState.Present);

public static class WindowsRegistryExtensions
{
    /// <summary>Ensures a registry value has the specified type and data or is absent.</summary>
    /// <remarks>Creates missing keys when setting a value. Removing a value preserves the key.
    /// CurrentUser identifies the account running the target PowerShell session.</remarks>
    public static ValueRef<ChangeResult> EnsureRegistryValue(this StepBuilder s, WindowsRegistryValue spec, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(spec);
        WindowsResourceScript.ValidateState(spec.State);
        if (!Enum.IsDefined(spec.Hive) || !Enum.IsDefined(spec.View) || !Enum.IsDefined(spec.Kind))
            throw new ArgumentOutOfRangeException(nameof(spec), "Unknown registry hive, view, or kind.");
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.KeyPath);
        if (spec.KeyPath.Any(char.IsControl) || spec.KeyPath.Split('\\').Any(segment => string.IsNullOrWhiteSpace(segment) || segment.Length > 255))
            throw new ArgumentException("Expected a relative registry key path with nonblank segments.", nameof(spec));
        ArgumentNullException.ThrowIfNull(spec.ValueName);
        if (spec.ValueName.Length > 16383 || spec.ValueName.Any(char.IsControl))
            throw new ArgumentException("Expected a registry value name of at most 16383 characters without control characters.", nameof(spec));

        var present = spec.State == WindowsResourceState.Present;
        if (!present && spec.Value is not null)
            throw new ArgumentException("Registry data requires Present state.", nameof(spec));

        var setup = $$"""
            $base = $null
            $path = {{WindowsResourceScript.Literal(spec.KeyPath)}}
            $name = {{WindowsResourceScript.Literal(spec.ValueName)}}
            $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey(
                [Microsoft.Win32.RegistryHive]::{{spec.Hive}}, [Microsoft.Win32.RegistryView]::{{spec.View}})
            """;
        var matches = present ? $$"""
            if (-not $exists -or $key.GetValueKind($name) -ne [Microsoft.Win32.RegistryValueKind]::{{spec.Kind}}) { return $false }
            $actual = $key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
            {{Comparison(spec.Kind)}}
            """ : "return (-not $exists)";
        if (present)
            setup = "$desired = " + Data(spec) + "\n" + setup;

        setup += "\n" + $$"""
            function Test-State {
                $key = $base.OpenSubKey($path)
                try {
                    $exists = $false
                    if ($null -ne $key) {
                        foreach ($valueName in $key.GetValueNames()) {
                            if ([string]::Equals($valueName, $name, [StringComparison]::OrdinalIgnoreCase)) {
                                $exists = $true
                                break
                            }
                        }
                    }
                    {{matches}}
                } finally {
                    if ($null -ne $key) { $key.Dispose() }
                }
            }
            """;
        var mutation = present ? $$"""
            $key = $base.CreateSubKey($path)
            try { $key.SetValue($name, $desired, [Microsoft.Win32.RegistryValueKind]::{{spec.Kind}}) }
            finally { $key.Dispose() }
            """ : """
            $key = $base.OpenSubKey($path, $true)
            if ($null -ne $key) {
                try { $key.DeleteValue($name, $false) }
                finally { $key.Dispose() }
            }
            """;

        var details = new Dictionary<string, string>
        {
            ["hive"] = spec.Hive.ToString(),
            ["view"] = spec.View.ToString(),
            ["keyPath"] = spec.KeyPath,
            ["valueName"] = spec.ValueName,
            ["state"] = present ? "present" : "absent"
        };
        if (present)
            details["valueKind"] = spec.Kind.ToString();

        return WindowsResourceScript.Reconcile(s, "win-registry-value",
            name ?? $"Ensure registry value {spec.Hive}\\{spec.KeyPath} [{spec.ValueName}] {spec.State}",
            details, setup, mutation, "if ($null -ne $base) { $base.Dispose() }",
            probeScope: WindowsResourceScript.LiveStateProbe);
    }

    private static string Comparison(WindowsRegistryValueKind kind) => kind switch
    {
        WindowsRegistryValueKind.Binary => "return ([Convert]::ToBase64String($actual) -ceq [Convert]::ToBase64String($desired))",
        WindowsRegistryValueKind.MultiString => """
            if ($actual.Length -ne $desired.Length) { return $false }
            for ($i = 0; $i -lt $desired.Length; $i++) {
                if (-not [string]::Equals($actual[$i], $desired[$i], [StringComparison]::Ordinal)) { return $false }
            }
            return $true
            """,
        WindowsRegistryValueKind.String or WindowsRegistryValueKind.ExpandString =>
            "return [string]::Equals($actual, $desired, [StringComparison]::Ordinal)",
        _ => "return ($actual -eq $desired)"
    };

    private static string Data(WindowsRegistryValue spec) => (spec.Kind, spec.Value) switch
    {
        (WindowsRegistryValueKind.String or WindowsRegistryValueKind.ExpandString, string value) when !value.Contains('\0') =>
            WindowsResourceScript.Literal(value),
        (WindowsRegistryValueKind.DWord, int value) => DWord(value),
        (WindowsRegistryValueKind.DWord, uint value) => DWord(unchecked((int)value)),
        (WindowsRegistryValueKind.QWord, long value) => QWord(value),
        (WindowsRegistryValueKind.QWord, ulong value) => QWord(unchecked((long)value)),
        (WindowsRegistryValueKind.MultiString, string[] values) when values.All(value => !string.IsNullOrEmpty(value) && !value.Contains('\0')) =>
            "[string[]]@(" + string.Join(", ", values.Select(WindowsResourceScript.Literal)) + ")",
        (WindowsRegistryValueKind.Binary, byte[] value) =>
            $"[Convert]::FromBase64String('{Convert.ToBase64String(value)}')",
        _ => throw new ArgumentException("Registry data does not match the specified kind.", nameof(spec))
    };

    private static string DWord(int value) => $"[int]'{value.ToString(CultureInfo.InvariantCulture)}'";
    private static string QWord(long value) => $"[long]'{value.ToString(CultureInfo.InvariantCulture)}'";
}

internal static class WindowsResourceScript
{
    // The live Windows APIs do not read a target file supplied by the pipeline.
    internal static ReconcileProbeScope LiveStateProbe { get; } = new();

    internal static void ValidateState(WindowsResourceState state)
    {
        if (!Enum.IsDefined(state))
            throw new ArgumentOutOfRangeException(nameof(state));
    }

    internal static ValueRef<ChangeResult> Reconcile(StepBuilder step, string kind, string name,
        IReadOnlyDictionary<string, string> details, string setup, string mutation, string cleanup = "",
        ReconcileProbeScope? probeScope = null)
    {
        var probe = Script(setup, "if (Test-State) { 'converged' } else { 'drift' }", cleanup);
        var apply = Script(setup, $$"""
            if (Test-State) { 'unchanged' }
            else {
                {{mutation}}
                if (-not (Test-State)) { throw 'Windows resource verification failed.' }
                'changed'
            }
            """, cleanup);

        return step.Reconcile<bool>(
            kind: kind,
            name: name,
            inspectionDetails: details,
            probe: step.Platform.Windows(probe),
            decide: (result, _) => ReadOutput(result) switch
            {
                "converged" => new ReconcilePlan<bool>(false, false, "Windows resource is in the requested state."),
                "drift" => new ReconcilePlan<bool>(true, true, "Reconcile Windows resource."),
                _ => throw new InvalidOperationException("Unexpected Windows resource probe output.")
            },
            apply: (_, _) => apply,
            result: result => ReadOutput(result) switch
            {
                "changed" => new ChangeResult(true),
                "unchanged" => new ChangeResult(false),
                _ => throw new InvalidOperationException("Unexpected Windows resource mutation output.")
            },
            probeScope: probeScope);
    }

    private static ShellCommand Script(string setup, string body, string cleanup) => new($$"""
        & {
            $ErrorActionPreference = 'Stop'
            $WarningPreference = 'SilentlyContinue'
            $ProgressPreference = 'SilentlyContinue'
            $InformationPreference = 'SilentlyContinue'
            $VerbosePreference = 'SilentlyContinue'
            $DebugPreference = 'SilentlyContinue'
            $WhatIfPreference = $false
            $ConfirmPreference = 'None'
            try {
                {{setup}}
                {{body}}
            } finally {
                {{cleanup}}
            }
            $global:LASTEXITCODE = 0
        }
        """);

    private static string ReadOutput(CommandResult result)
    {
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.StandardError))
            throw new InvalidOperationException($"Windows resource command failed (exit code {result.ExitCode}).");
        return result.StandardOutput.EndsWith("\r\n", StringComparison.Ordinal) ? result.StandardOutput[..^2]
            : result.StandardOutput.EndsWith('\n') ? result.StandardOutput[..^1]
            : result.StandardOutput;
    }

    internal static string Literal(string value)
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
