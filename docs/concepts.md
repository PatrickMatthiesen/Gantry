# Gantry concepts

## Glossary

| Gantry term | Meaning | Closest Ansible equivalent |
| --- | --- | --- |
| Solution | The manifest and the projects and environments it registers. | A repository with playbooks and inventories. |
| Environment | Shared settings for a deployment environment, such as DNS, SSH defaults, and secret providers. | An inventory with its variables. |
| Project | A folder that contains pipeline code, shared configuration, and inventory for each environment. | A collection or playbook project. |
| Pipeline | A named sequence of operations and control steps defined with the C# builder. | A playbook. |
| Module | A reusable unit of automation that a pipeline calls. | A module for an operation, or a role for a group of tasks. |
| Target | A host with an ID, connection address, OS, groups, and variables. | An inventory host with host variables. |
| Scope / Session | A scope selects hosts for a block of steps. A session runs a block in a persistent shell on each selected host, with its own initialization and shell state. | A play's host selection and a task block. Shell state persists across steps in a Gantry session. |

## Four configuration layers

Gantry discovers environment files under `environments/` and project folders under `projects/`. A solution can also list its environment files explicitly. Register each pipeline with its project folder name to use the project's configuration.

```text
gantry.cs
gantry.solution.yaml
environments/
  home.yaml
  lab.yaml
modules/
projects/
  pelican/
    pipeline.cs
    config.yaml
    envs/
      home.yaml
      lab.yaml
```

| Layer | Source |
| --- | --- |
| Solution defaults | `defaults` in `gantry.solution.yaml`. |
| Environment | Global values in `environments/<env>.yaml`. Use `inputs` for DNS and gateway settings, and `defaultUser` and `defaultElevate` for target connection defaults. |
| Project | Shared pipeline inputs and target schemas in `projects/<project>/config.yaml`. |
| ProjectEnv | Targets and overrides in `projects/<project>/envs/<env>.yaml`. Match the environment filename stem. |

A later layer wins when it supplies the same input or host variable. CLI flags take precedence where supported. A target entry can specify its own `user` and `elevate`. Gantry also supports existing flat inventories and folder inventories with `environments/<env>/env.yaml` and per-project configuration under that directory.

Set `elevate: true` on a Linux target to request an elevated SSH session. Targets without `elevate` inherit `defaultElevate` from their environment, including targets defined in a project inventory overlay. If both keys are omitted, Gantry runs the session as the SSH login user. Use `elevate: false` to opt a target out of an environment default of `true`. For an elevated session with a non-root login, Gantry's default SSH transport starts the shell with `sudo -n`, which requires passwordless sudo for that shell.

Run `gantry check pelican-update --explain` to see the winning value, layer, and source file and line for inputs, variables, and proxies. Secret references appear as `[redacted]`.

## Create a solution, projects, and modules

Run `gantry init [directory]` to create the starter layout. The directory defaults to the current one. Use `--name` to set the solution name. The starter dev and prod environments both set `defaultElevate: false`. The example project has a dev target for offline validation. The prod environment requires an explicit environment selection for `apply`.

`gantry init --force` replaces existing scaffold files. It resets the dev and prod files to `defaultElevate: false` and replaces any custom target entries in the example project's generated dev and prod inventory overlays. Back up or commit custom settings before using `--force`.

Run `gantry add project billing` to put the pipeline and shared configuration in `projects/billing/`. Gantry creates a target overlay in `projects/billing/envs/` for every environment. The overlay uses the inventory filename stem, or the directory name for a folder inventory. A solution without environments gets `envs/dev.yaml` under the new project. Gantry adds the project to an explicit `projects` list and registers its pipeline in the file-based host when it can identify the builder call. For a custom host, copy the registration printed by the command.

