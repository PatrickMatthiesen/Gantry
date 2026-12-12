# Host and module authoring

## Register the pipeline

Use the existing host when present. For a new file-based host, use .NET 11 and `gantry init <directory>` where supported. Check the installed CLI for `gantry add project web`, `gantry add module feature`, and `gantry add package <packageId> --version <version>`. Otherwise follow the host's existing source layout and dependency conventions. Review scaffold edits, dependencies, and generated environment defaults before use.

Use a manifest with `host: gantry.cs`, environment files, and `defaultEnvironment: dev` when appropriate. Keep the starter host's `Gantry.Host` package directive and `#:include modules/**/*.cs` and `#:include projects/**/*.cs` directives. Register a pipeline defined in `projects/web/` with its project folder name. The host can register a `Func<Pipeline>` or a factory that accepts the effective input dictionary:

```csharp
using Gantry.Host;

return await GantryHost.CreateBuilder(args)
    .AddPipeline("web-config", WebProject.Build, project: "web")
    .RunAsync();
```

`WebProject.Build` can return `PipelineBuilder.Build("web-config", pipeline => { /* add scopes */ }, inputs: schema)`. Declare inputs with `InputSchema` and `InputField` where the project consumes them. Keep graph construction and `Compute` deterministic and free of external side effects. Add target or controller reads as explicit operations. Use `LocalRead` only for read-only work since apply also runs preflight. Use `LocalAction` for an intentional apply-only controller action.

## Author a resource operation

Reuse a Gantry operation or an existing package where its change and failure behavior matches. Otherwise, make a C# helper that accepts the builder and typed arguments. Return the change reference when downstream steps depend on it. Use `Reconcile` for a resource with a known read-only probe, a defined decision, and an apply command that converges. For example, assume `myappctl feature-x status` exits successfully and prints `enabled` or `disabled`:

```csharp
using Gantry.Core.Dsl;
using Gantry.Core.Ir;

static class FeatureModule
{
    public static ValueRef<ChangeResult> EnsureEnabled(this ScopeBuilder scope) =>
        scope.Reconcile(
            kind: "myapp feature",
            name: "Enable feature X",
            probe: scope.Platform.Linux(new ShellCommand("myappctl feature-x status")),
            decide: (current, _) =>
            {
                if (current.ExitCode != 0)
                    throw new InvalidOperationException("Could not read feature X status.");

                return current.StandardOutput.Trim() switch
                {
                    "enabled" => new ReconcilePlan<bool>(false, true),
                    "disabled" => new ReconcilePlan<bool>(true, true),
                    _ => throw new InvalidOperationException("Unknown feature X status.")
                };
            },
            apply: (_, _) => new ShellCommand("myappctl feature-x enable"));
}
```

Declare value references used by callbacks in `dependencies` and use the provided reader. Define which probe exit codes and outputs indicate missing state, and fail on unexpected responses. Keep decision summaries free of secrets. Use `redacted: true` to suppress sensitive summaries. Quote or validate values before including them in commands for the selected shell.

Plan can report drift or defer the probe if dependencies or target state are provisional. Apply repeats the probe and builds and runs the write command only for drift. Gantry checks its exit code. Use the optional `result` callback when the successful command can report its actual change status. Keep the write safe to retry after partial failure.

`ExecWrite` defers in plan and leaves its effects unknown. Apply executes the command when reached, returns a `ValueRef<CommandResult>`, and reports a change for each successful execution. Use it for intentional actions with reviewed ordering or guards. Preserve the source module's drift decision and change signal when they matter to later steps.
