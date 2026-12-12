# Inventory and variables

## Determine the effective inventory

- Inspect each inventory source in its configured order. Identify the inventory plugin, play host pattern, nested and overlapping groups, aliases, limits, and host order when it affects rollout. Inspect `group_vars/` and `host_vars/` in inventory and playbook locations, inline vars, and applicable precedence settings such as `ansible_group_priority` and hash behavior.
- For each variable consumed, trace role defaults and vars, play and task vars, `vars_files`, role parameters, extra vars, and runtime overrides such as facts and `set_fact`. Record a safe value or type, winner, and source location for each relevant host and call site. A host can have different effective values at different tasks. Keep those overrides at the corresponding call site.
- Static inspection may leave plugin outputs, vault-dependent shapes, templated inventory, facts, or cross-host `hostvars` unknown. Keep these unresolved. Ask for a sanitized snapshot taken with the intended inputs and environment. Review `ansible.cfg`, inventory and vars plugins, collections, and lookups before any authorized CLI inspection. `ansible-inventory` can execute local plugin code and emit credentials.

## Encode the hosts and winning values

Use `gantry.solution.yaml` for shared defaults and environment discovery. `environments/<env>.yaml` sets environment inputs and connection defaults. `projects/<project>/config.yaml` sets shared project inputs, targets, and target schemas. `projects/<project>/envs/<env>.yaml` sets that project's environment overrides. Match the filename stem of the environment file and register the pipeline with the project folder name. Inputs merge by top-level key in that order. Target entries merge by ID, variables merge by top-level key, and groups accumulate across layers. Put a group membership only in the layer where it applies if another environment must omit it.

Gantry has no Ansible `group_vars` loader or nested group inheritance. A `group` on a `targetSchemas` rule selects hosts for validation. Materialize effective group and host values on each Gantry target, including the winning value for a host in multiple groups. Use shared `inputs` only for values common to all consumers in the build. Represent host intersections or exclusions with an explicit resolved group or selector and compare the selected host IDs. Map Ansible aliases to `id`, `ansible_host` to `address`, `ansible_user` to `user` or `defaultUser`, and `ansible_port` to `port`. Set `os` explicitly. Review configured SSH identities, fingerprints, proxies, and transport independently of inventory variables.

For example, `projects/web/envs/dev.yaml` can hold both the common web port and the winning host override:

```yaml
targets:
  - id: web-01
    address: 192.0.2.10
    os: linux
    groups: [web]
    variables: { httpPort: 8080, manageConfig: true }
  - id: web-02
    address: 192.0.2.11
    os: linux
    groups: [web]
    variables: { httpPort: 8081, manageConfig: true }
```

In the scope, read these with `scope.TargetVar<long>("httpPort")` and `scope.TargetVar<bool>("manageConfig")`. YAML whole numbers load as `long`. The YAML schema type is `int`. `new PipelineInputs(inputs).Get("count", 1L)` uses a `long` fallback for an integer pipeline input. Quote values that must stay strings, such as identifiers with leading zeros or version strings. Inspect arrays and objects explicitly. Compare resulting types along with values since `TargetVar<T>` requires the declared type and `PipelineInputs.Get` uses its fallback when the type differs.

A top-level `inputs` entry such as `credentialFile: { provider: migration-vault, key: example-file }` parses as a `SecretRef`. Configure the provider under the environment's `secretProviders` and declare the input with `InputFieldType.SecretRef`. Keep target variables non-secret. If hosts need different secret files, map non-secret host identifiers to reviewed references or split the selection into scopes with a reference for each. Keep decrypted Vault values out of YAML, command arguments, and C# literals.

Where the schema supports it, set `sensitive: true` on environment input or target variable fields, or `Sensitive = true` on C# pipeline `InputField` definitions. This masks displayed values in `show` and `check --explain` while keeping provenance. Store credentials in a secret provider.
