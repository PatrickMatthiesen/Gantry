# Render configuration files

Gantry renders configuration on the controller during plan and apply. `RenderText`, `RenderBytes`, and `RenderLiquid` return `ValueRef<ReadOnlyMemory<byte>>`. Pass the result to `WriteFile` for the usual content comparison, staged validation, backup, access settings, and change result. Text renders to UTF-8 without a byte order mark.

## Render with C#

Use `RenderText` for strings and `RenderBytes` for serializers or other renderers that return bytes. The renderer can take one or two typed `ValueRef<T>` inputs, such as a target variable and a previous step's output. For more inputs, use `Compute` to build the model. Both `Compute` and `TransformFile` accept up to four typed inputs or an explicit dependency list. For example, `scope.Compute([host, port], values => $"{values.Read(host)}:{values.Read(port)}")` can read only the declared references. Keep callbacks deterministic and free of side effects because Gantry can run them for several targets concurrently and reevaluates them during apply.

```csharp
using System.Text.Json;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

var pipeline = PipelineBuilder.Build("configure", graph => graph.Scope(new AllTargets(), scope =>
{
    var workers = scope.TargetVar<long>("workers");
    var bytes = scope.RenderBytes(workers, count => JsonSerializer.SerializeToUtf8Bytes(new { workers = count }));
    var access = scope.Platform.Linux(new PosixFileAccess("app", "app",
        UnixFileMode.UserRead | UnixFileMode.UserWrite));
    scope.WriteFile(scope.Platform.Linux("/etc/app/config.json"), bytes, access,
        validateCommand: "jq -e . %s", backup: true);
}));
```

The validator receives the staged path as `%s`. Gantry runs it on a changed apply before publishing the file. `backup: true` preserves the previous file at `<path>.bak`. See [filesystem operations](concepts.md#filesystem-operations).

## Render a Liquid file

Store the template in a file such as `templates/app.conf.liquid`.

```liquid
server_name {{ server_name }};
{% for port in ports %}
listen {{ port }};
{% endfor %}
```

Load the template once when building the pipeline and supply its variables explicitly. Inside a registered pipeline factory, relative paths resolve from the directory containing the active solution manifest, even when you pass `--solution` from another directory. Outside a host run they use the working directory. Absolute paths work in both cases.

```csharp
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Host;

return await GantryHost.CreateBuilder(args)
    .AddPipeline("configure", () =>
    {
        var template = LiquidTemplate.Load("templates/app.conf.liquid");
        return PipelineBuilder.Build("configure", graph => graph.Scope(new AllTargets(), scope =>
        {
            var serverName = scope.TargetVar<string>("serverName");
            var bytes = scope.RenderLiquid(template, serverName, name => new Dictionary<string, object?>
            {
                ["server_name"] = name,
                ["ports"] = new[] { 80, 443 }
            });
            scope.WriteFile(scope.Platform.Linux("/etc/app/app.conf"), bytes, backup: true);
        }));
    })
    .RunAsync();
```

Use `LiquidTemplate.Parse` for inline source. To use the same variables on every target, pass a dictionary to `RenderLiquid` directly. Gantry copies those variables when building the step. The overloads that take one or two `ValueRef<T>` inputs project variables when the target's inputs are available.

Variable names are case-sensitive. Liquid accepts strings, booleans, numbers, `null`, nested `IReadOnlyDictionary<string, object?>` maps, and `IList` lists or arrays. Project records, inventory, and other application objects into this data explicitly. Use `WriteSecretFile` for secret material. Supply only non-secret data to either renderer because ordinary file plans can show rendered content in diffs.

Use self-contained templates. Gantry disables file access from inside templates, so `include` and `render` fail. Liquid emits plain text and leaves format-specific quoting and escaping to the template or caller. Missing variables, reads of `null` values, and unknown filters fail the render step. Supply optional values in C#, or pass an empty string if the template uses `default`. Keep inputs and output within Gantry's limits of 262,144 source characters, 10,000 model values, 32 levels of model nesting, and 1,048,576 output characters. Fluid also limits each render to 100,000 execution steps.

## Migrate an Ansible template

Gantry uses Fluid as its built-in Liquid engine. Translate simple templates to Liquid and supply their inputs explicitly. Move macros, inheritance, Ansible lookups and implicit inventory values into C# model construction. Compare rendered bytes against the original output, including whitespace, final newlines, defaults and escaping.
