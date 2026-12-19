# Inventory and connection diagnostics

Use `gantry inventory` to see which targets the YAML defines. Run `gantry doctor` to check the local .NET SDK, SSH identities and required host key pins. Both commands read the solution without building or running its host or connecting to targets.

```sh
gantry inventory --env dev --graph
gantry inventory --env dev --target 'web*' --project web --json
gantry doctor --env dev --solution ./gantry.solution.yaml
gantry doctor --offline --env demo --json
```

All three commands accept `--solution <path>`, `--env <name>`, `--target <glob>`, `--project <name>` and `--json`. Use a manifest file or its directory for `--solution`. If you omit it, Gantry searches the current directory and its parents. Target globs match IDs and addresses without case sensitivity. Quote globs so the shell passes them to Gantry.

Inventory and doctor use `--env` first, then `GANTRY_ENV`. With a target filter and neither set, Gantry looks for a unique matching environment. With `--project`, it checks only that project's merged inventory in each environment where the project has an overlay. If several environments match, Gantry lists them and asks for `--env`. Without a target filter, Gantry uses the default or only environment.

## Read the static inventory

Inventory shows the shared environment and each merged project overlay for that environment. A target may occur in multiple views. The address, port and proxy can vary by view. Use `--project <name>` to select one project overlay. The project name is the overlay directory name.

Each target in the JSON report includes its effective `requiredProtocols` list. The terminal shows the list for targets that require protocols.

`--graph` groups target IDs by group within each inventory view. The target entries show the declared SSH route, including the proxy ID, kind and endpoint when configured. The JSON graph adds group names and target IDs to each inventory view.

Pipeline selectors, code that registers a transport and credentials supplied by the solution host require runtime inspection. Diagnostics omit inputs, target variables, private key paths, fingerprints and secret provider settings from the report. Inventory still includes operational metadata such as target names and addresses.

## Check the controller

Doctor checks whether the declared or discovered host file exists. It runs `dotnet --version` in the host directory, or the solution directory if Gantry finds no host. This checks SDK selection and the .NET 11 minimum without evaluating the project or restoring packages.

For each selected inventory target, doctor checks whether the default SSH transport can read its private key without a passphrase and whether the required host key pins have SHA-256 fingerprint syntax. Default SSH uses `GANTRY_SSH_PRIVATE_KEY` or the first available default identity among `~/.ssh/id_ed25519`, `~/.ssh/id_ecdsa` and `~/.ssh/id_rsa`. A proxy can use its own `identityKey`.

A direct route needs a target pin. Set `sshHostKeySha256` in target variables or `GANTRY_SSH_HOST_KEY_SHA256` in the controller environment. A jump route also needs a pin for the jump host. A PAM proxy route needs the proxy pin. Set proxy pins with `hostKeySha256`.

A successful default doctor report confirms local prerequisites. Host key verification, authentication, reachability and shell startup require a live connection.

## Check a fixture without SSH

Use `gantry doctor --offline` for a fixture that calls `DisableDefaultSshTransport()` and registers an in-memory transport. Doctor reads the YAML without running the host, so it cannot infer the transport from the host's C# code. You must pass `--offline` on each invocation that should skip SSH prerequisites.

Doctor still checks the solution, environment and target selection, host file, local SDK and SSH proxy configuration. The console and JSON reports mark `SSH_CREDENTIAL_CHECKS_SKIPPED` as `skipped`. Doctor skips private key and host key pin checks for targets and proxies. Offline success does not establish that a transport can open a session.

## Verify explicitly selected targets

```sh
gantry ping --env dev --target web01 --project web
gantry ping --env dev --target 'web*' --project web --json
```

Ping requires explicit `--env` and `--target`. When the solution has a C# host, Gantry builds and runs it as needed. Ping opens and closes a session for each selected target using the deployment transport selectors, registration order and SSH fallback. The session checks reachability, authentication and startup. Built-in SSH also verifies host key pins and checks configured elevation and file transfer during startup. Ping runs no pipeline steps. Existing solutions with a v0.4.0 host need the [host package update](../README.md#upgrade-from-v040-to-v050) to use `ping`.

The host can register a transport with a protocol name. For example, `builder.AddTargetTransport("winrm", SelectWinRm)` registers a selector that returns a configured WinRM transport for targets it supports. Protocol names are case-insensitive. Call `DisableDefaultSshTransport()` in the host to require a matching selector. A solution with no declared or discoverable host uses built-in SSH.

Set the optional `requiredProtocols` list on a target to test additional protocols during ping. This list inherits across inventory layers. Set it to `[]` to clear the inherited list.

```yaml
targets:
  - id: windows01
    address: windows01.example.com
    os: windows
    requiredProtocols: [ssh, winrm]
```

Ping checks the deployment transport and each required protocol. A required protocol needs a matching named selector. The built-in SSH transport can satisfy `ssh` when SSH fallback is enabled. If several checks use the same transport instance, Gantry opens one session and reports the result for each protocol. Ping fails if any session check fails or a required protocol has no matching transport.

If the same selected target ID has different settings across inventory views, ping stops before opening sessions. Choose one project overlay or match a specific address.

With `--json`, these commands emit one JSON object with the command, mode, success flag and check results. Ping uses the `transport` mode and includes the protocol name when available. Inventory also includes the inventory views. Exit codes are `0` for success, `1` for a failed check or invalid selection, and `130` for cancellation.
