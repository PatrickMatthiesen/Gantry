# Migrate an nginx role from Ansible to Gantry

The [Ansible role](ansible/roles/nginx) and the [Gantry pipeline](gantry/NginxPipeline.cs) write the same nginx server block to `/etc/nginx/conf.d/gantry-example.conf` as `root:root` with mode `0644`. Both use the selected host's `nginx_server_name` and run the nginx handler when the file's contents, ownership, or mode changes.

## Source mapping

| Ansible source | Gantry equivalent |
| --- | --- |
| [ansible/site.yaml:2](ansible/site.yaml#L2) selects the `nginx` group. [ansible/inventory.yaml:5](ansible/inventory.yaml#L5) and [ansible/inventory.yaml:10](ansible/inventory.yaml#L10) define the two groups. | [NginxPipeline.cs:14](gantry/NginxPipeline.cs#L14) uses `GroupSelector("nginx")`. [demo.yaml:4](gantry/environments/demo.yaml#L4) puts `web-01` in that group and [demo.yaml:11](gantry/environments/demo.yaml#L11) places `db-01` in `database`. |
| [ansible/inventory.yaml:3](ansible/inventory.yaml#L3) sets the SSH user. [ansible/site.yaml:3](ansible/site.yaml#L3) applies `become` to the play. | [demo.yaml:2](gantry/environments/demo.yaml#L2) sets the default SSH user. [demo.yaml:8](gantry/environments/demo.yaml#L8) enables elevation for `web-01`. |
| [ansible/inventory.yaml:9](ansible/inventory.yaml#L9) sets the host variable. [gantry-example.conf.j2:3](ansible/roles/nginx/templates/gantry-example.conf.j2#L3) renders it with Jinja. | [demo.yaml:10](gantry/environments/demo.yaml#L10) sets the target variable. The [manifest schema](gantry/gantry.solution.yaml#L5) requires a fully qualified hostname for members of `nginx`. [NginxPipeline.cs:16](gantry/NginxPipeline.cs#L16) reads the variable, and [NginxPipeline.cs:28](gantry/NginxPipeline.cs#L28) renders the config as UTF-8. |
| [ansible/roles/nginx/tasks/main.yaml:2](ansible/roles/nginx/tasks/main.yaml#L2) configures the destination and file access. | [NginxPipeline.cs:18](gantry/NginxPipeline.cs#L18) declares POSIX ownership and mode, then passes them to `WriteFile`. |
| [ansible/roles/nginx/tasks/main.yaml:8](ansible/roles/nginx/tasks/main.yaml#L8) notifies the handler at [ansible/roles/nginx/handlers/main.yaml:1](ansible/roles/nginx/handlers/main.yaml#L1). | [NginxPipeline.cs:22](gantry/NginxPipeline.cs#L22) uses `When` to run the [`ServiceEnsure` call](gantry/NginxPipeline.cs#L23) only if the write reports a change. `reloadOnChange` requests a reload if the service is already running. |

## Assumptions and differences

- The target runs Linux and systemd and has the `nginx` service installed. The existing HTTP configuration includes `/etc/nginx/conf.d/*.conf` and can accept the example server on port 8080. The include directory already exists. The file write precedes the service action, so a failed service action leaves the published file in place.
- Ansible runs the notified handler after the play's tasks. Gantry evaluates the file change immediately after the write. A change reloads a running service or starts a stopped service. An unchanged file leaves the service in its current state.
- The addresses and server name are placeholders. For live use, supply a reachable target, an SSH identity, and a verified host key fingerprint in the target variable `sshHostKeySha256`. The SSH user needs passwordless sudo for Gantry's target-level elevation.

## Verify locally

Run these commands from the trusted repository checkout with the .NET 11 SDK. The [file host](gantry/gantry.cs) builds against the local `Gantry.Host` project and registers `nginx` without a project. `list` displays it under `Unassigned pipelines`. `check` runs the host and validates the pipeline graph and configuration offline. `show` displays the resolved targeting and execution order. The regression tests compile the same pipeline and run it against in-memory targets loaded from the sample inventory.

```sh
(
  cd samples/ansible-migration/gantry
  dotnet run --project ../../../src/Gantry.Cli -- list
  dotnet run --project ../../../src/Gantry.Cli -- check --all
  dotnet run --project ../../../src/Gantry.Cli -- show nginx --env demo --target web-01
)
dotnet test tests/Gantry.Tests/Gantry.Tests.csproj --filter FullyQualifiedName~AnsibleMigrationTests
```

The tests check that planning leaves the file and service untouched and defers the handler condition until apply. For running nginx, the first apply writes the expected config and reloads nginx once. The second apply skips the handler and reports no changes. The tests also check that `db-01` runs no commands and keeps its original file. A stopped service starts only when the file changes. Drift in file permissions or group ownership triggers the handler even when the file contents already match.
