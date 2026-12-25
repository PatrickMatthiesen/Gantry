# Project templates

Use `gantry templates` to see the catalog. For scripts, `gantry templates --json` returns the catalog in `result.templates`. Each entry has a name, language, description and list of required NuGet packages. The current catalog uses `csharp` and supports file-based C# solution hosts.

`gantry init` creates the example starter offline. When you select a project template, Gantry uses the source files in `templates/` if you run it from a source build in the checkout. An installed CLI uses the verified bundle for its release version in `~/.gantry/templates/` and downloads it on first use if needed. The install scripts and `gantry update` fill this cache when the release includes a template bundle. Run `gantry templates update` to refresh it or to prepare for offline scaffolding.

```sh
gantry init homelab --template nginx,docker
cd homelab
gantry add template monitoring,backups
gantry check --all
```

`gantry init` accepts comma-separated names and repeated `--template` options. `gantry add template` takes one argument with one or more comma-separated names. Names are case-insensitive and duplicates within one command count once. Use `gantry add template <names> --solution <path>` to target a solution from another directory. Use `gantry add package <package> [--version <version>]` to add or update a NuGet package reference in a file-based host.

| Template | Generated pipeline |
| --- | --- |
| `nginx` | Installs nginx with APT on Debian or Ubuntu, writes a site on port 8080, and reloads the running service when the site changes. |
| `docker` | Writes a Compose file and runs a sample web container at `127.0.0.1:8081`. The target needs Docker and Compose v2. |
| `monitoring` | Checks that the root filesystem on a Linux host is below 85% usage. Edit the threshold in `projects/monitoring/pipeline.cs`. |
| `backups` | Schedules a daily systemd timer that replaces a local archive of `/etc` at `/var/backups/gantry/etc.tar.gz`. The archive stays on the target. |

Each template creates a project under `projects/<name>/` and registers a pipeline of the same name in the C# host. Gantry adds missing package directives using the host's Gantry version and keeps existing package pins. A conflicting project, pipeline or file stops the command before any files change. To customize an installed template, edit its generated files.

`gantry init --force` resets the starter scaffold files. Gantry refuses the reset before changing any files if the manifest registers an additional project or `projects/` contains an additional project directory. Use `gantry add template <name>` to extend an existing solution.

The generated project inventories contain example Linux targets. Replace the sample addresses and variables with values for your hosts before running `gantry plan <name>` or `gantry apply <name>`. For templates that install packages, write system files or manage services, set `elevate: true` on the applicable target if the configured account needs passwordless sudo. The monitoring checks run with the account's existing permissions.
