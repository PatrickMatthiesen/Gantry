# Manage RPM packages with DNF

Reference `Gantry.Modules.Dnf` at the same version as Gantry in your project and import `Gantry.Modules.Dnf`. The module uses the target's `rpm` and `dnf` commands on Linux. It supports the DNF 4 and DNF5 command interfaces, including systems where `dnf` runs DNF5. Enable `elevate: true` for SSH targets that require root for package transactions.

```csharp
using Gantry.Modules.Dnf;

// In a pipeline or target scope.
scope.EnsureDnfPackages(["curl", "ca-certificates"]);
var nginx = scope.EnsureDnfPackage("nginx", DnfPackageState.Latest);
scope.EnsureDnfPackage("old-agent", DnfPackageState.Absent);
scope.EnsureDnfPackage("example-agent", version: "1:2.4.0-3.el9");
scope.EnsureDnfPackages(new Dictionary<string, string>
{
    ["example-cli"] = "2.4.0-3.el9",
    ["example-libs"] = "2.4.0-3.el9"
});
```

| State | Behavior |
| --- | --- |
| `Present` | Accepts any installed version unless you supply an exact version. Installs the package if needed. |
| `Present` with an exact version | Requires `[epoch:]version-release`. An omitted epoch means zero. DNF can upgrade or downgrade a package to that version when it is available. Pins apply each time Gantry runs the step. DNF's install-only policy can retain other versions of the same package. |
| `Latest` | Installs a missing package and upgrades an installed package when DNF reports a newer RPM with the same name. An installed RPM newer than the repository's versions already satisfies this state. |
| `Absent` | Removes installed versions of the named package across architectures. DNF can remove packages that depend on the requested RPMs. Gantry disables removal of unused dependencies as part of this transaction. |

Supply literal binary RPM names. Repository groups, module streams, file paths, URLs, wildcard patterns and virtual provides cannot be used as package selectors. New installs resolve native or `noarch` RPMs and prefer native when both match. `Latest` and exact versions require native or `noarch` packages. Manage foreign-architecture upgrades and pins outside this module.

Plan reads the RPM database. For `Latest`, it also reads DNF's local metadata with `--cacheonly`. Plan does not refresh repository metadata or run a package transaction. Populate the cache through your normal DNF workflow if the target has no usable metadata. A stale cache can hide newer RPMs until the cache is refreshed. Plan can report an install is needed before package availability or dependency solvability is known.

Apply probes again. With drift, it resolves concrete RPMs before one DNF transaction. Repository queries during a changed apply follow DNF's normal metadata expiration policy. DNF uses the configured repositories, package signing policy and dependency solver. An unavailable RPM, a failed transaction or a package that still fails the requested state check causes the step to fail.

Use the returned `ValueRef<ChangeResult>` for downstream change triggers such as `restartOnChange: [nginx]`. It reports a change when the installed identities of requested RPMs differ across a successful apply. Repository metadata and changes to other packages do not count toward that result.

See the [DNF 4 command reference](https://dnf.readthedocs.io/en/latest/command_ref.html), the [DNF5 command reference](https://dnf5.readthedocs.io/en/latest/dnf5.8.html), and the [RPM version format](https://rpm.org/docs/6.0.x/man/rpm-version.7).
