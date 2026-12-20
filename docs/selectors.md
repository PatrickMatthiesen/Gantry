# Target selectors

Each target lists its groups in the inventory's `groups` field. Groups are flat, and a target can belong to several groups. For example, `web-01` can have `groups: [web, canary]`, while `web-02` has `groups: [web]`.

Pass a selector to `Scope` to choose which targets run its steps.

| Selector | Matches |
| --- | --- |
| `new AllTargets()` | Every target in the applicable inventory. |
| `new GroupSelector("web")` | Targets with the `web` group. |
| `new HostSelector("web-01")` | The target with ID `web-01`. |
| `new OsSelector(TargetOs.Linux)` | Targets with `os: linux`. Use `TargetOs.Windows` for `os: windows`. |
| `TargetSelector.WhereVar("tier", "frontend")` | Targets with a matching effective inventory variable. |
| `new UnionSelector(a, b)` | Targets that match any operand. |
| `new IntersectSelector(a, b)` | Targets that match every operand. Requires at least two non-null operands. |
| `new ExceptSelector(include, exclude)` | Targets that match `include` and do not match `exclude`. Requires two non-null operands. |
| `new ExactlyOneSelector(inner)` | The single target that matches `inner`. Fails if `inner` matches zero or multiple targets. |

Group selectors match group names and host selectors match target IDs, both with case sensitivity. You can nest selectors to combine them. For example, `new ExceptSelector(web, new UnionSelector(canary, maintenance))` removes both sets from `web`. Union, intersection and exclusion return each matching target ID once, in inventory order.

Composite selectors evaluate their operands eagerly. A nested `ExactlyOneSelector` checks its own match count against the applicable inventory even if another operand has already made the result empty. Wrap the entire expression in `ExactlyOneSelector` to require one match in the final result.

## Select or branch by operating system

Use `OsSelector` to limit a scope to one operating system. Combine it with a group selector to select the Linux members of a mixed group.

```csharp
using Gantry.Core.Ir;
using Gantry.Core.Model;

pipeline.Scope(new IntersectSelector(new GroupSelector("web"), new OsSelector(TargetOs.Linux)),
    linux => linux.ReadExec(new ShellCommand("uname -s")), optional: true);
```

Use `WhenOs` for operating system branches within the current scope. `StepBuilder.WhenOs(Action<ScopeBuilder>? linux = null, Action<ScopeBuilder>? windows = null, string? name = null)` requires at least one branch. Targets with an omitted branch skip the block.

```csharp
using Gantry.Core.Ir;

pipeline.Scope(new GroupSelector("web"), scope => scope.WhenOs(
    linux: linux => linux.ReadExec(linux.Platform.Linux(new ShellCommand("uname -s"))),
    windows: windows => windows.ReadExec(windows.Platform.Windows(
        new ShellCommand("[Environment]::OSVersion.VersionString"))),
    name: "Read platform version"));
```

`gantry check` validates each `WhenOs` branch against the targets with the matching inventory OS. For an ordinary `When`, `check` validates both branches against the enclosing target set because the condition is evaluated during execution. Use `WhenOs` when a step requires an OS-specific platform profile.

Keep distributions such as Debian and Fedora under `TargetOs.Linux`. Use a per-host `packageManager` policy for portable package operations or read `Facts.Distribution()` when a step depends on the running distribution. See [portable packages](packages.md) and [host facts](facts.md).

## Allow a group to be empty

Use `optional: true` when a group exists in only some environments.

```csharp
pipeline.Scope(new GroupSelector("canary"), WebService.Ensure,
    name: "Web canaries", optional: true);
```

Gantry skips this scope when no targets match. When the group has members, Gantry runs the steps on those targets. `gantry show` prints `(all, optional) [none]` for the empty group and lists target IDs in place of `none` for a populated group. In `show --json`, each scope has an `optional` boolean alongside `targetIds`.

By default, an empty group in the full inventory fails validation with `SELECTOR_EMPTY`. Optional scopes still enforce `ExactlyOneSelector` and the rules for exclusions. A scope that exports a value cannot be optional.

## Run canaries first

This pipeline runs the shared service helper on the web canaries first, then on the remaining web hosts. The two top-level scopes run in declaration order. The second starts after the first succeeds under the default stop policy.

```csharp
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;
using Gantry.Host;

var web = new GroupSelector("web");
var canaries = new IntersectSelector(web, new GroupSelector("canary"));

return await GantryHost.CreateBuilder(args)
    .AddPipeline("web-rollout", () => PipelineBuilder.Build("web-rollout", pipeline =>
    {
        pipeline.Scope(canaries, WebService.Ensure, name: "Web canaries");
        pipeline.Scope(new ExceptSelector(web, canaries), WebService.Ensure,
            name: "Remaining web hosts");
    }), project: "web")
    .AddPipeline("web-canary", () => PipelineBuilder.Build("web-canary", pipeline =>
        pipeline.Scope(canaries, WebService.Ensure)), project: "web")
    .RunAsync();

static class WebService
{
    public static void Ensure(ScopeBuilder scope) =>
        scope.ServiceEnsure(scope.Platform.Linux(new SystemdServiceSpec("nginx")));
}
```

Register named pipelines for work you want to run independently. Both `gantry plan web-rollout` and `gantry plan web-canary` call the same `WebService` module. The `web-canary` pipeline contains only the canary scope.

## Filters, nested scopes and exports

For regular scopes, Gantry applies `--target` to the environment inventory before resolving selectors, including selectors inside `ExactlyOneSelector`. Gantry validates host IDs and group names anywhere in the exclusion operand against the full inventory. An unknown name is an error. A known host or group with no matches in the filtered inventory removes nothing. If the exclusion operand uses `ExactlyOneSelector`, it still requires one match in the filtered inventory.

With the example inventory, `gantry show web-rollout --env prod --target web-02` shows `web-02` in the remaining web hosts scope. The `canary` group still exists in the full inventory, so the exclusion remains valid.

Nested scopes resolve selectors against the same environment inventory and target filter as top-level scopes. A nested scope can select hosts outside its parent scope and run steps on those hosts once per parent cohort. Serial and batch dispatch keep hosts from other cohorts of the parent scope out of the current cohort. Use the parent's selector as an operand of the nested intersection or as the inclusion operand of the nested exclusion to keep the selection within the parent scope.

`ScopeOutput` and `ScopeOutputs` resolve the entire producer selector against the full inventory, including any nested `ExactlyOneSelector`. `ScopeOutput` requires one producer and `ScopeOutputs` requires at least one. The target filter must include every producer. See [Share runtime values between scopes](concepts.md#share-runtime-values-between-scopes).
