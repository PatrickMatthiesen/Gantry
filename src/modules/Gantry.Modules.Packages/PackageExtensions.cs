using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Modules.Apt;
using Gantry.Modules.Dnf;
using Gantry.Modules.Windows;

namespace Gantry.Modules.Packages;

public static class PackageExtensions
{
    private const string Kind = "packages";
    private const string PackageSelectionHint =
        "Check that packageManager is 'apt' or 'dnf' on Linux or 'winget' on Windows, and that each package has a valid name for that manager.";
    private const string LagSelectionHint = PackageSelectionHint +
        " Check that the release history for that manager has a version that meets the lag policy.";

    /// <summary>Ensures a package by the same name on each supported package manager.</summary>
    public static ValueRef<ChangeResult> EnsurePackage(
        this StepBuilder builder, string package, PackageState state = PackageState.Present, string? name = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(package);
        return builder.EnsurePackage(new PackageSpec(package), state, name);
    }

    /// <summary>Ensures a package using the name mapped to the target's package manager.</summary>
    public static ValueRef<ChangeResult> EnsurePackage(
        this StepBuilder builder, PackageSpec package, PackageState state = PackageState.Present, string? name = null) =>
        builder.EnsurePackages([package], state, name);

    /// <summary>Ensures several packages by their common names in one reconciliation.</summary>
    public static ValueRef<ChangeResult> EnsurePackages(
        this StepBuilder builder, IEnumerable<string> packages, PackageState state = PackageState.Present, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(packages);
        return builder.EnsurePackages(packages.Select(package => new PackageSpec(package)), state, name);
    }

    /// <summary>Ensures several mapped packages in one reconciliation on each target.</summary>
    public static ValueRef<ChangeResult> EnsurePackages(
        this StepBuilder builder, IEnumerable<PackageSpec> packages, PackageState state = PackageState.Present,
        string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(packages);
        var (aptState, dnfState, winGetState) = state switch
        {
            PackageState.Present => (AptPackageState.Present, DnfPackageState.Present, WinGetPackageState.Present),
            PackageState.Absent => (AptPackageState.Absent, DnfPackageState.Absent, WinGetPackageState.Absent),
            PackageState.Latest => (AptPackageState.UpgradeOnly, DnfPackageState.Latest, WinGetPackageState.Latest),
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };

        var specs = packages.ToArray();
        if (specs.Length == 0)
            throw new ArgumentException("At least one package is required.", nameof(packages));
        var names = specs.Select(ResolveNames).ToArray();
        var apt = names.Select(package => package.Apt).OfType<string>().ToArray();
        var dnf = names.Select(package => package.Dnf).OfType<string>().ToArray();
        var winGet = names.Select(package => package.WinGet).OfType<string>().ToArray();
        var variants = new Dictionary<string, Action<StepBuilder>>(StringComparer.Ordinal);
        if (apt.Length == specs.Length)
            variants.Add("apt", variant => variant.EnsureAptPackages(apt, aptState));
        if (dnf.Length == specs.Length)
            variants.Add("dnf", variant => variant.EnsureDnfPackages(dnf, dnfState));
        if (winGet.Length == specs.Length)
            variants.Add("winget", variant => variant.EnsureWinGetPackages(winGet, winGetState));

        name ??= $"Ensure packages {state}: {string.Join(", ", specs.Select(DisplayName))}";
        return builder.ReconcileByTarget(Kind, name, variants, target => target.PackageManager, PackageSelectionHint);
    }

    /// <summary>Pins a package to the version selected from the solution's release lists.</summary>
    /// <remarks>The selection runs at graph construction. APT and DNF may downgrade to an exact pin.</remarks>
    public static ValueRef<ChangeResult> EnsurePackage(
        this StepBuilder builder, PackageSpec package, PackageLag lag, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var (apt, dnf, winGet) = ResolveNames(package);
        ArgumentNullException.ThrowIfNull(lag);
        if (lag.VersionsBehind is < 0 || lag.MinimumAge < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lag), "Version offset and minimum age must be nonnegative.");
        if (lag.VersionsBehind is null && lag.MinimumAge is null)
            throw new ArgumentException("Specify a version offset or a minimum age.", nameof(lag));

