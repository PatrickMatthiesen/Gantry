<img src="assets/logo.svg" width="256" height="56" alt="">

# Gantry

Gantry is a controller-only configuration and automation engine for Linux and Windows. Pipelines use a C# builder. The SSH transport uses persistent shells and Windows SFTP without installing Gantry on targets.

See the [Gantry documentation](https://patrickmatthiesen.github.io/Gantry/) for guides and reference material. See [Gantry concepts](docs/concepts.md) for terminology, the 4-layer configuration hierarchy, schema validation, and CLI environment resolution.

## Install

Install the standalone Gantry binary on your controller. The self-contained CLI includes the .NET runtime, so `gantry --version` and `gantry init` work without a separate .NET installation. Install the .NET 11 SDK on the controller so Gantry can build and run the generated C# host for `list`, `show`, `check`, `ping`, `plan`, and `apply`. Gantry requires no .NET installation on targets.

### Linux x64 and macOS arm64

```sh
curl -fsSL https://raw.githubusercontent.com/PatrickMatthiesen/Gantry/main/install.sh | bash
```

Review the installer before running it. [Read install.sh](install.sh)

Set `GANTRY_VERSION` to install a specific release:

```sh
curl -fsSL https://raw.githubusercontent.com/PatrickMatthiesen/Gantry/main/install.sh | GANTRY_VERSION=0.7.0 bash
```

### Windows x64

```powershell
irm https://raw.githubusercontent.com/PatrickMatthiesen/Gantry/main/install.ps1 | iex
```

Review the installer before running it. [Read install.ps1](install.ps1)

Both installers verify the archive against the SHA-256 checksum in `SHA256SUMS.txt` before installing. Run `gantry --version` to confirm the installed version.

## Update Gantry

Run `gantry update` if you installed a standalone release with the installer above. Gantry checks for the latest stable GitHub release, verifies the archive's SHA-256 checksum, replaces the executable at `~/.gantry/bin/gantry` or `%LOCALAPPDATA%/Gantry/bin/gantry.exe`, and caches the release's project template bundle when present. It leaves your current version in place if it is newer than the latest stable release.

On Windows, `gantry update` schedules the replacement for after the command exits. Run `gantry --version` to confirm the installed version. If another process keeps Gantry open and the update fails, close that process and retry.

If your version lacks the `update` command, rerun the installer for your platform to get a release with the updater. For a manually placed standalone binary, download the archive and `SHA256SUMS.txt` from the same [GitHub release](https://github.com/PatrickMatthiesen/Gantry/releases), verify the checksum, and replace the executable.

<details>
<summary>Update an existing .NET tool installation</summary>

| Installation | Update command |
| --- | --- |
| Global | `dotnet tool update -g Gantry.Cli` |
| Local | `dotnet tool update Gantry.Cli` from the directory with your tool manifest |
| Custom tool path | `dotnet tool update Gantry.Cli --tool-path <directory>` |

</details>

### Upgrade from v0.6.0 to v0.7.0

Run `gantry update` for an installer-managed standalone binary and confirm the version with `gantry --version`. When upgrading from v0.6.0, also run `gantry templates update` if you need project templates offline (starting in v0.7.0, `gantry update` warms the template cache automatically on future upgrades). Update your solution's `Gantry.Host` pin and any pinned Gantry module, transport, secret provider, and testing packages to `0.7.0` separately. Use the .NET 11 SDK on the controller. Gantry builds this release with SDK 11.0.101.

For a file-based host, run `gantry add package Gantry.Host --version 0.7.0` and repeat for each Gantry package pinned in that host. For SDK-style projects, update the `PackageReference` versions in your project files or the `PackageVersion` entries in `Directory.Packages.props`. Rebuild any separately compiled modules against 0.7.0 and run `gantry check --all` from your solution root.

- **Optional Azure Key Vault package:** `AzureKeyVaultSecretProvider` moved from `Gantry.Secrets` into the optional `Gantry.Secrets.AzureKeyVault` package. Add the package and register `builder.AddAzureKeyVaultSecretProvider()` in your host. See [Azure Key Vault](docs/azure-key-vault.md).
- **Typed secret resolution results:** `ISecretProvider.ResolveAsync` and `ISecretResolver.ResolveAsync` now return the closed `SecretResolveResult` union (`Ok` / `Failure`) instead of throwing exceptions for expected secret failures. `SecretResolveResult.Failure` validates its diagnostic code, message, and suggestion up front.
- **Native templating only:** Python-based `RenderJinja` was removed from `Gantry.Core`. Keep using C# (`RenderText`/`RenderBytes`) or built-in Fluid (`RenderLiquid`), where `LiquidTemplate.Load` now resolves relative paths from the active solution directory. See [rendering](docs/rendering.md).
- **Decoupled core & host cleanup:** Sample homelab pipelines moved out of `Gantry.Host`/`Gantry.Cli` into [samples/homelab](samples/homelab/README.md), and `GantryPipelineRegistry` was removed. `Gantry.Host` types now share the `Gantry.Host` namespace, `Gantry.Engine` no longer depends on `Gantry.Transport.Ssh`, and `InMemoryTargetTransport` moved to `Gantry.Testing`.
- **Offline inspection & scoped planning:** Use `gantry show <pipeline> --details` to inspect declared settings across built-in operations and Linux/Windows modules (with `--redact` to omit commands and values). Core adds `DeleteFile`, higher-arity `Compute`/`TransformFile` (up to four inputs or `IValueReader`), `PipelineFailureException` for safe operator-facing failures, and `ReconcileProbeScope` so unrelated file writes no longer defer downstream probes in built-in modules. Pass `Reconcile` `planDetails:` as a named optional argument instead of the third positional argument.
- **Cached CLI template packs:** Optional project templates (`nginx`, `docker`, `monitoring`, `backups`) now live in a verified release bundle cached in `~/.gantry/templates/`, warmed by the installers, `gantry update`, or `gantry templates update`. See [project templates](docs/templates.md).

<details>
<summary>Earlier upgrade instructions</summary>

### Upgrade from v0.5.0 to v0.6.0

These changes first appeared in v0.6.0. If you are updating from v0.5.0 or earlier, follow the 0.7.0 version instructions above as well.

- Install the optional `Gantry.Modules.Packages` NuGet package to share package steps across APT, DNF, and WinGet. Set `packageManager` on each participating target. Version lag policies require release lists supplied by your solution. An exact selection can downgrade an APT or DNF package. WinGet apply fails if the selection requires a downgrade. See [portable packages](docs/packages.md).
- Use WinGet 1.30 or later with App Installer registered, the `winget` source initialized, and any required agreements prepared for the session account. Disable automatic source refresh on that account. For WinRM, opt in to `LoadUserProfile`. See [WinGet package management](#winget-package-management).
- Use `OsSelector` and `WhenOs` for mixed inventories and `optional: true` for scopes that may be empty. Gantry validates each OS branch against its matching targets and shows optional scopes in console and JSON output. The DNF 5 reboot probe requires cached metadata for enabled repositories. See [target selectors](docs/selectors.md), the [group membership and conditional reboot sample](samples/portable/README.md), and [DNF reboot checks](docs/dnf.md#check-whether-to-reboot-with-dnf).
- Windows modules add local accounts and groups, registry values, scheduled tasks, firewall rules, certificate stores, and pending reboot detection. Installers support configurable reboot exit codes. A Windows `ElevatedSession` requires a connection that already has Administrator elevation. See [operation discovery](docs/discovery.md), [Windows packages and features](#windows-packages-and-features), and [scoped elevation](docs/elevation.md).
- The DSL adds runtime platform profiles, two-input rendering, `EnsureFileAccess`, and `ReconcileByTarget`. Commands can use `ShellCommand.SecretBindings` to receive paths to temporary secret files. See [rendering](docs/rendering.md) and [operation discovery](docs/discovery.md).
- Use `gantry doctor --offline` to skip SSH credential and pin checks for a fixture. APT package and system upgrade operations can reuse fresh indexes with `cacheValidTime`, and `AptPackageState.UpgradeOnly` installs missing packages and upgrades only to newer candidates. See [offline doctor](docs/diagnostics.md#check-a-fixture-without-ssh), [Liquid templates](docs/rendering.md), and [APT package management](#apt-package-management).

### Upgrade from v0.4.0 to v0.5.0

These changes first appeared in v0.5.0. If you are updating a v0.4.0 solution to the current release, follow the 0.7.0 version instructions above as well.

- Replace `gantry new project` and `gantry new module` with `gantry add project` and `gantry add module`. Replace `gantry add <package>` with `gantry add package <package>`.
- Interactive `apply` shows the preflight plan and asks for approval before applying changes. Pass `--yes` for noninteractive runs and `apply --json`. A protected environment still requires explicit `--env <name>`. See [apply confirmation](docs/apply.md).
- Run `gantry ping --env dev --target web-01` to check a live connection with the solution's deployment transport. Use an explicit environment and target or quoted target glob. See [connection diagnostics](docs/diagnostics.md#verify-explicitly-selected-targets).
- New dev and prod scaffolds set `defaultElevate: false` so SSH sessions use the login user's permissions. If you have `defaultElevate: true` from a v0.4.0 scaffold, set it to `false` where you want unprivileged sessions. Use `elevate: true` for targets that need an elevated session or `ElevatedSession` for Linux steps that need root. See [scoped elevation](docs/elevation.md).

</details>

## Guides

- Explore [modules, operation examples and shell completions](docs/discovery.md).
- Manage [packages across Linux and Windows](docs/packages.md).
- Share [group membership and conditional reboot steps](samples/portable/README.md) across Linux and Windows.
- Inspect [inventory and connectivity](docs/diagnostics.md), [select targets](docs/selectors.md) and [troubleshoot SSH](docs/ssh.md).
- Configure [elevation](docs/elevation.md) and [redaction](docs/redaction.md).
- Use [host facts](docs/facts.md) and [render configuration files](docs/rendering.md).
- Review [interactive apply confirmation and CI deployments](docs/apply.md) and [execution history](docs/history.md).
- Tune [connection concurrency](docs/scaling.md) and review [SSH connection reuse](docs/connection-reuse.md) and [large file comparisons](docs/file-comparison.md).

## Migrate an Ansible role

The [nginx migration](samples/ansible-migration/README.md) pairs an Ansible role with its Gantry pipeline and offline tests. Run `gantry init homelab --skills` for a new solution or `gantry add skills` inside an existing one. Both commands install [ansible-to-gantry](skills/ansible-to-gantry/SKILL.md) and [gantry-testing](skills/gantry-testing/SKILL.md) offline into `.agents/skills/`. See [skill installation](docs/skills.md) and [rendering](docs/rendering.md).

Start with one role. For example, ask your agent to "Use $ansible-to-gantry to assess the nginx role. Map each task and handler to its source line and flag unresolved behavior. Use $gantry-testing to test the converted role against in-memory targets. Do not contact live hosts."

## Quick start

Use [project templates](docs/templates.md) to create a solution with several pipelines or add them later. The default `example` starter is built in. Run `gantry templates` to list optional templates or `gantry templates update` to cache the verified release bundle in `~/.gantry/templates/` for offline use.

```sh
gantry init homelab --template nginx,docker
cd homelab
gantry add template monitoring,backups
```

### Start with the hostname example

The standalone binary can create a solution and show its YAML inventory without the .NET SDK or a target connection.

```sh
gantry init my-automation
cd my-automation
gantry inventory --env dev --graph
```

Install the .NET 11 SDK on your controller before inspecting the example pipeline. Gantry builds and runs the solution's C# host on your controller as needed. Run these commands only in a solution you trust. `list` shows the environments and groups registered pipelines by project. `check` builds the selected pipeline and validates its configuration and operation graph without connecting to targets.

```sh
gantry list
gantry show example
gantry check example --explain
```

`gantry init` creates a file-based host, a starter project, a reusable module, and dev and prod environments with `defaultElevate: false`. The first pipeline command builds the host and restores its NuGet dependencies. Add your own project and module, or add a NuGet package to the host.

```sh
gantry add project billing
gantry add module nginx
gantry add module adguard --folder
gantry add package Spectre.Console --version 0.57.2
```

Omit `--version` to use the latest stable version on NuGet.org. If the package has only prereleases, Gantry uses the latest prerelease. `gantry add project` creates an inventory overlay for each environment under `projects/<project>/envs/`.

`gantry init --force` resets starter scaffold files, including the dev and prod environment files and the example project's inventory overlays. Back up or commit those files first if you need to keep custom settings. Gantry refuses the reset before changing any files if the manifest registers an additional project or `projects/` contains an additional project directory.

### Find reusable modules

Call reusable helpers from your pipeline. Keep solution-specific helpers in `modules/` or install a package with `gantry add package <packageId>`. See the examples for [APT](#apt-package-management), [DNF and RPM](docs/dnf.md), [Docker Compose](#docker-compose-stacks), [Linux accounts and jobs](#linux-accounts-and-scheduled-jobs), and [Windows packages and features](#windows-packages-and-features).

### Run your first SSH plan

Use a Linux target with an unprivileged SSH account that already authorizes your public key. From a trusted server console, get the SHA-256 fingerprint of the host key the server presents. For an Ed25519 host key, run `ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub`. You can also get the fingerprint from your server administrator through a trusted channel.

Edit `projects/example/envs/dev.yaml`. Replace the IP address, FQDN, login name, and `SHA256:...` placeholder with your target's values. Keep `groups: [example]` so the starter pipeline selects the target. The target inherits `defaultElevate: false` and runs as the SSH login user.

```yaml
targets:
  - id: example-01
    address: 192.0.2.10
    os: linux
    user: deploy
    groups: [example]
    variables:
      ip: 192.0.2.10
      fqdn: example-01.example.com
      sshHostKeySha256: "SHA256:..."
```

From the trusted solution root, validate the pipeline, verify the SSH session, and run the plan. Replace the private key path with the path on your controller. The default SSH transport needs a key it can load without a passphrase.

```sh
gantry check example --env dev --target example-01
export GANTRY_SSH_PRIVATE_KEY="$HOME/.ssh/gantry_ed25519"
gantry ping --env dev --target example-01
gantry plan example --env dev --target example-01
```

`ping` runs the trusted host and opens a session with the same transport selectors as deployment. Gantry defaults to SSH when no selector matches. The plan runs `hostname` over SSH and displays `Check hostname ok` with the target's hostname. See [connection checks](docs/ssh.md#check-a-target-connection).

For a Linux target that needs elevated privileges, set `elevate: true` on its target entry. Set `defaultElevate: true` in the environment file to make elevation the default for its targets. A target can override that default with `elevate: false`. With Gantry's default SSH transport, elevation for a non-root login requires passwordless `sudo` to start the session shell.

### Run the homelab sample from source

```sh
dotnet build
dotnet test
```

Inspect the homelab pipelines offline. When run inside `samples/homelab`, Gantry auto-discovers `gantry.solution.yaml` and uses `defaultEnvironment: home`.

```sh
cd samples/homelab
dotnet run --project ../../src/Gantry.Cli -- list
dotnet run --project ../../src/Gantry.Cli -- check metrics-service --explain
dotnet run --project ../../src/Gantry.Cli -- show metrics-service
```

`check --explain` also shows configuration provenance. Configure reachable SSH targets, release artifacts, and credentials before running `plan` or `apply`. `home` is marked `protected: true`, so `apply` requires an explicit `--env home` even with `--yes`. Add `--json` to any command for newline-delimited JSON. Use `--skip-secrets` with `plan` to defer secret operations.

`plan` shows bounded unified diffs for ordinary UTF-8 file content changes. Gantry redacts resolved secrets and recognized token patterns before rendering the diff. Binary files show sizes instead. Use `WriteSecretFile` for sensitive files whose contents must never appear in a plan.

The sample's [host](samples/homelab/gantry.cs) registers ordinary C# pipelines with `AddPipeline` and opts into Azure Key Vault. The CLI has no sample registry. Use `gantry show <pipeline> --details` to inspect declarations offline. Static shell and validation commands can appear in the output. Add `--redact` before sharing it.

The global settings live in [home.yaml](samples/homelab/environments/home.yaml) and [lab.yaml](samples/homelab/environments/lab.yaml). Each project has shared configuration and its own targets under [projects/](samples/homelab/projects/). Run `gantry show pelican-update` to inspect the inventory and execution tree offline. Artifact URLs and pinned SHA-256 digests have separate inputs.

## Using Gantry in your own repo with `Gantry.Host`

Add the `Gantry.Host` NuGet package to a .NET 11 console project. Register your pipelines in `Program.cs`:

```csharp
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Host;

return await GantryHost.CreateBuilder(args)
    .AddPipeline("example", Build, project: "example")
    .RunAsync();

static Pipeline Build(IReadOnlyDictionary<string, object?> inputs) =>
    PipelineBuilder.Build("example", pipeline =>
        pipeline.Scope(new AllTargets(), scope =>
            scope.ExecWrite(new ShellCommand($"echo {new PipelineInputs(inputs).Get("count", 1L)}"))));
```

Keep a `gantry.solution.yaml` with your environments and targets. Declare your console project with `projects: [MyPipelines.csproj]`. The project path is relative to the manifest. The `gantry` command discovers the manifest in the current directory or its parents. Use `--solution` to pass an explicit path.

Gantry builds and launches your project with the original CLI arguments. It reuses an up-to-date build after YAML-only edits.

```sh
gantry list
gantry check example --explain
gantry plan example
gantry apply example --env dev
```

The `project` argument to `AddPipeline` selects overrides under the matching environment subfolder. To register a pipeline that takes no inputs, pass a parameterless factory.

Use `AddSecretProvider("my-custom", config => ...)` to register a factory for a `secretProviders` entry with `kind: my-custom`. The factory receives the manifest entry, including its ID and settings, and returns an `ISecretProvider` with the same ID.

Use `AddTargetTransport(target => ...)` to register a transport selector. Return an `ITargetTransport` for targets that match your configuration, or `null` to try the next selector. Gantry uses the first match, or SSH if none matches. A connection failure does not trigger fallback. Gantry calls selectors only when opening sessions, and may call them concurrently. Use the named overload `AddTargetTransport("winrm", target => ...)` to make the selector available to a named protocol check in `ping`.

For offline host tests, call `builder.DisableDefaultSshTransport()` alongside `AddTargetTransport`. If no selector matches a target when opening its session, Gantry reports an error instead of attempting an SSH connection.

### Record execution history

Register a history sink in the C# host before calling `RunAsync` to record each `plan` and `apply` automatically.

```csharp
using Gantry.Host;

builder.AddHistory(ExecutionHistorySinks.Jsonl("runs.jsonl"));
```

For one invocation, use `gantry plan example --history ./logs/review.jsonl` to append a sanitized record to an extra local JSONL file. The same option works with `apply`. See [execution history](docs/history.md) for other C# sinks and record contents.

### Windows WinRM transport

Add `Gantry.Transport.WinRm` to your host project for Windows targets with a WinRM HTTPS listener on port 5986. The package uses WinRS and Windows PowerShell without installing Gantry on the target. Register it for the Windows targets that use WinRM:

```csharp
using Gantry.Core.Model;
using Gantry.Host;
using Gantry.Transport.WinRm;

var builder = GantryHost.CreateBuilder(args);
var winrm = new WinRmTargetTransport(
    target => new UriBuilder("https", target.Address, 5986, "wsman").Uri,
    target => GetWinRmCredential(target));

builder.AddTargetTransport("winrm", target => target.Os == TargetOs.Windows ? winrm : null);
```

Supply your own `GetWinRmCredential` function that returns a `System.Net.NetworkCredential` from a trusted credential source. The default, `WinRmAuthentication.Integrated`, accepts NTLM and Negotiate HTTP challenges. Select `WinRmAuthentication.Ntlm` for bare NTLM challenges only or `WinRmAuthentication.Negotiate` for Negotiate challenges only. Negotiate can select NTLM or Kerberos. All three require an explicit nonblank password. Select `WinRmAuthentication.Basic` explicitly if your HTTPS listener requires Basic authentication. Certificate validation uses the controller's trust store by default. For an explicitly pinned server, supply `certificateSha256: target => GetWinRmCertificateSha256(target)` with the SHA-256 digest of the expected certificate obtained through a trusted channel. Each root session resolves the endpoint, credentials, and pin once, then retains those values across its child sessions and reboot replacements. Plain HTTP and disabling TLS certificate verification are not supported.

WinRM supports direct Windows targets. SSH proxy configuration does not apply to this transport. The login account needs the permissions required by the pipeline; use a separate account with only the required access. File publication requires an NTFS destination directory that the deployment account trusts. Do not stage secrets under directories that other accounts can rename or replace.

The transport sets the process-wide `System.Net.Security.UseManagedNtlm` switch on Linux. Set the same switch before any other .NET NTLM client starts if the host also uses NTLM outside Gantry. On Windows, the runtime uses Windows authentication. WinRM uses separate PowerShell shells for commands and file operations. Command environment variable names must be unique without regard to case. Cancellation closes the affected shell after bounded attempts to signal and delete it. If the network is unavailable, the server controls when the abandoned shell expires.

WinRM sends and receives file contents in chunks. Files are limited to 47 MiB for both reads and writes. Command output streams have a 64 MiB limit.

The target must allow PowerShell `Add-Type` to compile Gantry's diagnostic writer once when each shell starts. Gantry writes PowerShell error messages, specified categories and recommended actions to stderr. It omits error IDs and calling scripts because Windows PowerShell can copy them in full before Gantry can check their size.

Gantry captures up to 1,048,576 UTF-16 code units each for PowerShell errors and direct console errors per command. The same limit applies to individual console format strings. Gantry checks `StringBuilder` arguments against the remaining space before converting them to strings. If a limit is exceeded, Gantry lets the command finish, discards its output and reports a diagnostic limit error. The session remains available.

### APT package management

Add `Gantry.Modules.Apt` to your host project with `gantry add package Gantry.Modules.Apt` or `dotnet add package Gantry.Modules.Apt`. Use the module in pipelines scoped to Debian or Ubuntu targets with suitable privileges:

```csharp
using Gantry.Modules.Apt;

// Inside a Linux target scope:
scope.EnsureAptPackages(["curl", "ca-certificates"], updateCache: true,
    cacheValidTime: TimeSpan.FromSeconds(3600));
var installed = scope.EnsureAptPackage("nginx", AptPackageState.Latest);
scope.EnsureAptPackage("example-agent", version: "1.2.3-1");
scope.EnsureAptPackage("old-agent", AptPackageState.Absent, purge: true);
scope.ServiceEnsure(scope.Platform.Linux(new SystemdServiceSpec("nginx")),
    restartOnChange: [installed]);
```

Use concrete binary package names without an architecture suffix. The module manages the target's native architecture and architecture-independent packages. `Present` accepts any installed version unless you specify an exact version. `Latest` uses the candidate in the target's current APT cache, including a downgrade selected by APT pinning. `Absent` removes an installed package. The `purge` option removes residual configuration, and `autoremove` removes unused dependencies during removal. To pin several packages to exact installed versions, pass a dictionary of package names and versions to `EnsureAptPackages`. Install and upgrade commands refuse package removals and preserve locally modified dpkg configuration files when dpkg has no default decision. Use an explicit Absent step before installing a conflicting package.

`AptPackageState.UpgradeOnly` installs a missing package and upgrades an installed package only if the cached candidate is newer. It keeps an installed version when the cache offers an older version or has no candidate. The portable `PackageState.Latest` uses this behavior for APT.

Plan reads the package database and cached indexes without changing them. Package helpers default to `updateCache: false`. With `updateCache: true`, Gantry runs `apt-get update` only before a required package change. If any index update fails, the package transaction stops. Each helper returns a change reference for service restarts or conditional reboots.

For Ansible's `cache_valid_time: 3600`, pass `cacheValidTime: TimeSpan.FromSeconds(3600)` with `updateCache: true`. Gantry reuses indexes up to one hour old. Omitting the lifetime or passing zero keeps the usual refresh behavior. A lifetime alone never enables updates. `Latest` still checks the cached candidate, so refresh the indexes separately if you need to discover new versions before planning. [System upgrades](docs/concepts.md#upgrade-apt-systems) can refresh stale indexes even when the simulation finds no package changes.

The repository and pin helpers write deb822 sources and APT preference files. The keyring must already exist on the target.

```csharp
scope.EnsureAptRepository("example", "https://packages.example.invalid/debian",
    ["stable"], ["main"], "/etc/apt/keyrings/example.gpg");
scope.EnsureAptPin("example-agent", ["example-agent"], "version 1.2.*", 900);
```

### Docker Compose stacks

Add `Gantry.Modules.Docker` to your host project. Targets need Docker with the Compose v2 plugin and permission to manage the project.

```csharp
using Gantry.Modules.Docker;

// Inside a target scope:
s.EnsureComposeStack(["/opt/app/compose.yaml", "/opt/app/compose.prod.yaml"],
    projectName: "app", pull: ComposePullPolicy.Missing,
    removeOrphans: true, wait: true, waitTimeout: TimeSpan.FromMinutes(2));

// Alternatively, recreate the stack when a managed bind-mounted configuration file changes.
var config = s.WriteFile(s.Platform.Linux("/opt/app/config.json"), "{}"u8.ToArray());
s.EnsureComposeStack("/opt/app/compose.yaml", projectName: "app",
    recreateOnChange: [config]);
```

`Running` creates or starts missing and stopped services, and reconciles unhealthy containers and changed service configuration. A dependency with `condition: service_completed_successfully` satisfies Running after a successful exit. Health recovery and changed recreation triggers can recreate the entire selected stack. `Stopped` stops the stack without removing its containers. `Absent` removes the stack with `docker compose down`, including declared project networks left after container removal. Pass `removeVolumes: true` only if you intend to delete its Compose-managed volumes. The optional `workingDirectory`, `envFile`, and `profiles` select the Compose configuration for both the probe and apply. Services in disabled profiles remain outside the desired state. Use `profiles: ["*"]` to select all profiles. One-off containers created with `docker compose run` do not determine whether reconciliation is needed. `pull` controls image pulling during a required `up`, not image polling on an otherwise current stack.

Plan reads the current Compose configuration and container state without starting, stopping, pulling, or removing anything. Gantry defers the probe when earlier pending writes could affect its result or when it depends on an apply result. Apply probes again after those writes. The returned `ValueRef<ChangeResult>` reports whether apply made a change. Pass file change references in `recreateOnChange` to recreate containers when their external configuration changes.

Set `removeOrphans: true` to remove containers for services no longer declared in the Compose project. By default the module disables orphan removal, even when `COMPOSE_REMOVE_ORPHANS` is set on the target. Compose requires at least one selected service for orphan removal during `up`.

The probe compares service configuration, not the image digest currently assigned to a mutable local tag. To deploy a new image under an unchanged tag, use an explicit `recreateOnChange` trigger. Set `pull: ComposePullPolicy.Always` to refresh the image during that reconciliation.

### Linux accounts and scheduled jobs

Add `Gantry.Modules.Linux` to your host project with `gantry add package Gantry.Modules.Linux` or `dotnet add package Gantry.Modules.Linux`. Use these operations in scopes that select Linux targets, with an account authorized to manage the requested resources. They require a POSIX `sh` session, GNU coreutils (including `id -z` and `stat -c`), `getent`, and the shadow account tools for account management. Use the systemd, cron, and sudoers operations only on targets with the corresponding tools installed.

The module provides `EnsureLinuxGroup`, `EnsureLinuxUser`, `EnsureAuthorizedKeys`, `EnsureSudoersRule`, `EnsureCronJob`, and `EnsureSystemdTimer`. Set `LinuxResourceState.Absent` to remove a managed resource. Plan probes the current state without making changes. Apply reconciles the desired state. Plan defers actions that depend on write results, including timer reload and activation.

```csharp
using Gantry.Modules.Linux;

// Inside a Linux target scope:
scope.EnsureLinuxGroup("reporting");
scope.EnsureLinuxUser("reporter", primaryGroup: "reporting", home: "/home/reporter", createHome: true);
scope.EnsureCronJob("report_check", "15 3 * * *", "reporter", "/usr/bin/true");
scope.EnsureSystemdTimer("report_check", "/usr/bin/true", "daily");
scope.EnsureCronJob("old_report_check", state: LinuxResourceState.Absent);
```

Unspecified account attributes are left unmanaged on existing accounts. A supplied supplementary group list replaces the existing supplementary groups. `system: true` applies on creation only. Set `createHome: true` or `createHome: false` to explicitly create or omit the home directory on account creation. The default uses the target's `useradd` defaults. User removal preserves the home directory, and setting a different home path does not move files. Account ID changes do not migrate arbitrary file ownership.

`EnsureAuthorizedKeys(user, group, homePath, keys)` manages the complete `authorized_keys` file by default. Supply an explicit list of bare public keys. In exclusive mode an empty list intentionally removes all entries. Use `exclusive: false` to preserve existing entries and append only missing keys. Additive mode matches keys by type and decoded base64 blob, regardless of comments or leading key options (preserving existing restricted entries). An empty additive list preserves existing entries. `Absent` removes the entire file in either mode. Key validation checks the encoded public key structure but cannot confirm that a corresponding private key exists. Run it through a target session that trusts the entire destination path, typically a session authenticated as the home directory owner. Gantry rejects unsafe staging paths in another account's home directory. Do not bypass this check by changing permissions on the home directory. Use an independent authorized session for system-wide administration.

`EnsureSudoersRule(id, rule)` manages a dedicated drop-in with one explicit user or group rule. Sudoers rules are validated by `visudo` before publication. Validation checks syntax, not whether the rule grants the intended permissions. Keep a separate administrative login available while changing sudoers or SSH access. Use only the access required by the managed account.

The systemd timer owns both unit files with the specified ID. Supply a systemd `ExecStart` expression and calendar expression. The oneshot service uses the system manager's default execution identity. For custom units, call `EnsureSystemdTimer(id, units: (serviceContent, timerContent))` with complete unit text. The timer must target the paired service and use `WantedBy=timers.target`; the module manages only the direct timer installation links. Do not declare other installation targets, aliases, or `Also` directives. Removing the timer stops and disables it, but does not stop a oneshot service that is already running. A cron command uses normal cron syntax, including `%` handling.

### Optional secret provider packages

Install and register the provider your host uses. Each guide covers registration, environment settings, and secret references.

| Package | Guide |
| --- | --- |
| `Gantry.Secrets.AzureKeyVault` | [Azure Key Vault](docs/azure-key-vault.md) |
| `Gantry.Secrets.OpenBao` | [OpenBao](docs/openbao.md) |
| `Gantry.Secrets.Infisical` | [Infisical](docs/infisical.md) |
| `Gantry.Secrets.Passbolt` | [Passbolt](docs/passbolt.md) |
| `Gantry.Secrets.CyberArk` | [CyberArk Central Credential Provider](#cyberark-central-credential-provider-ccp) |

### CyberArk Central Credential Provider (CCP)

Add the `Gantry.Secrets.CyberArk` NuGet package to your host project. Register the provider in `Program.cs` before calling `RunAsync`:

```csharp
using Gantry.Secrets.CyberArk;

// On your existing GantryHostBuilder:
builder.AddCyberArkSecretProvider();
```

Configure the CCP connection in your environment YAML:

```yaml
secretProviders:
  - id: ccp
    kind: cyberark
    settings:
      baseUrl: https://ccp.example.com
      appId: gantry-deploy
      timeoutSeconds: 30
      reason: Deployment
      clientCertificatePath: /secure/gantry.pfx
      clientCertificatePassphraseEnv: CCP_CERT_PASSPHRASE
```

`baseUrl` is the HTTPS server URL, with an optional deployment path prefix, before `/AIMWebService/api/Accounts`. `appId` is the CCP application ID. All other settings are optional. The default timeout is 30 seconds. For client certificate authentication, use a PFX file, a combined PEM file containing the certificate and private key, or a PEM certificate with `clientCertificateKeyPath` for a separate PEM private key. Encrypted private keys are supported. Supply a passphrase through `clientCertificatePassphraseEnv` rather than `clientCertificatePassphrase` in committed YAML. Protect the private key and limit the CCP application's permissions to the accounts Gantry needs. TLS server certificate validation stays enabled. `allowInsecureHttp: true` permits plaintext HTTP without a client certificate. Use this option only for local testing.

Reference an account using `new SecretRef("ccp", "DeploymentSafe/Database", "latest")`. For folders, query selectors or other response fields, use the query form:

- `Safe=DeploymentSafe&Folder=Root&Object=Database`
- `Query=Safe%3DDeploymentSafe%3BObject%3DDatabase`
- `Safe=DeploymentSafe&Object=Database&field=UserName&Reason=Deployment`

Pipeline secret references reject whitespace in the short key. For values containing spaces, use the query form with percent-encoded values, for example `Safe=Team%20A&Object=Database`. Percent-encode special characters in query values. [CyberArk's CCP GET documentation](https://docs.cyberark.com/credential-providers/latest/en/content/ccp/calling-the-web-service-using-rest.htm) lists `+`, `&` and `%` as unsupported in URL values. Gantry's mock tests verify URI encoding, not CCP acceptance of those characters. The query form accepts an optional leading `?`. Use `Safe` and `Object` together, with an optional `Folder`, or use `Query` alone as the account selector. The optional `field` selects a string property in the CCP response and defaults to `Content`. Gantry rejects response bodies larger than 1 MiB (1,048,576 bytes). The optional `Reason` overrides the configured `reason`. Use `latest` for the version, since CCP account retrieval does not support pinned versions through this provider.

The host's `check` command recognizes the registered `cyberark` kind but does not construct custom providers or validate their settings. Provider configuration, authentication and connectivity are checked when a plan or apply first resolves a secret. Do not log secret references, CCP responses or client certificate passphrases.

### Windows packages and features

Add the standalone `Gantry.Modules.Windows` NuGet package to your pipeline project. Use it in a scope that selects Windows targets.

```csharp
using Gantry.Core.Ir;
using Gantry.Modules.Windows;

// In a Windows target scope:
var package = s.EnsurePackage(new WindowsInstaller(@"C:\Installers\example.msi")
{
    ProductCode = "{C8FBEA5B-CF27-4DE9-A522-D36A41B9902B}"
});

var feature = s.EnsureWindowsFeature(new WindowsFeature("Web-Server")
{
    IncludeManagementTools = true
});

// Reboot only when a successful operation reports that a reboot is required.
var reboot = s.Compute(package, feature,
    (p, f) => new ChangeResult(p.RebootRequired || f.RebootRequired));
s.Reboot(ifChanged: [reboot]);
```

Both extensions return `ValueRef<ChangeResult>`. Server Manager can report that a reboot might be needed. Gantry treats that result as `RebootRequired = true` to avoid skipping a needed reboot. Use the returned values directly in `s.Reboot(ifChanged: [package, feature])` to reboot after any actual change instead. Neither operation automatically reboots. Plan probes state without installing or removing anything. Apply probes again before making a change.

`EnsurePackage` supports machine-wide MSI and EXE installers. Supply exactly one MSI `ProductCode` or exact `UninstallKeyName` (not a display name). Gantry checks both registry views. Presence of the key is the desired state, not a version or installation health check. MSI always uses `/quiet /norestart`; supply additional public MSI properties as separate `NAME=value` strings. Redundant silent switches are accepted. Other MSI switches, reboot overrides, literal double quotes in property values and values containing whitespace with a trailing backslash are rejected. For an EXE, supply the vendor's silent arguments as separate strings.

The default `AcceptedExitCodes` are 0 and 3010. Gantry verifies the registry key after an ordinary successful installation. By default, code 3010 sets `RebootRequired` when accepted and permits the key to appear after reboot. Set `RebootRequiredExitCodes` to a subset of `AcceptedExitCodes` to classify vendor-specific codes, or use an empty list to disable the classification. Both properties accept Win32 exit codes from 0 through 65535. Run another plan after reboot to verify convergence. Gantry reserves exit codes 65536 and 65537 for a rejected installer exit code of zero and an accepted ordinary exit with a missing registry key, respectively. If an installer itself returns either reserved code, Gantry reports 65538.

Use a trusted installer on a fixed local drive in a directory tree controlled by administrators. `RunAsAdmin = true` uses a temporary SYSTEM task from an already elevated administrator session. It does not bypass UAC. The installer must wait for completion, return its exit code, and suppress automatic reboot. Do not put secrets in arguments. The default installer timeout is 30 minutes. The scheduled task has an execution limit and expires. After a disconnected apply, verify state before retrying.

`EnsureWindowsFeature` uses Server Manager by default. Set `Installed = false` to remove a feature. Use `IncludeManagementTools`, `IncludeAllSubFeature` and `Source` as installation options. Set `Backend = WindowsFeatureBackend.Dism` for Windows optional features, such as `NetFx3`. The DISM backend does not support the Server Manager management tools or subfeature switches. An elevated session with the selected feature API installed is required. Feature mutations have a 30-minute default `Timeout`, which you can override.

#### WinGet package management

Use the WinGet helpers from the `Gantry.Modules.Windows` NuGet package in a Windows target scope. In a file-based host, run `gantry add package Gantry.Modules.Windows --version 0.7.0`. In an SDK-style project, add a `PackageReference` at the same version as `Gantry.Host`.

```csharp
using Gantry.Modules.Windows;

scope.EnsureWinGetPackage("7zip.7zip");
scope.EnsureWinGetPackages(["Git.Git", "Microsoft.PowerToys"], WinGetPackageState.Latest);
```

`EnsureWinGetPackage(string package, WinGetPackageState state = WinGetPackageState.Present, string? version = null, string? name = null)` takes an exact package ID from the `winget` source. `EnsureWinGetPackages(IEnumerable<string> packages, WinGetPackageState state = WinGetPackageState.Present, string? name = null)` applies one state to a batch of IDs. Both return `ValueRef<ChangeResult>`. The optional `name` labels the Gantry step.

`Present` installs a missing package and accepts any installed version, including `Unknown`, without a pin. Use `version` with `Present` to require an exact version. Gantry can install that version or use a supported upgrade. A downgrade requires manual intervention. `Latest` installs a missing package or upgrades an installed package when WinGet offers an upgrade. `Absent` removes the package if installed. For an installed package, `Absent`, `Latest`, and exact pins require WinGet to report a known installed version.

Each WinGet install, upgrade, or uninstall invocation times out after 10 minutes. A separate installer or uninstaller process may continue running. Check the process and package state before retrying.

The Windows session account needs App Installer registered and a preinitialized `winget` source. Gantry resolves `winget.exe` on the session's PATH first. If PATH omits it, Gantry uses the session account's `Microsoft\WindowsApps\winget.exe` alias under its LocalApplicationData known folder. Gantry passes `--output-locale en-US` for the English output it parses. This option requires WinGet 1.30 or later. [WinGet 1.30 release notes](https://github.com/microsoft/winget-cli/releases/tag/v1.30.320)

Disable automatic source refresh for the session account by setting `source.autoUpdateIntervalInMinutes` to `0`. Prepare any required agreements before running Gantry. Gantry runs WinGet without interaction and never accepts source or package agreements automatically. Use an account with the permissions required by the package installer or uninstaller. For the shared package API, set `packageManager: winget` on Windows targets. See [portable packages](docs/packages.md) and [WinGet integration tests](docs/winget-feasibility.md).

For WinGet over WinRM, set `WinRmTargetTransport.LoadUserProfile` to `true` so WinGet can access `LOCALAPPDATA` and the session account's App Installer files. See the [WinRM transport example for WinGet](docs/winget-feasibility.md#fixture-prerequisites).

## Unit test your pipelines with `Gantry.Testing`

Use `Gantry.Testing` in a test project to run the real pipeline engine against in-memory targets. Tests need no SSH connection or secret provider.

For a solution created by `gantry init`, create an xUnit project directly beneath the solution root:

```sh
dotnet new xunit --framework net11.0 -o PipelineTests
dotnet add PipelineTests/PipelineTests.csproj package Gantry.Testing
```

Add these source references to `PipelineTests/PipelineTests.csproj` so tests compile the actual pipeline and module source files, including internal project classes:

```xml
<ItemGroup>
  <Compile Include="../projects/**/*.cs" />
  <Compile Include="../modules/**/*.cs" />
</ItemGroup>
```

Do not include the file-based host `gantry.cs`. If you use a conventional pipeline project instead, add a project reference to it and expose the pipeline factory to your tests.

The following test calls the scaffolded `ExampleProject.Build()` factory:

```csharp
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Testing;
using Xunit;

public class ExampleTests
{
    [Fact]
    public async Task HostnameProbeSucceeds()
    {
        var fixture = new PipelineFixture()
            .WithTarget(new TargetHost("example-01", "192.0.2.10", TargetOs.Linux) { Groups = ["example"] },
                target => target.WithCommandResponse("hostname",
                    new CommandResult(0, "example-01", "")));

        var plan = await fixture.PlanAsync(ExampleProject.Build());
        plan.AssertSucceeded()
            .AssertStep("example-01", "Check hostname", PlanDisposition.NoChange);

        var apply = await fixture.ApplyAsync(ExampleProject.Build());
        apply.AssertSucceeded();
        fixture.Target("example-01").AssertCommandInvoked("hostname", count: 3);
    }
}
```

Run the tests without any live targets:

```sh
dotnet test PipelineTests
```

For factories that accept an input dictionary, set values with `WithInput` and pass the factory itself to `PlanAsync` or `ApplyAsync`. Seed an individual target with `WithFile`, `WithService`, and `WithCommandResponse`. Supply fake secret values with `WithSecret` and the matching `SecretRef`, including its version.

Use a command predicate when the same script takes different environment variables or timeouts:

```csharp
var target = fixture.Target("example-01");
target.WithCommandResponse(command => command.Script == "check-status" &&
    command.Environment?.GetValueOrDefault("COMPONENT") == "api",
    new CommandResult(0, "ready", ""));
```

The first matching predicate in registration order takes precedence over exact script responses and built-in simulation. If no predicate matches, exact script matching and built-in simulation work as before. `WithCommandResponses` accepts either a script or a predicate and returns responses in order, repeating the last response on subsequent matches. `AssertCommandInvoked` also accepts a predicate and an optional count. Both evaluate the recorded command snapshot. `Dictionary`, `ConcurrentDictionary`, `SortedDictionary`, `SortedList`, immutable and frozen dictionaries retain their key comparer. Other environment dictionaries use ordinal key matching in the snapshot.

Plan runs read-only probes without changing fixture state. Assert intended changes with `plan.AssertChanged(targetId, stepName)`, then assert actual files and services with `fixture.Target(targetId).AssertFile(path, content)` and `AssertService(name, state)` after apply. `AssertIdempotentAsync(pipeline)` applies twice and fails if the second run reports changes, failures, or recoveries. If you pass a factory, the helper rebuilds the pipeline for each apply. Run a fixture sequentially. Targets retain their state and command history between runs. Apply includes a preflight plan, so read-only probes can execute twice per apply.

Commands not handled by the fixture's built-in behavior or an explicit `WithCommandResponse` cause the run to fail, even if a pipeline rescue block recovers. A response predicate that throws also fails the run. Call `AssertSucceeded()` on each result so an unexpected command fails the test. The fixture does not execute arbitrary shell scripts.

## Project interfaces

| Project | Core interfaces |
| --- | --- |
| Gantry.Transport.Ssh | [ITargetTransport and ITargetSession](src/Gantry.Core/Abstractions/Transport.cs) |
| Gantry.Transport.WinRm | [ITargetTransport and ITargetSession](src/Gantry.Core/Abstractions/Transport.cs) |
| Gantry.Secrets | [ISecretProvider, ISecretResolver, SecretResolveResult and SecretLease](src/Gantry.Core/Abstractions/Secrets.cs) |
| Gantry.Engine | [IGantryEngine and result types](src/Gantry.Core/Abstractions/Engine.cs), [IR](src/Gantry.Core/Ir), [IValueReader](src/Gantry.Core/Ir/ValueRef.cs) |
| Gantry.Host | [GantryHost and GantryHostBuilder](src/Gantry.Host/GantryHost.cs) |

- The engine resolves selectors against the environment inventory. It waits for a scope's cohort before starting the next sibling. The inventory order determines batch and serial order.
- `DeleteFile` removes a file or symbolic link and leaves its target intact. An absent path needs no change. Gantry refuses directories.
- `Compute` and `TransformFile` take up to four typed inputs or a collection of dependencies and an `IValueReader`. See [rendering with C# and Fluid](docs/rendering.md).
- To report a deliberate failure, throw `PipelineFailureException` with a public code, safe message and optional suggestion. Use only text intended for operators. Gantry hides unexpected callback exceptions.
- Output handles use reference identity. The engine resolves a handle in the current target and execution scope. An output that depends on an apply-only operation is deferred during planning. Don't infer a runtime value from the handle's name.
- In a scope, `Target()` supplies the selected host and `TargetVar<T>(name)` supplies a typed inventory variable. Pass either handle to `Compute` to build per-host file paths, contents, or shell commands. Check validates each referenced variable against the selected hosts.
- The root transport session defaults to `sh` on Linux and `pwsh` on Windows. A child session with no shell specified inherits its parent's shell kind. That child has its own shell state and stays open through init and body. `ReadExec` declares a read-only probe. `ExecWrite`, including `SessionBuilder.Exec`, executes during apply. Plan defers session work whose required initialization is apply-only.
- Linux SSH runs ordinary commands in a subshell. An explicit child session keeps unscoped shell state by default. Set `ShellCommand.PreserveShellState` to `true` to carry state across root commands, or to `false` to run a child command in a subshell. Commands that retain shell state run in a POSIX conditional, which suppresses `set -e`.
- Apply reads each transform's current file after preceding operations. Publication checks the revision under a target-side lock and atomically renames the staged file. The lock coordinates Gantry writers. A writer that ignores the lock can still modify the destination between the digest check and rename.
- File publication requires an existing destination directory trusted by the deployment account. Linux uses GNU coreutils, Bash and `flock`. Windows stages on NTFS and publishes the staged file with its ACL.
- Gantry records a stop before dispatch when the service is running. On cancellation or a lost stop response, Gantry gets up to 15 seconds to reconnect and restore previously running services.
- `Reboot` schedules a target restart during apply. Use it at the pipeline or host scope level, outside named `Session` blocks. Pass `ifChanged: [change]` to reboot only if the referenced operation changed the target. Plan reports the intended reboot without restarting the host. Apply uses `timeout` (five minutes by default) for the initial boot identity probe, restart request, old connection cleanup, SSH reconnect, changed boot identity check, and required elevation check. Cleanup of an abandoned SSH operation can finish after the timeout. Gantry opens a fresh root shell after reboot; previous shell state does not survive.
- `WaitUntil` polls a read-only command, service state, or file until a predicate succeeds. Plan defers the wait without executing the probe. Apply returns the successful probe result or fails at the timeout. See [Wait for readiness](docs/concepts.md#wait-for-readiness).
- `Reconcile` lets modules report a resource's current drift in plan and run a write command only when apply detects drift. It returns a change reference for service restarts and reboots. See [Reconcile custom resources](docs/concepts.md#reconcile-custom-resources).
- The resolver routes by provider ID. `SecretResolveResult.Ok` transfers ownership of a `SecretLease`. `SecretResolveResult.Failure` carries a failure kind, public code, safe message and optional suggestion. The consumer disposes the lease after the last read. Compare secret content with a controller-held HMAC key. Keep secret content, digests, and raw command output out of plans and events.
