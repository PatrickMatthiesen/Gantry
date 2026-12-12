# Host facts

Use host facts when a pipeline needs information from the running target. Each method on `scope.Facts` returns a typed value reference that you can use with `Compute`, `Assert`, `When` and other pipeline operations.

| Method | Value type | Linux | Windows |
| --- | --- | --- | --- |
| `Architecture()` | `System.Runtime.InteropServices.Architecture` | Machine architecture from `uname -m` | Native OS architecture from the processor environment variables |
| `TotalMemory()` | `long` | Bytes visible to the OS, from `MemTotal` in `/proc/meminfo` | Bytes visible to the OS, from `Win32_OperatingSystem.TotalVisibleMemorySize` |
| `Distribution()` | `string?` | Distribution ID, such as `debian` | `null` |
| `OsVersion()` | `string?` | Distribution version ID, such as `13` | Windows version and build, such as `10.0.20348` |

Linux distribution facts use `/etc/os-release` or fall back to `/usr/lib/os-release`. An absent ID or version ID returns `null`. Windows memory and version facts require PowerShell with `Get-CimInstance`.

```csharp
using System.Runtime.InteropServices;
using Gantry.Core.Dsl;
using Gantry.Core.Model;

PipelineBuilder.Build("check-release-targets", pipeline =>
{
    pipeline.Scope(new AllTargets(), scope =>
    {
        var architecture = scope.Facts.Architecture();
        var memory = scope.Facts.TotalMemory();
        var supported = scope.Compute(architecture, memory, (arch, bytes) =>
            arch is (Architecture.X64 or Architecture.Arm64) && bytes >= 2L * 1024 * 1024 * 1024);
        scope.Assert(supported, name: "Check architecture and memory");
    });
});
```

Gantry collects facts when execution reaches the requests. Consecutive requests in the same block share a read-only probe, and Gantry queries only missing facts. Pipelines without fact requests, untaken branches, `gantry check` and `gantry show` run no fact probes. An unsupported architecture or a failed or malformed probe fails the fact step.

Each target has its own cache for one plan or apply phase, shared by its scopes and sessions. Apply's preflight plan and the apply phase collect their own facts. A reboot attempt clears the cache. To read fresh values after a reboot, call the fact methods again after the reboot step. Earlier references keep the values they read. A plan defers requests after a possible reboot until apply.
