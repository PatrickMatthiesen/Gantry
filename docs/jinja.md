# Render Jinja2 templates

Use `RenderJinja` to migrate self-contained templates from `ansible.builtin.template`. Gantry starts the Python executable you specify on the controller and uses its installed Jinja2 to render UTF-8 bytes for `WriteFile`.

## Configure Python

Create a Python virtual environment on the controller and install a maintained Jinja2 3.x release, version 3.1.6 or later. Gantry requires Python 3.8 or later. The controller needs no Ansible installation. Use an absolute path to the Python executable in that environment, such as `/opt/gantry-jinja/bin/python` on Linux or `C:\gantry-jinja\Scripts\python.exe` on Windows. The executable, installed packages, templates, and C# projections must come from trusted sources. Python runs under the controller account. Jinja's sandbox restricts template operations and still needs trusted input. [Jinja sandbox documentation](https://jinja.palletsprojects.com/en/stable/sandbox/)

Use `JinjaTemplate.Load` for a UTF-8 file or `JinjaTemplate.FromSource` for a C# string. `Load` resolves relative source paths against the process working directory and captures the source immediately. Python starts when plan or apply evaluates the render step. Loading source, building the pipeline, and `gantry check` need no Python process and perform no Jinja syntax validation.

## Pass variables and write the result

For example, `templates/app.conf.j2` can contain the following text.

```jinja
server_name {{ label | lower }};
{% if port > 0 %}
listen {{ port }};
{% endif %}
{% for backend in backends %}
upstream {{ backend }};
{% endfor %}
```

```csharp
using Gantry.Core.Dsl;

var template = JinjaTemplate.Load("templates/app.conf.j2", "/opt/gantry-jinja/bin/python");

// Inside a target scope:
var input = scope.Compute(scope.TargetVar<string>("label"), scope.TargetVar<long>("port"),
    (label, port) => (Label: label, Port: port));
var content = scope.RenderJinja(template, input, config => new Dictionary<string, object?>
{
    ["label"] = config.Label,
    ["port"] = config.Port,
    ["backends"] = new[] { "backend-a", "backend-b" }
});
scope.WriteFile(scope.Platform.Linux("/etc/myapp/app.conf"), content);
```

`RenderJinja(template, variables)` captures literal variables when the pipeline is built. The typed overload resolves the `ValueRef<T>` and runs the projection for each applicable target. Pass case-sensitive string-keyed maps of `IReadOnlyDictionary<string, object?>`, arrays or lists, and scalars. Scalars include strings, booleans, null, integers, and finite numbers. Python represents non-integer numeric types with floating-point precision. Use `data["items"]` for keys that share names with dictionary methods.

Use a nested `Dictionary<string, object?>` for structured values in place of anonymous C# objects such as `new { Name = "app" }`. Gantry reports invalid literal variables as `JINJA_VARIABLES_INVALID` in `check`, `check --all`, `show`, and `plan`. A plan that evaluates invalid projected variables reports the same code. The diagnostic describes the constraint and omits the variable keys and values. `check` and `show` do not evaluate projections.

Keep credentials out of templates and passed values. Gantry rejects direct `SecretRef` and `SecretLease` inputs and rejects either type within passed maps and lists. A projection must keep any plaintext credentials out of its result. For a secret that contains the complete file, use `WriteSecretFile`.

`WriteFile` uses its normal comparison, access, validation, and backup behavior. Compare the rendered bytes with Ansible before applying the migration. The renderer uses LF line endings for template source, enables Jinja's `trim_blocks` and `keep_trailing_newline` settings, and disables automatic escaping. Use Jinja whitespace controls and destination-specific escaping where needed. Output has no added byte order mark. [Ansible template module documentation](https://docs.ansible.com/projects/ansible/latest/collections/ansible/builtin/template_module.html)

## Compatibility limits

- Jinja supports variable expressions, conditionals, loops, macros defined in the same file, and built-in filters and tests such as `lower`, `default`, `join`, and `is defined`. Use `default` or `is defined` for optional data. Ordinary access to undefined values fails under Jinja's `StrictUndefined` rules. [Jinja template documentation](https://jinja.palletsprojects.com/en/stable/templates/)
- Pass every required Ansible inventory variable or fact explicitly. Gantry rejects `lookup`, `query`, `q`, template file includes, imports, inheritance, and Ansible `#jinja2:` settings headers. Ansible filters and tests such as `dict2items` and `match`, collection plugins, and custom Jinja extensions require a rewrite or a C# projection.
- Jinja's sandbox restricts Python attribute access and mutation of the input lists and maps. The renderer omits the `random` filter and the `lipsum` global. Verify whitespace and scalar formatting for each migrated template, especially any template that relied on Ansible's variable types or custom delimiters.
- Each render starts a separate Python process. Gantry caps render time at 10 seconds, UTF-8 output at 1 MiB, and template source at 262,144 characters. The variable model accepts up to 10,000 values, 32 levels of nesting, and 1,048,576 characters across map keys and string values. Gantry reports Python render failures as `JINJA_RENDER_FAILED` without including Python diagnostics or rendered data.

## Run parity tests

Set `GANTRY_TEST_JINJA_PYTHON` to the absolute path of a Python executable with Jinja2 installed. The tests compare exact bytes against outputs captured with `ansible.builtin.template` and verify plan, apply, and a second unchanged apply. The test runner skips the Python cases when the variable is unset.

```sh
GANTRY_TEST_JINJA_PYTHON=/opt/gantry-jinja/bin/python \
  dotnet test tests/Gantry.Tests --filter FullyQualifiedName~JinjaRenderingTests
```
