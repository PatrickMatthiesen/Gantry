namespace Gantry.Modules.Packages;

/// <summary>The desired state of a package on its target.</summary>
public enum PackageState
{
    /// <summary>Installs a missing package. DNF accepts any installed architecture.</summary>
    Present,
    /// <summary>Removes the package. DNF removes all architectures. APT checks native and architecture-independent packages.</summary>
    Absent,
    /// <summary>Installs a missing package or upgrades an installed one.</summary>
    Latest
}

/// <summary>Maps a package to its native name for each supported package manager.</summary>
/// <remarks>Each manager uses its override when supplied and otherwise uses Name if it is valid for that manager. Omitting Name limits the package to the supplied overrides.</remarks>
public sealed record PackageSpec(string? Name = null, string? Apt = null, string? Dnf = null, string? WinGet = null);

/// <summary>A full native version ID and its optional UTC publication date.</summary>
public sealed record PackageRelease(string Version, DateTimeOffset? PublishedAtUtc = null);

/// <summary>Chooses an exact version from release lists supplied by the solution.</summary>
/// <remarks>
/// Supply distinct full version IDs newest first for each manager. With <see cref="MinimumAge"/>, each release
/// needs a UTC publication date, and those dates must be ordered newest first. Equal dates are allowed.
/// With only <see cref="VersionsBehind"/>, the release order is the order supplied by the caller.
/// <see cref="AsOfUtc"/> defaults to the current UTC time at graph construction. Use the same explicit UTC
/// reference time for separate plan and apply runs to keep the age cutoff fixed.
/// The first release at or after the VersionsBehind offset that meets MinimumAge is pinned.
/// APT and DNF may downgrade to an exact pin. WinGet requires a fresh install or a supported upgrade
/// when the installed version differs. A target requires a listed version that meets the policy.
/// DNF install-only packages can retain other versions alongside the selected version.
/// </remarks>
public sealed record PackageLag(
    int? VersionsBehind = null,
    TimeSpan? MinimumAge = null,
    IReadOnlyList<PackageRelease>? Apt = null,
    IReadOnlyList<PackageRelease>? Dnf = null,
    DateTimeOffset? AsOfUtc = null,
    IReadOnlyList<PackageRelease>? WinGet = null);