        var asOf = lag.AsOfUtc ?? DateTimeOffset.UtcNow;
        if (asOf.Offset != TimeSpan.Zero)
            throw new ArgumentException("The reference time must be in UTC.", nameof(lag));

        var aptVersion = SelectVersion(lag.Apt, lag, asOf, (version, parameter) =>
        {
            AptPackageExtensions.ValidateVersion(version, parameter);
            return version;
        });
        var dnfVersion = SelectVersion(lag.Dnf, lag, asOf, DnfPackageExtensions.ValidateVersion);
        var winGetVersion = SelectVersion(lag.WinGet, lag, asOf, WinGetPackageExtensions.ValidateVersion);
        var variants = new Dictionary<string, Action<StepBuilder>>(StringComparer.Ordinal);
        if (apt is not null && aptVersion is not null)
            variants.Add("apt", variant => variant.EnsureAptPackage(apt, version: aptVersion));
        if (dnf is not null && dnfVersion is not null)
            variants.Add("dnf", variant => variant.EnsureDnfPackage(dnf, version: dnfVersion));
        if (winGet is not null && winGetVersion is not null)
            variants.Add("winget", variant => variant.EnsureWinGetPackage(winGet, version: winGetVersion));

        return builder.ReconcileByTarget(Kind, name ?? $"Pin package {DisplayName(package)}",
            variants, target => target.PackageManager, LagSelectionHint);
    }

    private static string? SelectVersion(
        IReadOnlyList<PackageRelease>? releases, PackageLag lag, DateTimeOffset asOf,
        Func<string, string, string> normalizeVersion)
    {
        if (releases is null)
            return null;

        var versions = new HashSet<string>(StringComparer.Ordinal);
        var offset = lag.VersionsBehind ?? 0;
        DateTimeOffset? previousPublication = null;
        string? selected = null;
        for (var index = 0; index < releases.Count; index++)
        {
            var release = releases[index] ?? throw new ArgumentException("A release entry cannot be null.", nameof(lag));
            var version = normalizeVersion(release.Version, nameof(lag));
            if (!versions.Add(version))
                throw new ArgumentException($"The release list contains duplicate version '{version}'.", nameof(lag));
            if (release.PublishedAtUtc is { } published && published.Offset != TimeSpan.Zero)
                throw new ArgumentException("Publication dates must be in UTC.", nameof(lag));

            var meetsMinimumAge = true;
            if (lag.MinimumAge is { } minimumAge)
            {
                var publication = release.PublishedAtUtc ?? throw new ArgumentException(
                    "Every release needs a UTC publication date when setting a minimum age.", nameof(lag));
                if (publication > previousPublication)
                    throw new ArgumentException("Publication dates must be ordered newest first when setting a minimum age.", nameof(lag));
                previousPublication = publication;
                meetsMinimumAge = asOf - publication >= minimumAge;
            }

            if (selected is null && index >= offset && meetsMinimumAge)
                selected = version;
        }

        return selected;
    }

    private static (string? Apt, string? Dnf, string? WinGet) ResolveNames(PackageSpec package)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (package.Name is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(package.Name, nameof(package));

        var apt = ResolveName(package.Apt, "APT", AptPackageExtensions.IsValidPackageName);
        var dnf = ResolveName(package.Dnf, "DNF", DnfPackageExtensions.IsValidPackageName);
        var winGet = ResolveName(package.WinGet, "WinGet", WinGetPackageExtensions.IsValidPackageName);
        if (apt is null && dnf is null && winGet is null)
            throw new ArgumentException("Provide a package name valid for at least one package manager.", nameof(package));

        return (apt, dnf, winGet);

        string? ResolveName(string? nameOverride, string manager, Func<string?, bool> isValid)
        {
            if (nameOverride is null)
                return isValid(package.Name) ? package.Name : null;
            if (!isValid(nameOverride))
                throw new ArgumentException($"The {manager} package override must be a valid package name for that manager.", nameof(package));
            return nameOverride;
        }
    }

    private static string DisplayName(PackageSpec package) => package.Name ?? package.Apt ?? package.Dnf ?? package.WinGet!;
}
