# Roles and playbooks

## Map behavior at the call site

| Ansible source | Gantry implementation |
| --- | --- |
| Play hosts and `serial` | Use `Scope` with `GroupSelector`, `HostSelector`, `AllTargets`, or a reviewed selector. Use `new DispatchPolicy.Serial()` or `new DispatchPolicy.Batch(n)` for a fixed cohort. Check ordering, barrier and failure behavior when these matter. |
| Role, static import, dependencies | Call C# helpers from the pipeline or expand the statically resolved steps in order. Preserve repeated role calls with different inputs, and keep pre-tasks, tasks, and post-tasks in the right positions. |
| `when`, loops, `register` | Use build-time C# for known inputs and `When` with `Compute` for host-specific runtime conditions. Keep `ValueRef<T>` dependencies visible. Use a C# loop for a known collection. Resolve a runtime list before designing equivalent processing and change aggregation. |
| `dnf` or `yum` | If the pinned dependencies support `Gantry.Modules.Dnf`, import it and use `EnsureDnfPackage` or `EnsureDnfPackages` on Linux targets with RPM and DNF 4 or DNF5. Match `Present`, `Latest`, `Absent`, or exact `[epoch:]version-release` pins to the source. |
| `apt`, file, template, service | Consider `EnsureAptPackage` or `EnsureAptPackages` from `Gantry.Modules.Apt`, core `EnsureDirectory`, `EnsureSymlink`, `WriteFile`, and `ServiceEnsure`. Verify options, OS, idempotence, and what reports changed. The APT helper's `updateCache` runs before a changed apply. |
| `command`, `shell`, `changed_when`, `failed_when` | Use `ReadExec` for genuine probes. Read its exit code and assert the source success condition if needed. Use `Reconcile` when a read-only probe can predict drift and apply only needs to act on drift. Preserve exit handling and reported change separately. Use `ExecWrite` for intentional apply-only commands. |
| `delegate_to`, `run_once`, cross-host results | Use explicit host selection and dispatch. `ScopeOutput` exports from one selected host and `ScopeOutputs` exports a dictionary keyed by host ID. `PipelineBuilder.LocalRead` and `LocalAction` run on the controller. Check the original Ansible per-batch and failure semantics before choosing placement. |

`When` branches and nested scopes have their own output scope. A C# variable declared outside a callback cannot make a branch-local `ValueRef<T>` available after the branch. Keep consumers with the producer or redesign the operation. For a cross-scope export, define the source directly in the producing top-level scope and include all producer hosts in the target selection. A conditional branch inside that scope cannot directly supply the export.

For DNF, use literal binary RPM names. Treat group or stream changes, wildcards, URLs, virtual provides, and source-specific transaction options as parity gaps until you have a reviewed implementation. `Latest` uses cached repository metadata in plan, so stale metadata can hide upgrades. Check exact version and architecture handling and the returned package change signal before wiring a handler. If the module is unavailable, use a reviewed read-only probe and `Reconcile` only if they preserve the relevant state, transaction, and change behavior.

## Read runtime facts

Where supported, request facts on the relevant `ScopeBuilder` with `scope.Facts.Architecture()`, `TotalMemory()`, `Distribution()`, or `OsVersion()`. These return typed references to `System.Runtime.InteropServices.Architecture`, `long` bytes, and nullable strings for the last two. Linux uses distribution ID and version ID. Windows returns null for distribution and an OS version and build for version. Use `Compute` to normalize values and `When` for host-specific decisions.

Put each request inside the branch that needs it when the choice is already known. Gantry probes only reached requests, batches consecutive requests in the same block, and caches values per target for each plan or apply phase. Request fresh values after a reboot. Without the facts API, use explicit inventory values for known configuration or a reviewed `ReadExec` probe with typed parsing for runtime state.

## Translate notifications and flushes

Inventory the notification senders, `listen` aliases, deduplication, handler definition order, and flush points, including `meta: flush_handlers`. Place one consumer per service after all relevant producers at the equivalent flush boundary. Preserve dependencies on work that happens before or after a flush. For a conditional file task, one valid pattern is to put its notification consumer in the same branch at the corresponding boundary:

```csharp
var manage = scope.TargetVar<bool>("manageConfig");
var service = scope.Platform.Linux(new SystemdServiceSpec("myapp"));
scope.When(manage, branch =>
{
    var config = branch.WriteFile(branch.Platform.Linux("/etc/myapp/feature.conf"),
        "enabled=true\n"u8.ToArray());
    // Put any intervening ordered work here before the original flush point.
    var notified = branch.Compute(config, change => change.Changed);
    branch.When(notified, flush => flush.ServiceEnsure(service, reloadOnChange: [config]));
});
```

Keep the inner `When` for a notification-only handler. An unchanged file leaves a stopped service stopped. After a change, `ServiceEnsure` starts a stopped service or reloads a running service. If the installed API lacks `reloadOnChange`, verify a replacement against both service states. An explicit `ServiceAction(..., ServiceAction.Reload)` requires a running service. Use it under the same change guard when the source requires reload to fail on a stopped service. Plan can defer the guard until the change result is available during apply. For several conditional producers with a single flush, use a common-scope result per producer that reports unchanged when skipped, or leave the aggregation unresolved. Check `force_handlers` and failure timing separately.

Gantry has no implicit handler queue. With `reloadOnChange`, plan can use host-local planned change dispositions and may report a reload for a running service before apply. Restart-only `ServiceEnsure` typically defers after a change-producing step because it requires the runtime result. With both lists present, a known restart takes precedence over a deferred host-local reload. A deferred restart or an unresolved reference without a host-local plan still makes the service action defer. Either form can also defer if earlier steps may have established or changed the service. When both triggers fire, a running service restarts once. Starting and stopping take precedence. Reload is Linux systemd only. Test which service action occurred, including its count.

## Preserve privilege and failure behavior

- `defaultElevate` and target `elevate` set privilege for the whole target session, including plan probes. For scoped Linux root work, use `ElevatedSession("Configure system", root => { /* steps */ })` if available. It verifies and uses a separate elevated connection in plan and apply, then resumes the parent session. Leave target and default elevation off to keep surrounding work under the login user. Default SSH uses noninteractive `sudo -n` for a non-root login. A plain `Session` uses the existing target identity.
- For Linux SSH tasks with `become: true` and `become_user: appuser`, use `RunAsSession("Configure app", "appuser", app => { /* steps */ })` when the host supports it. Verify the account exists and the login can use sudo as that account. A `become_user` setting alone does not enable escalation. Flag unsupported escalation methods and identities for review.
- Keep elevated blocks on Linux and nested scopes within their enclosing cohort. Move `Reboot` outside named sessions. Move `ServiceAction.Stop`, `ServiceAction.RestoreIfStoppedByRun`, and `ServiceEnsure` with `Stopped` or systemd user or working directory settings outside the elevated block. Resolve their privilege needs separately. On older versions, use target-wide elevation only if it matches the intended privilege.
- `StepBuilder.Rescue(..., RescueReport.Recovered)` can report a successful recovery. The default `RescueReport.FailRun` retains the failure after cleanup. Rescue runs during apply. Scope rescue receives the cohort, so cleanup must be safe for hosts whose task succeeded. Compare whether later steps should continue and what failure status survives. `FailurePolicy.Continue` continues execution and retains failures. Treat Ansible `always`, `ignore_errors`, failed-task variables, and per-host rescue behavior as explicit parity work.
- Keep task-local working directory and environment assumptions visible. A `Session` runs init and body in a persistent shell. `SessionBuilder.Exec` is apply-only. Use `ReadExec` for trusted read-only initialization needed during planning.