Run `gantry add module nginx` to create `modules/Nginx.cs`. Use `--folder` for a module with several source files. For example, `gantry add module adguard --folder` writes `modules/adguard/AdguardModule.cs`. Project and module names must start with a letter and can contain letters, digits, hyphens, and underscores. Gantry derives lowercase folder names and PascalCase C# type names.

Pipelines call module helpers from local C# files or NuGet packages. See [reusable modules](../README.md#find-reusable-modules) for the package examples.

Run `gantry add package <packageId>` to add or update a package directive in `gantry.cs`. It uses the latest stable version on NuGet.org, or the latest prerelease if there is no stable version. Pass `--version` to select a version without a lookup.

Use `gantry add template nginx,docker` to add [project templates](templates.md) or `gantry add skills` to install the bundled [agent skills](skills.md). When creating a solution, use `gantry init` with `--template` and `--skills`.

Use `--solution` with an `add` subcommand to select a manifest. Use `--json` for structured command results.

## File-based C# hosts

With the .NET 11 SDK, use `gantry.cs` next to `gantry.solution.yaml`. Set `host: gantry.cs` to declare the entry point. Gantry also discovers the file when the manifest declares no `.csproj`. The generated host references the released `Gantry.Host` NuGet package. Use a local project reference when developing against a checkout.

Register your pipeline with `AddPipeline` as in the example below. The [homelab sample](../samples/homelab/README.md) shows how a file-based host registers several pipelines with separate project configuration.

```csharp
#!/usr/bin/env dotnet
#:property PublishAot=false
#:project ../gantry/src/Gantry.Host/Gantry.Host.csproj
#:include modules/**/*.cs
#:include projects/**/*.cs
using Gantry.Host;

return await GantryHost.CreateBuilder(args)
    .AddPipeline("example", ExampleProject.Build, project: "example")
    .RunAsync();
```

The recursive `#:include` directives allow single C# files such as `modules/adguard.cs` and `projects/pelican.cs`, or multi-file subfolders such as `modules/adguard/Install.cs` and `modules/adguard/Reconciler.cs`.

Adjust the project reference to your Gantry checkout. Use `dotnet build gantry.cs` to compile the app or `dotnet run --file gantry.cs -- list` to run it directly. `PublishAot=false` keeps JSON reflection available when using the SDK directly. Gantry builds the app on its first invocation and reuses the assembly after YAML changes. Source changes trigger a build.

## Inspect a pipeline offline

Run `list`, `show`, and `check` only in solutions you trust. When a solution has a C# host, the launcher executes it on your controller and builds it first if its assembly is missing or out of date. Run `gantry list` to see environments and pipelines grouped by project. Pipelines registered without a project appear under `Unassigned pipelines`.

Run `gantry show example` in the starter solution to validate the pipeline and inspect the resolved environment, target inventory, and execution order. The tree lists each scope's dispatch policy and target IDs, each session's shell and init and body steps, both branches of `When`, and rescue blocks. Gantry does not connect to targets, fetch secrets, or evaluate conditions during `show`.

Pass `--env`, `--target`, or `--solution` to select the configuration. Use `--json` for a single structured summary with the same tree. If the host registers one pipeline, `gantry show` selects it automatically.

Run `gantry show example --details` to inspect declared settings. Add `--json` to read the `details` object on each supported step. For example, the [nginx migration](../samples/ansible-migration/README.md) shows the file destination, owner, group, mode and the write that triggers a reload.

Package steps list requested packages and explicit version pins. For portable package steps, Gantry groups targets by the package manager selected during validation. Use `--target` to check the package names for one host. Gantry does not query repositories or predict candidate versions.

Gantry marks runtime values as `unresolved`. Shell steps show access, elevation, timeout and shell state settings. Static commands and validators include a bounded preview. Gantry hides command text for redacted steps and commands with secret bindings. It omits command environment values and file contents. Use `--redact` to hide command text and mask configuration values. If you write a custom reconcile step, supply only public display values in `inspectionDetails`.

