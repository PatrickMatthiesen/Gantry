# Gantry concepts

The glossary describes Gantry's model. The configuration, schema, and CLI sections describe the v0.2 design. The model defines the contracts for the loader, engine, and CLI to implement.

## Glossary

| Gantry term | Meaning | Closest Ansible equivalent |
| --- | --- | --- |
| Solution | The manifest and the projects and environments it registers. | A repository with playbooks and inventories. |
| Environment | A named inventory of targets, shared inputs, and secret providers. | An inventory with its variables. |
| Project | A C# project that defines one or more pipelines. Each pipeline uses its registered project configuration folder within an environment. | A collection or playbook project. |
| Pipeline | A named sequence of operations and control steps defined with the C# builder. | A playbook. |
| Module | A reusable unit of automation that a pipeline calls. | A module for an operation, or a role for a group of tasks. |
| Target | A host with an ID, connection address, OS, groups, and variables. | An inventory host with host variables. |
| Scope / Session | A scope selects hosts for a block of steps. A session runs a block in a persistent shell on each selected host, with its own initialization and shell state. | A play's host selection and a task block. Shell state persists across steps in a Gantry session. |

## Four configuration layers

The four file layers are solution defaults, environment, project, and target. CLI overrides take precedence where a command supports them.

| Precedence, from lowest to highest | Source |
| --- | --- |
| Solution defaults | `defaults` in `gantry.solution.yaml`. |
| Environment | Shared inputs and inventory in the environment YAML. |
| Project | `config.yaml` in the environment's project folder. These settings apply to the selected project's pipelines. |
| Target | Host-specific overrides in the inventory entry or the project's optional host file. |
| CLI | Explicit flags for the current invocation. |

A later layer wins when it defines the same key in the same scope. A host override applies only to that host. Use a flat inventory for shared inputs and inline host variables.

```text
gantry.solution.yaml
environments/
  env.yaml                  # inputs and targets, with variables on each host
```

The folder layout keeps shared inventory in `env.yaml` and gives each project a place for overrides. The optional host file uses the inventory host ID as its filename.

```text
gantry.solution.yaml
environments/
  home/
    env.yaml                # shared inputs and inventory for home
    metrics/
      config.yaml           # metrics project settings
      panel01.yaml          # optional overrides for target panel01
```

Use `gantry check --pipeline metrics-service --explain` to see the winning value for each key, its scope, the layer that supplied it, and the source file and line if available. For example, the `fqdn` key in `target:panel01` can come from the target layer at `environments/home/metrics/panel01.yaml:3`. The terminal and `--json` output redact secret references.

## Three schema levels

Gantry validates built-in fields, including a target's `id`, `address`, `os`, and `port`. User-defined schemas validate values after Gantry resolves the configuration layers.

1. **Environment schema.** The solution can require shared inputs such as `dnsDomain`.
2. **Target schema.** The solution or project can require host variables such as `ip` or `fqdn`. A rule without a group applies to every target. A rule with a group applies to members of that group. A target must satisfy every applicable rule.
3. **Pipeline input schema.** The pipeline declares the input keys and types it consumes, including which values are required.

Environment and target schemas can allow extra keys owned by a project or pipeline. Declared keys still have to pass validation. Pipeline schemas reject unknown keys by default. String fields support `ip`, `ipv4`, `ipv6`, `fqdn`, and `uri` format checks and optional regex patterns. Use an absolute URI, a dotted DNS host name, or a bare IP address for the corresponding format.

## CLI defaults and guardrails

- With no `--solution`, Gantry looks for `gantry.solution.yaml` or `gantry.solution.yml` in the current directory and its parents.
- Gantry selects the environment in this order. An explicit `--env <name>` takes precedence over `GANTRY_ENV`. If neither is set, Gantry infers the environment when `--target` is present. Without those settings, Gantry uses `defaultEnvironment` or selects the only environment.
- `--target <glob>` matches target IDs and addresses without case sensitivity. Quote patterns such as `'wings*'` and `'*.home.arpa'` to keep the shell from expanding them. Environment inference checks the shared inventory and every project overlay. If the filter matches multiple environments, specify `--env`. A filter with no matches fails. The selected pipeline evaluates its selectors against its own filtered inventory. An exactly-one selector requires one match in that inventory.
- Set `protected: true` on an environment to require an explicit `--env <name>` for `apply`, even with `--yes`. You can still run `check` and `plan` with implicit selection.
