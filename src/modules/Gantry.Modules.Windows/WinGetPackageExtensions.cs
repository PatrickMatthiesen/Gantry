using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Modules.Windows;

/// <summary>The desired state of a package from the WinGet community source.</summary>
public enum WinGetPackageState
{
    Present,
    Latest,
    Absent
}

public static class WinGetPackageExtensions
{
    private const string BeforeMarker = "gantry-winget-before";
    private const string AfterMarker = "gantry-winget-after";
    private const string VersionPattern = @"\A[A-Za-z0-9][A-Za-z0-9._+~-]{0,127}\z";
    private const int MutationTimeoutExitCode = 124;
    private const int UnsupportedVersionExitCode = 65539;
    private static readonly ImmutableDictionary<int, string> ApplyFailureHints = ImmutableDictionary<int, string>.Empty
        .Add(MutationTimeoutExitCode, "WinGet timed out. An installer may still be running. Verify installer and package state before retrying.")
        .Add(UnsupportedVersionExitCode, "WinGet could not apply the requested version through a supported upgrade. Review the installed and requested versions before changing the version manually.");
    private static readonly Regex PackageId = new(@"\A[A-Za-z0-9][A-Za-z0-9_+-]{0,31}(?:\.[A-Za-z0-9][A-Za-z0-9_+-]{0,31}){1,7}\z");
    private static readonly Regex Version = new(VersionPattern);

    /// <summary>Ensures a community-source package by exact ID, optionally at an exact version.</summary>
    /// <remarks>
    /// The session account needs a registered WinGet executable, an initialized winget source with
    /// agreements already handled, and source.autoUpdateIntervalInMinutes set to 0 for read-only plans.
    /// WinGet must support the --output-locale and --no-progress options. Exact versions can install or upgrade.
    /// A downgrade requires manual intervention.
    /// </remarks>
    public static ValueRef<ChangeResult> EnsureWinGetPackage(
        this StepBuilder builder, string package, WinGetPackageState state = WinGetPackageState.Present,
        string? version = null, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ValidatePackage(package, nameof(package));
        if (version is not null && state != WinGetPackageState.Present)
            throw new ArgumentException("An exact version requires Present state.", nameof(version));

        return Ensure(builder, [package], state, version is null ? null : ValidateVersion(version, nameof(version)), name);
    }

    /// <summary>Ensures several exact community-source package IDs in one reconciliation.</summary>
    /// <remarks>Each package change runs separately. The session account has the same prerequisites as the single-package operation.</remarks>
    public static ValueRef<ChangeResult> EnsureWinGetPackages(
        this StepBuilder builder, IEnumerable<string> packages, WinGetPackageState state = WinGetPackageState.Present,
        string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(packages);
        var ids = packages.Select(id =>
        {
            ValidatePackage(id, nameof(packages));
            return id;
        }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return Ensure(builder, ids, state, null, name);
    }

    internal static bool IsValidPackageName(string? package) =>
        package is { Length: <= 128 } && PackageId.IsMatch(package);

    internal static string ValidateVersion(string version, string parameter)
    {
        if (version is null || !Version.IsMatch(version) || IsUnknown(version))
            throw new ArgumentException("Use an exact WinGet package version without spaces or shell punctuation.", parameter);
        return version;
    }

    private static void ValidatePackage(string package, string parameter)
    {
        if (!IsValidPackageName(package))
            throw new ArgumentException("Use an exact WinGet package ID such as '7zip.7zip'.", parameter);
    }

    private static ValueRef<ChangeResult> Ensure(
        StepBuilder builder, string[] packages, WinGetPackageState state, string? version, string? name)
    {
        if (!Enum.IsDefined(state))
            throw new ArgumentOutOfRangeException(nameof(state));
        if (packages.Length == 0)
            throw new ArgumentException("At least one package is required.", nameof(packages));

        var packageNames = string.Join(", ", packages);
        var inspectionDetails = new Dictionary<string, string>
        {
            ["packages"] = packageNames,
            ["state"] = state.ToString().ToLowerInvariant()
        };
        if (version is not null)
            inspectionDetails.Add("exactVersions", $"{packages[0]}={version}");

        return builder.Reconcile<PackageRow[]>(
            kind: "winget",
            name: name ?? $"Ensure WinGet packages {state}: {packageNames}",
            planDetails: version is null ? null : $"WinGet exact version: {packages[0]}={version}. Applying an exact version requires a fresh install or a supported upgrade.",
            inspectionDetails: inspectionDetails,
            probe: PlatformProfile<ShellCommand>.WindowsOnly(CreateCommand(
                packages, state, version, $"Write-Snapshot '{BeforeMarker}' @(Read-Snapshot)", apply: false)),
            decide: (result, _) => Decide(packages, state, version, result),
            apply: (rows, _) => CreateCommand(packages, state, version, BuildApply(rows), apply: true),
            result: result => ApplyResult(packages, state, version, result),
            probeScope: WindowsResourceScript.LiveStateProbe);
    }

    private static ReconcilePlan<PackageRow[]> Decide(
        string[] packages, WinGetPackageState state, string? version, CommandResult result)
    {
        var lines = OutputLines(result, "probe");
        if (lines[0] != BeforeMarker)
            throw new InvalidOperationException("The WinGet probe returned an invalid snapshot.");

        var rows = ParseSnapshot(packages, state, lines[1..]);
        var pending = DriftingPackages(rows, state, version);
        var summary = pending.Length == 0
            ? "WinGet packages already match the desired state."
            : $"WinGet packages requiring {state}: {string.Join(", ", pending)}.";
        return new ReconcilePlan<PackageRow[]>(pending.Length != 0, rows, summary);
    }

    private static ChangeResult ApplyResult(
        string[] packages, WinGetPackageState state, string? version, CommandResult result)
    {
        var lines = OutputLines(result, "apply");
        var afterIndex = Array.IndexOf(lines, AfterMarker);
        if (lines[0] != BeforeMarker || afterIndex < 1)
            throw new InvalidOperationException("WinGet apply returned invalid package snapshots.");

        var before = ParseSnapshot(packages, state, lines[1..afterIndex]);
        var after = ParseSnapshot(packages, state, lines[(afterIndex + 1)..]);
        var pending = DriftingPackages(after, state, version);
        if (pending.Length != 0)
            throw new InvalidOperationException($"WinGet packages did not reach the desired state: {string.Join(", ", pending)}.");

        return new ChangeResult(!before.Select(row => row.Installed).SequenceEqual(after.Select(row => row.Installed)));
    }

    private static string[] OutputLines(CommandResult result, string operation)
    {
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.StandardError))
        {
            var detail = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
            throw new InvalidOperationException($"WinGet package {operation} failed (exit {result.ExitCode}). {detail.Trim()}");
        }

