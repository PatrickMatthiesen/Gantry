# Redact configuration output

Set `sensitive: true` on an environment input or target variable schema field to display its value as `[redacted]` in `gantry show` and `gantry check --explain`. This also masks the contents of arrays and objects. The field name and the winning configuration layer, file and line are still available in provenance.

```yaml
# gantry.solution.yaml
environmentSchema:
  fields:
    - name: serviceToken
      type: string
      sensitive: true

targetSchemas:
  - group: database
    fields:
      - name: connectionSettings
        type: object
        sensitive: true
```

The target schema marks `connectionSettings` for members of `database`. Omit `group` to apply the rule to all targets. The same setting works in a project's `targetSchemas`. In a C# pipeline input schema, set `Sensitive = true` on the `InputField`.

Use `--redact` to mask all input and target variable values before sharing output. Both terminal and JSON output support the flag.

```sh
gantry show deploy --redact
gantry check deploy --explain --redact --json
```

Gantry also masks literal copies of those values in pipeline step names and engine validation messages. Gantry masks typed `SecretRef` inputs even without `--redact`. YAML target variables do not parse secret references. Keep credentials in a secret provider. Redaction applies to displayed values. The effective inputs, target selection and schema validation still use the original configuration. Output still includes target IDs, addresses, groups, proxy information and source locations.
