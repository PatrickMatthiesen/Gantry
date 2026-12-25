# Portable maintenance helpers

Use Gantry 0.7.0. Copy `PortableMaintenance.cs` into your solution. Include it with `#:include PortableMaintenance.cs` in a file-based host or compile it as part of your SDK-style project. The helper class belongs to your solution.

For a file-based host, add the module packages from the solution root:

```sh
gantry add package Gantry.Modules.Apt --version 0.7.0
gantry add package Gantry.Modules.Dnf --version 0.7.0
gantry add package Gantry.Modules.Linux --version 0.7.0
gantry add package Gantry.Modules.Windows --version 0.7.0
```

For an SDK-style project, add `PackageReference` entries for the same modules at version `0.7.0`.

```csharp
using Gantry.Core.Ir;
using Gantry.Samples.Portable;

pipeline.Scope(new GroupSelector("maintenance"), scope =>
{
    scope.ElevatedSession("Manage reporting group membership", session =>
    {
        session.EnsureGroupMember(
            session.Platform.Select("reporting", "Performance Monitor Users"),
            session.Platform.Select("reporter", @"CONTOSO\svc_reporter"));
    });

    scope.RebootIfRequired();
});
```

`EnsureGroupMember` uses the group and member names for each target's OS. Both must already exist and the session needs permission to change membership. Pass `present: false` to remove membership. The returned `ValueRef<ChangeResult>` reports the selected operation's result for each target and can drive a later step in the same block.

Set `packageManager: apt` or `packageManager: dnf` explicitly on each Linux target. `RebootIfRequired` reads the APT marker, the DNF `needs-restarting` result, or the Windows servicing and update markers. A missing or unsupported Linux value fails the current dispatch cohort before its reboot steps. The reboot helper checks Windows markers independently of the package manager. If the pipeline also manages packages with the shared API, set `packageManager: winget` on the participating Windows targets. Keep the reboot call outside sessions.

If the pipeline already includes a portable package operation, `gantry check` can validate `packageManager` for the targets that reach that operation. Use such an operation only for a package you intend to manage on apply. The reboot helper checks the inventory during plan and apply. See [portable packages](../../docs/packages.md).

The example installs no target dependencies. The DNF reboot probe requires DNF 4 or DNF 5 with `needs-restarting`. DNF 5 requires cached metadata for enabled repositories. Provide the required tools and privileges, and choose the targets, dispatch and maintenance window for your solution. See [DNF reboot checks](../../docs/dnf.md#check-whether-to-reboot-with-dnf).
