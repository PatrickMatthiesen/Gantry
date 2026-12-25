# Discover Gantry commands and operations

The standalone `gantry` CLI includes a catalog of first-party operations. You can use these commands in any directory. They read metadata shipped with Gantry and require no solution, module packages, credentials, or target connections. Discovery never builds or runs a solution host.

| Command | Output |
| --- | --- |
| `gantry modules` | Package names, platforms and operations for the built-in catalog. |
| `gantry docs <operation>` | C# overloads, examples, repeat behavior and plan behavior for one operation. |
| `gantry capabilities` | Supported target operating systems, execution phases, transports, built-in and optional secret providers, schemas and shells. |
| `gantry schema [name]` | A JSON Schema for a Gantry configuration file. |
| `gantry completion <shell>` | A shell completion script. |

```sh
gantry modules
gantry docs WriteFile
gantry docs Dnf.EnsureDnfPackage
gantry docs Facts.OsVersion
gantry capabilities --json
```

Operation names are case-insensitive. Qualify an operation with its module ID, namespace, or declaring type when needed. For example, `apt.EnsureAptPackage` and `Gantry.Modules.Apt.AptPackageExtensions.EnsureAptPackage` refer to the same API. Import the listed namespace for extension methods. Examples use `scope` for a target scope, `pipeline` for a pipeline builder, `session` for a named shell session, and `builder` for a host builder.

The catalog describes the APIs from this Gantry version. Check project references and host code for installed packages, custom operations, and registered transports or providers. Target requirements such as DNF and RPM, Docker Compose, or the Windows feature APIs apply when you run a pipeline. See the [DNF guide](dnf.md).

## Inspect a pipeline offline

Run `gantry show deploy --details --env dev` in a trusted solution. Gantry builds the host and displays declared settings without connecting to targets, running probes or evaluating step callbacks. Use `--json` for structured output. Runtime values appear as `unresolved`.

Details include bounded, single-line previews of static shell commands and file validators. Gantry masks recognized credentials and sensitive configuration literals. It omits command text for redacted steps, commands with secret bindings and requests using `--redact`. Access, elevation, timeout and shell state settings remain visible. Keep secrets out of scripts, names and public inspection metadata. See [redaction](redaction.md).

## JSON output and configuration schemas

`--json` emits one JSON object. The object has `schemaVersion`, `command`, `success`, and either `result` or `error`. Version `1` responses use camel-case field names. An error contains a `code` and a `message`, and the CLI exits with a nonzero status. `completion --json` returns `result.shell` and `result.script`. `schema --json` returns `result.name` and `result.schema`.

`gantry schema` defaults to the `solution` schema. Use the command without `--json` to save a JSON Schema document directly.

| Schema name | Configuration file |
| --- | --- |
| `solution` | `gantry.solution.yaml` |
| `environment` | `environments/<name>.yaml` or `environments/<name>/env.yaml` |
| `project` | `projects/<project>/config.yaml` |
| `project-environment` | `projects/<project>/envs/<name>.yaml` |

```sh
gantry schema environment > environment.schema.json
```

Each schema uses JSON Schema Draft 2020-12. The schemas describe individual file structure, including target fields, SSH proxies and input field declarations. Gantry checks rules that depend on resolved values, overlays, paths or pipeline code during normal validation.

## Shell completion

Load the script in your current shell. Add the same commands to your shell startup file to load it in future sessions.

```bash
source <(gantry completion bash)
```

```zsh
autoload -Uz compinit
compinit
source <(gantry completion zsh)
```

```fish
gantry completion fish | source
```

```powershell
gantry completion powershell | Out-String | Invoke-Expression
```

Completion suggests CLI commands and flags and the catalog values for `docs`, `schema`, and `completion`. The scripts work from the metadata present when generated. Project-specific pipeline, target, and environment names take manual input.
