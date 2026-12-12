# Templates and files

## Render and compare bytes

- Inspect each template's includes, macros, tests, filters, loops, undefined-value behavior, and whitespace controls. Record the input types and their source for each host. Resolve lookup and custom filter behavior from reviewed implementations or sanitized source and output fixtures. Keep unknown behavior in the mapping report.
- Copy literal files as bytes. Use typed inputs, explicit line endings, deterministic iteration, and escaping for the destination format. Compare exact bytes, including the final newline, against sanitized expected files for defaults, overrides, and empty or missing values.
- If the pinned API supports it, use pure C# callbacks with `RenderText` for UTF-8 without a BOM or `RenderBytes` for serializers. Both yield `ValueRef<ReadOnlyMemory<byte>>` for `WriteFile`. On older releases, use `Compute` as shown below.
- For a trusted, self-contained Jinja2 template, use `JinjaTemplate.Load(path, pythonExecutable)` and `RenderJinja` when the pinned Gantry API supports them and the project has opted in. Use the absolute path to a controller Python with Jinja2 3.1.6 or a newer 3.x release. Gantry starts Python when plan or apply runs the render step. Pass only explicitly mapped non-secret values and supply any expected defaults. Rewrite template file access, Ansible lookups, and Ansible-specific filters or tests. See [Gantry's Jinja2 compatibility guide](https://github.com/PatrickMatthiesen/Gantry/blob/main/docs/jinja.md).
- Translate simple Jinja to self-contained Liquid when `RenderLiquid` is available. Load with `LiquidTemplate.Load` on the controller, where relative paths use the process working directory, or use `LiquidTemplate.Parse`. Pass an explicit case-sensitive dictionary of non-secret scalars, maps, and lists. Supply optional values explicitly and implement destination escaping. Missing variables, unknown filters, and template file access fail. Rewrite behaviors that need macros, inheritance, includes, or Ansible lookups in C#.
- Preserve destination paths, access, validation, backup, and the change signal returned by the file operation. `WriteFile` replaces the desired content. `TransformFile` operates on the current bytes when the source task intentionally preserves unmanaged content.

This example renders a JSON file using a host variable. It assumes the parent directory exists and the target has `jq`:

```csharp
var port = scope.TargetVar<long>("httpPort");
var bytes = scope.Compute(port, value => (ReadOnlyMemory<byte>)
    System.Text.Encoding.UTF8.GetBytes(FormattableString.Invariant($"{{\"port\": {value}}}\n")));
var access = scope.Platform.Linux(new PosixFileAccess("root", "root",
    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead));
var changed = scope.WriteFile(scope.Platform.Linux("/etc/myapp/http.json"), bytes, access,
    name: "Render HTTP config", validateCommand: "jq -e '.port >= 1 and .port <= 65535' %s", backup: true);
```

A validator is a trusted, read-only, single-line command with exactly one unquoted standalone `%s`. Gantry supplies the staged file path and checks that validation left the staged bytes intact before publication. Test the validator against the same staged path semantics as the source, including relative paths and includes. A changed apply can write or replace `<path>.bak` when backup is enabled. Plan and unchanged apply skip the validator and backup. A passing plan therefore gives no validation result for the staged bytes.

## Handle secret files separately

`WriteSecretFile(path, secret, access)` takes an `Operand<SecretRef>` and explicit file permissions. It writes the referenced provider payload as the entire file. It has no renderer, validation or backup arguments. Use this operation when an approved provider can supply the complete desired file. If the application supports a separate credential file, consider splitting the template and verify the resulting consumer behavior. A mixed plain and secret Jinja template remains unresolved if it requires inline interpolation and the provider cannot supply the entire file. Record any unmet staged validation and backup requirements as well.

Keep secret material out of `Compute`, `WriteFile`, shell strings, filenames, diffs, and fixtures. Use fake values to test behavior. Keep reports limited to affected paths, operations, and redacted identifiers.
