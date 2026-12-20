# Render configuration files

Gantry renders configuration on the controller during plan and apply. `RenderText`, `RenderBytes`, and `RenderLiquid` return `ValueRef<ReadOnlyMemory<byte>>`. Pass the result to `WriteFile` for the usual content comparison, staged validation, backup, access settings, and change result. Text renders to UTF-8 without a byte order mark.

## Render with C#

Use `RenderText` for strings and `RenderBytes` for serializers or other renderers that return bytes. The renderer can take one or two typed `ValueRef<T>` inputs, such as a target variable and a previous step's output. For more inputs, use `Compute` to assemble a record or tuple. Keep callbacks deterministic and free of side effects because Gantry can run them for several targets concurrently and reevaluates them during apply.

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

Load the template once when building the pipeline and supply its variables explicitly. When using a relative path, run Gantry from the directory that contains `templates`.

```csharp
using Gantry.Core.Dsl;
using Gantry.Core.Ir;

var template = LiquidTemplate.Load("templates/app.conf.liquid");
var pipeline = PipelineBuilder.Build("configure", graph => graph.Scope(new AllTargets(), scope =>
{
    var serverName = scope.TargetVar<string>("serverName");
    var bytes = scope.RenderLiquid(template, serverName, name => new Dictionary<string, object?>
    {
        ["server_name"] = name,
        ["ports"] = new[] { 80, 443 }
    });
    scope.WriteFile(scope.Platform.Linux("/etc/app/app.conf"), bytes, backup: true);
}));
```

Use `LiquidTemplate.Parse` for inline source. To use the same variables on every target, pass a dictionary to `RenderLiquid` directly. Gantry copies those variables when building the step. The overloads that take one or two `ValueRef<T>` inputs project variables when the target's inputs are available.

Variable names are case-sensitive. Liquid accepts strings, booleans, numbers, `null`, nested `IReadOnlyDictionary<string, object?>` maps, and `IList` lists or arrays. Project records, inventory, and other application objects into this data explicitly. Use `WriteSecretFile` for secret material. Supply only non-secret data to either renderer because ordinary file plans can show rendered content in diffs.

Use self-contained templates. Gantry disables file access from inside templates, so `include` and `render` fail. Liquid emits plain text and leaves format-specific quoting and escaping to the template or caller. Missing variables, reads of `null` values, and unknown filters fail the render step. Supply optional values in C#, or pass an empty string if the template uses `default`. Keep inputs and output within Gantry's limits of 262,144 source characters, 10,000 model values, 32 levels of model nesting, and 1,048,576 output characters. Fluid also limits each render to 100,000 execution steps.

## Liquid, Scriban, and Jinja migration

To keep a self-contained Ansible template, use [RenderJinja](jinja.md) with a trusted Python environment on the controller. To avoid a Python dependency, convert the template to C# or Liquid.

Gantry uses Fluid because it implements Liquid directly and provides strict variable checks and execution limits. Scriban also supports core Liquid through its Liquid parser, with restrictions on custom tag arguments. Scriban's native syntax is a separate language. Use common Shopify Liquid tags and filters for templates you intend to run on another Liquid implementation, and compare the rendered bytes on each implementation. [Fluid](https://www.nuget.org/packages/Fluid.Core/3.0.1), [Scriban Liquid support](https://scriban.github.io/docs/liquid-support/), [Shopify Liquid reference](https://shopify.github.io/liquid/)

For Ansible migrations, translate simple Jinja templates to Liquid and supply their inputs explicitly. Jinja's `{% set %}` becomes Liquid's `{% assign %}`, `loop.index0` becomes `forloop.index0`, and filter arguments use `| filter: arg` syntax. Move macros, inheritance, Ansible filters and lookups, and implicit variables such as `hostvars` into explicit C# model construction or a native renderer. Compare the output against files produced by Ansible, including whitespace, final newlines, defaults, and escaping. [Jinja template reference](https://jinja.palletsprojects.com/en/stable/templates/), [Ansible template module](https://docs.ansible.com/projects/ansible/latest/collections/ansible/builtin/template_module.html)
