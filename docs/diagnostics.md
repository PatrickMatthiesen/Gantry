# Inventory and connection diagnostics

Use `gantry inventory` to see which targets the YAML defines. Run `gantry doctor` to check the local .NET SDK, SSH identities and required host key pins. Both commands read the solution without building or running its host or connecting to targets.

```sh
gantry inventory --env dev --graph
gantry inventory --env dev --target 'web*' --project web --json
gantry doctor --env dev --solution ./gantry.solution.yaml
```

All three commands accept `--solution <path>`, `--env <name>`, `--target <glob>`, `--project <name>` and `--json`. Use a manifest file or its directory for `--solution`. If you omit it, Gantry searches the current directory and its parents. Target globs match IDs and addresses without case sensitivity. Quote globs so the shell passes them to Gantry.

Inventory and doctor use `--env` first, then `GANTRY_ENV`. With a target filter and neither set, Gantry looks for a unique matching environment. With `--project`, it checks only that project's merged inventory in each environment where the project has an overlay. If several environments match, Gantry lists them and asks for `--env`. Without a target filter, Gantry uses the default or only environment.

## Read the static inventory

Inventory shows the shared environment and each merged project overlay for that environment. A target may occur in multiple views. The address, port and proxy can vary by view. Use `--project <name>` to select one project overlay. The project name is the overlay directory name.

`--graph` groups target IDs by group within each inventory view. The target entries show the declared SSH route, including the proxy ID, kind and endpoint when configured. The JSON graph adds group names and target IDs to each inventory view.

Pipeline selectors, code that registers a transport and credentials supplied by the solution host require runtime inspection. Diagnostics omit inputs, target variables, private key paths, fingerprints and secret provider settings from the report. Inventory still includes operational metadata such as target names and addresses.

## Check the controller

Doctor checks whether the declared or discovered host file exists. It runs `dotnet --version` in the host directory, or the solution directory if Gantry finds no host. This checks SDK selection and the .NET 11 minimum without evaluating the project or restoring packages.

For each selected inventory target, doctor checks whether the default SSH transport can read its private key without a passphrase and whether the required host key pins have SHA-256 fingerprint syntax. Default SSH uses `GANTRY_SSH_PRIVATE_KEY` or the first available default identity among `~/.ssh/id_ed25519`, `~/.ssh/id_ecdsa` and `~/.ssh/id_rsa`. A proxy can use its own `identityKey`.

A direct route needs a target pin. Set `sshHostKeySha256` in target variables or `GANTRY_SSH_HOST_KEY_SHA256` in the controller environment. A jump route also needs a pin for the jump host. A PAM proxy route needs the proxy pin. Set proxy pins with `hostKeySha256`.

A successful doctor report confirms local prerequisites. Host key verification, authentication, reachability and shell startup require a live connection.

## Verify explicitly selected targets with SSH

```sh
gantry ping --env dev --target web01 --project web --default-ssh
gantry ping --env dev --target 'web*' --project web --default-ssh --json
```

Ping requires explicit `--env` and `--target`. It opens and closes a standard Gantry SSH session for each selected target. This checks SSH authentication, the configured host key pins and route, and the startup of the target shell. It also checks configured Linux elevation and opens SFTP where the default SSH transport requires it. Ping runs no pipeline steps.

If the solution declares or has a discoverable host, pass `--default-ssh` to explicitly choose the built-in SSH transport. The solution host can register other transports or provide different credentials. Ping covers only the default SSH route and reports which mode it used.

If the same selected target ID resolves to different SSH settings across views, ping stops before opening any sessions. Choose one project overlay or match a specific address. Each selected target with valid local SSH prerequisites gets a connection attempt, and ping returns a failure if any target fails.

With `--json`, these commands emit one JSON object with the command, mode, success flag and check results. Inventory also includes the inventory views. Exit codes are `0` for success, `1` for a failed check or invalid selection, and `130` for cancellation.
