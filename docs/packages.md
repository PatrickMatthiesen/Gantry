# Manage packages across Linux and Windows

`Gantry.Modules.Packages` is an optional NuGet package available in Gantry 0.6.0. Use the same version for the CLI, `Gantry.Host`, and any Gantry packages your solution references. From a file-based solution, run:

```sh
gantry add package Gantry.Modules.Packages --version 0.6.0
```

In an SDK-style project, add a `PackageReference` for `Gantry.Modules.Packages` at version `0.6.0`. The package brings in the APT, DNF, and Windows modules.

On Windows, the session account needs WinGet 1.30 or later, App Installer registration, an initialized `winget` source, and any required agreements prepared. Disable automatic source refresh by setting `source.autoUpdateIntervalInMinutes` to `0` for that account. Gantry never accepts source or package agreements automatically. Enable `LoadUserProfile` for WinRM sessions that run WinGet. See [WinGet package management](../README.md#winget-package-management).

## Set the package manager per target

Set `packageManager: apt` or `packageManager: dnf` on Linux targets and `packageManager: winget` on Windows targets. The portable helpers use that inventory policy to select the package manager. The targets can share a group and run the same package steps.

```yaml
targets:
  - id: debian-01
    address: 192.0.2.10
    os: linux
    groups: [workstations]
    packageManager: apt
  - id: rocky-01
    address: 192.0.2.11
    os: linux
    groups: [workstations]
    packageManager: dnf
  - id: windows-01
    address: 192.0.2.12
    os: windows
    groups: [workstations]
    packageManager: winget
```

In a per-host YAML file, include the target's `id` alongside `packageManager` to set the policy. A file with only `packageManager` and other custom variables keeps its existing meaning as a host variable map. Those variables do not select a provider.

Run `gantry show <pipeline>` to see the effective manager for each target. Run `gantry check <pipeline> --explain` to trace it to the inventory file and layer that supplied the value.

`gantry check` validates the package manager selection and mapping for targets that reach a portable package step without connecting to them. Supply `packageManager` and a compatible package mapping for each of those targets. See [target selectors](selectors.md#select-or-branch-by-operating-system).

## Install, upgrade, or remove packages

```csharp
using Gantry.Core.Ir;
using Gantry.Modules.Packages;

pipeline.Scope(new GroupSelector("workstations"), scope =>
{
    scope.ElevatedSession("Manage packages", root =>
    {
        root.EnsurePackage(new PackageSpec(Apt: "git", Dnf: "git", WinGet: "Git.Git"));
    });
});
```

`EnsurePackage` takes a package name or a `PackageSpec`. Use `Name` for a shared name. Use `Apt`, `Dnf` or `WinGet` to specify the name for a particular package manager. Each target needs a name valid for its package manager. For WinGet, use an exact package ID from the `winget` source. `EnsurePackages` takes a batch of names or specs and applies a shared state.

- `PackageState.Present` is the default. It installs a missing package and accepts any installed version.
- `PackageState.Latest` installs a missing package or upgrades it when the package manager finds a newer version. It never downgrades the requested package.
- `PackageState.Absent` removes the package if installed.

For an installed WinGet package, `Absent`, `Latest`, and exact pins require WinGet to report a known installed version. `Present` without a pin accepts `Unknown`. Each WinGet install, upgrade, or uninstall invocation times out after 10 minutes. A separate installer or uninstaller process may continue running. Check the process and package state before retrying.

On Linux, use the shared operations for native or architecture-independent packages. APT checks the native architecture and `all`. DNF accepts any installed architecture for `Present` and **removes all installed architectures** for `Absent`. DNF rejects a foreign architecture for `Latest` and exact pins. The native APT helper's `AptPackageState.Latest` follows APT's cached candidate, which can be a downgrade under APT pinning. See [APT package management](../README.md#apt-package-management) and [DNF package management](dnf.md).

Use `ElevatedSession` when a package operation needs root or Administrator permissions. On Windows, the session account must already have Administrator elevation for this block. Use `elevate: true` for a target that needs elevation throughout the pipeline. See [scoped elevation](elevation.md).

## Install an older release by rank or age

Call `EnsurePackage(PackageSpec, PackageLag)` with the release list for each provider in the scope. Supply distinct releases from a trusted source in newest-first order. Use full native package versions, including any epoch and distribution release suffix. When you set `MinimumAge`, supply a UTC publication date for every entry. Package repositories may drop older versions and do not guarantee a complete or dated history. Gantry selects from the lists you supply.

The selected version is an exact requirement. APT and DNF can downgrade a newer installed package. If a WinGet target needs a downgrade to meet the requirement, apply fails. DNF can retain several versions of an install-only package such as a kernel. The requirement succeeds if the selected version is present, even when a newer version remains installed. It does not select the kernel that boots.

The examples use a hypothetical vendor package published as a Debian package, an RPM and a WinGet package. Replace the sample versions and dates with records for your repositories. Use either policy inside the `ElevatedSession` in the previous example.

```csharp
using System;
using Gantry.Modules.Packages;

var agent = new PackageSpec(Name: "example-agent", WinGet: "Example.Agent");
PackageRelease[] apt =
[
    new("2.8.1-1", new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero)),
    new("2.8.0-1", new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero)),
    new("2.7.4-1", new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero))
];
PackageRelease[] dnf =
[
    new("2.8.1-1.el9", new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero)),
    new("2.8.0-1.el9", new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero)),
    new("2.7.4-1.el9", new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero))
];
PackageRelease[] winget =
[
    new("2.8.1", new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero)),
    new("2.8.0", new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero)),
    new("2.7.4", new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero))
];

// Select 2.8.0-1 on APT, 2.8.0-1.el9 on DNF and 2.8.0 on WinGet.
root.EnsurePackage(agent, new PackageLag(VersionsBehind: 1, Apt: apt, Dnf: dnf, WinGet: winget));
```

To select by age, replace that call with the one below. As of December 20, the policy selects `2.7.4-1` on APT, `2.7.4-1.el9` on DNF and `2.7.4` on WinGet.

```csharp
root.EnsurePackage(agent, new PackageLag(
    MinimumAge: TimeSpan.FromDays(10),
    Apt: apt,
    Dnf: dnf,
    WinGet: winget,
    AsOfUtc: new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero)));
```

If you set both `VersionsBehind` and `MinimumAge`, Gantry starts at the specified offset and selects the first entry old enough to qualify. For age policies, put releases in descending order of publication time. Equal timestamps are valid. Gantry rejects a newer date after an older one. For rank alone, the order you supply determines the result.

If you omit `AsOfUtc`, Gantry uses the current UTC time when it builds the pipeline. Separate `gantry plan` and `gantry apply` commands can select different versions if a release reaches the minimum age between commands. Use the same `AsOfUtc` and release lists for both commands to reproduce a reviewed selection. Interactive `gantry apply` uses one selection for its own approval screen and execution.

Gantry checks the requirement each time it runs the step. It does not configure an APT hold or a DNF version lock. `gantry check` fails if a target's provider has no eligible release. If the target needs the selected version and the package manager cannot install it, apply fails. Keep the selected versions available in the configured repositories. Review the intended version in `gantry plan` before applying a lag policy.

The plan and interactive approval screen show exact versions for both portable and native package steps, even when an earlier change defers the probe or the decision summary is too long. In JSON plans, read `reconcileDetails` for the full list and any version warnings. Gantry omits this field when redaction suppresses the details.