Run `gantry check example --env dev --target example-01` to build the pipeline for the resolved inputs and validate its graph offline. The check validates schemas, scope selection, and operation dependencies without opening target sessions or running pipeline steps. Use `--explain` to see where resolved values came from or `--all` to validate the pipeline and environment matrix. Use [`gantry ping`](ssh.md#check-a-target-connection) for a live session check.

## SSH proxies and PAM jump hosts

The v0.3 configuration model defines named SSH proxies in `sshProxies`. Proxy definitions and defaults follow the four file layers.

| Layer | Proxy settings |
| --- | --- |
| Solution | Define shared `sshProxies` and an optional `defaultProxy` in `gantry.solution.yaml`. |
| Environment | Add proxy IDs or replace inherited definitions by ID in the environment YAML. Set `defaultProxy` to override the solution default. |
| Project | Add or replace proxy definitions in the project's `config.yaml`. Set `defaultProxy` for that project's targets. |
| ProjectEnv | Replace proxy definitions or the default for one environment. Set `proxy` on a target to select a proxy by ID. Omit `proxy` to use the effective default, or set `proxy: none` to connect directly even when a default exists. |

Gantry connects directly when a target has neither a proxy selection nor a default. A target can set `proxy` in its inventory entry.

- `kind: pamProxy` connects to a privileged access management gateway with a username that identifies the vault account and the target. Set `preset` to `cyberArkPsmp`, `beyondTrust`, `wallix`, or `safeguard`, or use `custom` with a `usernameTemplate`. A custom template can use `{vaultUser}`, `{targetUser}`, `{targetAddress}`, `{targetPort}`, `{domain}`, and `{service}`. If you omit `vaultUser`, Gantry uses `GANTRY_PAM_USER` or the local operating system user.
- `kind: proxyJump` uses a standard SSH bastion to forward the connection to the target. Set `user` for the bastion login. The target keeps its own SSH login.
- Set `fileTransfer: shell` when the gateway requires a single session for commands and file transfers. Gantry transfers files through the SSH shell session without opening a separate SFTP session.

## Three schema levels

Gantry validates built-in fields, including a target's `id`, `address`, `os`, and `port`. User-defined schemas validate values after Gantry resolves the configuration layers.

1. **Environment schema.** The solution can require shared inputs such as `dnsDomain`.
2. **Target schema.** Set `targetSchemas` in `gantry.solution.yaml` for shared rules or in `projects/<project>/config.yaml` for rules that apply only to that project. A project inherits the solution rules. A rule without a group applies to every target. A rule with a group applies to members of that group. A target must satisfy every applicable rule.
3. **Pipeline input schema.** The pipeline declares the input keys and types it consumes, including which values are required.

Environment and target schemas can allow extra keys owned by a project or pipeline. Declared keys still have to pass validation. Pipeline schemas reject unknown keys by default. String fields support `ip`, `ipv4`, `ipv6`, `fqdn`, and `uri` format checks and optional regex patterns. Use an absolute URI, a dotted DNS host name, or a bare IP address for the corresponding format.

## Read-only command output

Plan and apply display a short summary of `ReadExec` output. Gantry scrubs resolved secret values and common credential patterns such as authorization headers, private keys, and access tokens. Use `redacted: true` on probes that can return sensitive output, such as secrets already on the target.

## Share runtime values between scopes

Use `ScopeOutput` to export a value from a scope with exactly one target. Later scopes can use the returned reference like any other typed value reference.

```csharp
var settings = pipeline.ScopeOutput(
    new ExactlyOneSelector(new GroupSelector("config")),
    scope => scope.ReadFile(scope.Platform.Linux("/etc/myapp/settings.json")));

pipeline.Scope(new GroupSelector("app"), scope =>
{
    var content = scope.Compute(settings, bytes => bytes ?? ReadOnlyMemory<byte>.Empty);
    scope.WriteFile(scope.Platform.Linux("/etc/myapp/settings.json"), content);
});
```

`ScopeOutputs` exports an `IReadOnlyDictionary<string, T>` keyed by target ID. It collects values across all dispatch batches before the next scope starts. Both export methods require a value defined directly in the producing scope. An export is available only after that scope completes. The target filter must include all hosts in an exporting scope. If a producer value is deferred in plan, the entire export is deferred.

Use `LocalRead` to run an asynchronous read once on the controller in plan and apply, or `LocalAction` to run an apply-only action. Both accept a cancellation token and can take a previously exported value as a typed input. Local steps run at the pipeline level, without a target session. Since apply first runs a plan, local reads must not modify state. Controller steps have `isController: true` in JSON results and events, distinct from a target named `controller`.

Set `redacted: true` when exporting sensitive runtime data or producing it in a local step. For pipelines with exports or local steps, any redacted export, local step, or command probe makes Gantry omit runtime summaries and file diffs for the entire run. Derived values can also contain sensitive data. Step outcomes and safe diagnostics remain visible. Do not include secrets in step names.

## Report a pipeline failure

In a pipeline factory or step callback, use `throw new PipelineFailureException("PORT_INVALID", "Port out of range.", "Choose a port from 1 to 65535.")` for an intentional diagnostic. The code, message and optional suggestion are public. Keep credentials, raw command output and exception text out of these fields. Unexpected callback exceptions produce generic failures.

## Reconcile custom resources

Use `Reconcile` when a module or pipeline needs to inspect a resource and change it only when the current state differs from the desired state. The resource kind is a display label, not a built-in Gantry resource type.

```csharp
var changed = scope.Reconcile(
    kind: "package",
    name: "Ensure curl",
    probe: new ShellCommand("dpkg-query -W -f='${Status}' curl"),
    decide: (current, _) =>
    {
        var installed = current.ExitCode == 0 && current.StandardOutput.Trim() == "install ok installed";
        return new ReconcilePlan<bool>(!installed, installed,
            installed ? "curl is installed." : "curl needs installation.");
    },
    apply: (_, _) => new ShellCommand("apt-get install -y curl"));
```

This example targets Linux systems that use APT. Supply a `PlatformProfile<ShellCommand>` when probe commands differ by operating system.

The probe must be read-only, like `ReadExec`. The decision callback interprets the probe result, including its exit code, and returns the proposed change, typed state, and optional summary. Declare any value references used by the callbacks in `dependencies`. Plan never builds or runs the apply command. It reports the decision and defers the probe when a previous operation could have changed target state or a required input is pending.

By default, any pending mutation can invalidate a custom probe. When its filesystem inputs are known, pass `probeScope: new ReconcileProbeScope(files: ["/etc/app.conf"], directories: ["/etc/app.d"])` to ignore unrelated writes. Declare every path the probe depends on. Opaque commands, pending dependencies and reboots still defer the probe. Built-in package, account and Compose operations declare their own inputs.

Compose watches the first Compose file's directory for relative inputs such as a service's `env_file`. Use an absolute Compose path or set `workingDirectory` to an absolute path so Gantry can rule out unrelated writes. With a bare filename and no working directory, Gantry cannot locate the target's current directory offline and defers the probe after pending writes.

Apply probes the current target again. It runs the apply command only when the decision reports drift and checks the command's exit code. The returned `ValueRef<ChangeResult>` can trigger `ServiceEnsure` or `Reboot`. Use the optional `result` callback if a successful apply command can report that it made no change. Gantry redacts and bounds decision summaries. Use `redacted: true` to suppress a sensitive summary. Gantry never renders the typed state.

For systemd services that support reload, pass change references to `ServiceEnsure` with `reloadOnChange: [configured]` to reload a running service after a configuration change. If both reload and restart triggers change, Gantry restarts once. If the service is stopped and the desired state is running, Gantry starts it without reloading. Use `ServiceAction.Reload` for an explicit reload. Windows services do not support either reload operation.

To test a custom reconciliation, register probe and apply command responses with `PipelineFixture`. Use a sequence of probe responses to simulate convergence, then call `AssertIdempotentAsync` to check that the second apply makes no changes.

## Upgrade APT systems

Use `Gantry.Modules.Apt` to upgrade Linux systems that use APT. Run against elevated Linux targets. APT requires sufficient permissions to access the package archive cache even during an `autoclean` plan.

```csharp
scope.EnsureAptSystemUpgrade(autoremove: true, autoclean: true);
var required = scope.ReadAptRebootRequired();
scope.Reboot(ifChanged: [required]);
```

The default `AptUpgradeMode.Safe` runs `apt-get upgrade` without installing new packages or removing installed packages. `AptUpgradeMode.Full` runs `apt-get dist-upgrade`, which can install or remove packages to resolve dependencies. Both run noninteractively and keep locally modified dpkg configuration files when dpkg has no default decision.

Plan simulates the selected upgrade against cached package indexes. By default, `updateCache: true` refreshes indexes during apply, so plan reports a change even when the simulation finds no pending upgrades. Set `updateCache: false` to use the cached indexes and skip apply when there is no drift.

Use `scope.EnsureAptSystemUpgrade(cacheValidTime: TimeSpan.FromSeconds(3600))` to reuse indexes up to one hour old. Plan checks the age against the target's clock without refreshing the cache. Stale or missing indexes cause Gantry to plan a refresh. A fresh cache allows Gantry to skip the refresh and still install pending upgrades. A null or zero lifetime keeps the default behavior. Gantry rejects negative durations and ignores the lifetime when updates are disabled.

With a positive lifetime and `updateCache: true`, Gantry records a successful refresh during apply by updating `/var/lib/apt/gantry-update-success-stamp`. This lets later steps reuse the cache even when APT leaves its own timestamp unchanged. Package helpers and system upgrades share this record.

Gantry looks for a binary package index under `/var/lib/apt/lists` and uses the newer of the Gantry timestamp and `/var/lib/apt/periodic/update-success-stamp`. If neither stamp exists, Gantry estimates the last refresh using the modification time of the lists directory. An empty cache or a timestamp in the future requires a refresh.

The optional `autoremove` removes unneeded automatically installed packages and `autoclean` removes obsolete cached package archives. Both default to false. Plan simulates cleanup separately against current package and archive state, so it cannot predict every cleanup action after the upgrade.

The upgrade's apply result reports `Changed` only for package transactions, including removals by `autoremove` and pending package configuration. An index refresh or archive cleanup alone does not count as a package change. `ReadAptRebootRequired` is a separate, read-only trigger. It returns both `Changed` and `RebootRequired` as true if `/var/run/reboot-required` exists, even when the file is empty. Plan defers the marker read after an upgrade that could change the marker. The example reboots only when the marker is present during apply, including when a previous run created it.

## Wait for readiness

Use `WaitUntil` to poll a read-only shell command, service state, or file until a predicate returns `true`. For example:

```csharp
var ready = scope.WaitUntil(
    new ShellCommand("systemctl is-active myapp"),
    result => result.ExitCode == 0,
    interval: TimeSpan.FromSeconds(2),
    timeout: TimeSpan.FromMinutes(1),
    name: "Wait for myapp");
```

The returned value reference contains the successful probe result. Plan defers the wait and any dependent operations without executing the probe. A deferred wait or assertion in session initialization also defers the session body for the entire cohort. Apply makes the first attempt immediately and waits between unsuccessful attempts. The timeout covers the probe and the delay. Target transports must honor cancellation cooperatively. Transport cleanup may finish after the deadline. A predicate should be pure and return promptly. A timeout reports the attempt count, elapsed time, and a sanitized summary of the last completed result. For shell commands that can return sensitive output, use `redacted: true`.

In a test fixture, use `WithCommandResponses(script, first, second, third)` to return a sequence of command results. The last response repeats after the sequence runs out. Use a short polling interval in tests.

If a later read requires the readiness confirmed by a wait, make it depend on the returned value reference or put the wait in session initialization and the read in the session body. Plan can still execute independent reads after a standalone wait.

## Filesystem operations

`scope.DeleteFile(scope.Platform.Linux("/etc/myapp/obsolete.conf"))` reports a change for an existing file or symbolic link. Apply removes only the named entry. Missing paths are unchanged and ordinary directories are rejected. The same operation supports Windows paths and computed path references.

`EnsureDirectory` creates missing directories and reconciles the optional access specification. `EnsureSymlink` creates a symbolic link or, on Linux, corrects its target. Windows refuses to replace an existing link that points to a different target. Neither operation replaces a regular file or directory of the wrong kind. Both report whether a change is needed in plan and skip changes when the target already matches during apply. The link's parent must exist or be created by an earlier step.

Linux filesystem changes require trusted parent directories. Gantry rejects symbolic-link ancestors and ancestors owned by accounts other than root or the executing account. Group- or world-writable parents must have the sticky bit set. Gantry does not allow explicit directory owner changes directly under a shared writable parent. Windows rejects reparse-point ancestors.

`WriteFile` and `TransformFile` accept `validateCommand` and `backup` as optional named arguments. For example, on a Linux target:

```csharp
scope.EnsureDirectory(scope.Platform.Linux("/etc/myapp"));
scope.WriteFile(scope.Platform.Linux("/etc/myapp/config.json"), configBytes,
    validateCommand: "jq -e . %s", backup: true);
scope.EnsureSymlink(scope.Platform.Linux("/etc/myapp/current.json"),
    scope.Platform.Linux("config.json"));
```

Use a trusted, read-only, single-line validator command for the target shell, with one unquoted standalone `%s` argument. Gantry supplies the staged file path, checks the command exit status, and verifies the staged bytes still match the desired content before publication. A failed validation leaves the live file unchanged. With `backup: true`, Gantry saves the preceding regular file at `<path>.bak` before publishing and replaces that backup on the next changed write. A missing destination needs no backup. Gantry refuses backup publication if the backup path names a different kind of filesystem object or if it cannot safely preserve the existing file and its access metadata. Plan does not run the validator or write a backup, and an unchanged apply does neither.

## CLI defaults and guardrails

- With no `--solution`, Gantry looks for `gantry.solution.yaml` or `gantry.solution.yml` in the current directory and its parents.
- Gantry selects the environment in this order. An explicit `--env <name>` takes precedence over `GANTRY_ENV`. If neither is set, Gantry infers the environment when `--target` is present. Without those settings, Gantry uses `defaultEnvironment` or selects the only environment.
- `gantry check --all` validates every registered pipeline in every loaded environment. Only an explicit `--env <name>` narrows the matrix. It ignores `GANTRY_ENV` and `defaultEnvironment`, and does not accept a pipeline name, `--target`, or `--explain`. Invalid solution or environment YAML prevents validation, as with a single pipeline check.
- `--target <glob>` matches target IDs and addresses without case sensitivity. Quote patterns such as `'wings*'` and `'*.home.arpa'` to keep the shell from expanding them. Environment inference checks the shared inventory and every project overlay. If the filter matches multiple environments, specify `--env`. A filter with no matches fails. The selected pipeline evaluates its selectors against its own filtered inventory. An exactly-one selector requires one match in that inventory.
- Interactive `apply` asks for confirmation after preflight. Pass `--yes` for noninteractive runs and `apply --json`. See [apply confirmation](apply.md).
- Set `protected: true` on an environment to require an explicit `--env <name>` for `apply`, even with `--yes`. You can run `check`, `show`, and `plan` with implicit selection.