        return result.StandardOutput.TrimEnd('\r', '\n').Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
    }

    private static PackageRow[] ParseSnapshot(string[] packages, WinGetPackageState state, string[] lines)
    {
        if (lines.Length != packages.Length)
            throw new InvalidOperationException("WinGet returned an incomplete or ambiguous package snapshot.");

        return lines.Select((line, index) =>
        {
            var fields = line.Split('\t');
            if (fields.Length != 3 || fields[0] != packages[index] ||
                (fields[1].Length > 0 && !Version.IsMatch(fields[1])) ||
                (fields[2].Length > 0 && (state != WinGetPackageState.Latest || fields[1].Length == 0 ||
                    !Version.IsMatch(fields[2]) || IsUnknown(fields[2]) || fields[1] == fields[2])))
                throw new InvalidOperationException($"WinGet returned an invalid package record for {packages[index]}.");

            return new PackageRow(fields[0], fields[1], fields[2]);
        }).ToArray();
    }

    private static bool IsUnknown(string version) => string.Equals(version, "Unknown", StringComparison.OrdinalIgnoreCase);

    private static string[] DriftingPackages(PackageRow[] rows, WinGetPackageState state, string? version) =>
        rows.Where(row => state switch
        {
            WinGetPackageState.Present => row.Installed.Length == 0 || (version is not null && row.Installed != version),
            WinGetPackageState.Latest => row.Installed.Length == 0 || row.Available.Length != 0,
            WinGetPackageState.Absent => row.Installed.Length != 0,
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        }).Select(row => row.Id).ToArray();

    private static ShellCommand CreateCommand(
        string[] packages, WinGetPackageState state, string? version, string body, bool apply)
    {
        // Windows transports stream the script to PowerShell. Each native invocation gets one bounded ID.
        var ids = string.Join(", ", packages.Select(id => $"'{id}'"));
        var script = $$"""
            & {
              $ErrorActionPreference = 'Stop'
              $packageIds = @({{ids}})
              $desired = '{{state}}'
              $pin = '{{version}}'
              $versionPattern = '{{VersionPattern}}'
              $mutationTimeoutExitCode = {{MutationTimeoutExitCode}}
              $unsupportedVersionExitCode = {{UnsupportedVersionExitCode}}
              try {
                {{WinGetPackageScript.Snapshot}}
                {{body}}
              } catch {
                [Console]::Error.WriteLine($_.Exception.Message)
                $global:LASTEXITCODE = 1
              }
            }
            """;

        // Each inventory can contain two list calls per ID. An apply can read three inventories
        // and gives each installer or uninstaller up to 10 minutes.
        var inventorySeconds = 46.0 * packages.Length * (state == WinGetPackageState.Latest ? 2 : 1);
        var timeout = apply ? 20 + 3 * inventorySeconds + 616.0 * packages.Length : 20 + inventorySeconds;
        return new ShellCommand(script.ReplaceLineEndings("\n"), Timeout: TimeSpan.FromSeconds(timeout))
        {
            PreserveShellState = false,
            ReconcileFailureHints = apply ? ApplyFailureHints : null
        };
    }

    private static string BuildApply(PackageRow[] rows)
    {
        // ParseSnapshot already restricted each interpolated field to its literal token format.
        var observed = string.Join(", ", rows.Select(row => $"'{row.Installed}/{row.Available}'"));
        return $$"""
            $observed = @({{observed}})
            {{WinGetPackageScript.Apply}}
            Write-Snapshot '{{BeforeMarker}}' $before
            Write-Snapshot '{{AfterMarker}}' @(Read-Snapshot)
            """;
    }

    private sealed record PackageRow(string Id, string Installed, string Available);
}
