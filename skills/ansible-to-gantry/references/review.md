# Review, troubleshooting, and reporting

## Review before execution

1. Review the resolved host set, variable winners and types, output bytes and access, dependency order, handler timing, privilege, and failure paths against the source. Identify the effect of every unresolved item. Keep affected behavior out of a live rollout until it is resolved or the user explicitly accepts the gap.
2. Where available, use `gantry inventory --env dev --graph` for static YAML groups and project overlays and `gantry doctor --env dev` for local SDK and default SSH prerequisites. Both run without building the host or opening target sessions. Read the YAML directly on older CLIs. With live authorization, use `gantry ping --env dev --target web-01` to open a session. It builds and runs the trusted host and uses the deployment transport selectors, with SSH as the default. A target's optional `requiredProtocols` adds live ping checks.
3. Before host-backed checks or tests, review `gantry.cs` or the host project, included code, pipeline factories, dependencies, build props and targets, and fixtures. `list`, `show`, and `check` can build and run project C# on the controller. Use `list` for project membership and `show` for targeting and execution order. `check` validates the resolved pipeline graph without a target connection. Add `--explain` to see winning values and origins. Use `--redact` where supported to mask input and target variable values in terminal or JSON output. Review names, addresses, routes, source paths, and other metadata before sharing. On older versions, run these checks against sanitized data or keep output private. Use `check --all` if supported for the pipeline and environment matrix, with optional `--env` and no pipeline, `--target`, or `--explain`. Otherwise check pairs individually.

   ```sh
   gantry list
   gantry show web-config --details --env dev --target web-01 --redact
   gantry check web-config --env dev --target web-01 --explain --redact
   gantry check --all
   ```

4. Test the registered factory with `Gantry.Testing.PipelineFixture` and synthetic targets. Verify plan leaves state untouched, the first apply makes the expected changes, and the second leaves state and action counts unchanged. Cover excluded hosts, skipped branches, staged validation failure, and rescue where relevant. Simulate only probes owned by the pipeline. Inspect built-in module declarations with `gantry show --details` and reserve live behavior for authorized integration tests.
5. Get separate authorization for a live plan and a live apply. Name the pipeline, environment, and targets. Review reachable probes and controller reads before either command because preflight connects and runs them. Where supported, `plan --skip-secrets` defers secret file resolution and comparison and can defer dependent steps. Record the resulting coverage gap. Apply resolves secrets.
6. With apply confirmation support, interactive apply shows the preflight plan and defaults to declining. Declining skips the apply phase. JSON and noninteractive apply require `--yes` after separate live apply authorization. Verify support in the host as well as the CLI. Older hosts can apply immediately after preflight, and a custom engine without interactive approval support can require `--yes`. Always pass `--env` explicitly, as required for protected environments. Inspect every target matching the quoted `--target` glob, including any hosts needed for scope exports.

   ```sh
   gantry plan web-config --env dev --target web-01 --skip-secrets
   ```

   Stop after the plan. Review the results and confirm separate apply authorization for these targets before running `gantry apply web-config --env dev --target web-01`.

## Troubleshoot common failures

| Symptom | Check |
| --- | --- |
| Unknown variable, wrong type, or fallback wins | Confirm the factory is registered to the correct project and its overlay filename matches the environment filename stem. Inspect the resolved layer and winning type. Use `long` for YAML integers and materialize group-derived variables on targets. |
| Scope selects nobody or a host gets unexpected changes | Compare the effective Ansible host pattern and Gantry selector against the resolved target IDs. Check the `--target` filter, accumulated group membership, and any exporting scope's full producer set. |
| Change reference is undefined | Find the producing branch, scope, or session. Move the consumer there, use a supported scope export, or produce a common-scope result. |
| Plan defers a service action or differs from apply | Find the pending change reference, skipped secret file, restart-only trigger, prior provisional service state, or an apply-only command. Verify the actual action and count in a fixture with the same ordering. |
| Validation fails during apply | Check the rendered bytes, validator command and staged path assumptions. Test a validator that exits unsuccessfully or modifies staged bytes and confirm the live file stays untouched. |
| Connection or elevation fails | Check the selected environment, host ID, address, OS, transport, identity, proxy, pinned fingerprints, and effective privilege. Keep auth details out of diagnostics or reports. |

## Mapping report

State the source revision or snapshot, inventory and playbooks in scope, Gantry paths, parity boundaries, and verification outcomes. Map source paths and one-based lines to Gantry locations or an explicit unresolved action. Include each consumed variable's winner when precedence matters. Example paths and lines below are illustrative:

| Source | Status | Gantry location or next action | Evidence or parity gap |
| --- | --- | --- | --- |
| `roles/web/tasks/main.yml:4` | `direct` | `projects/web/pipeline.cs:17`, `EnsureAptPackage("nginx")` | Same requested package state on Debian family hosts. Cache update behavior checked separately. |
| `roles/web/templates/http.json.j2:1`, `host_vars/web-02.yml:3`, `roles/web/handlers/main.yml:2` | `rewrite` | `projects/web/pipeline.cs:29`, typed renderer and `WriteFile`; `projects/web/envs/dev.yaml:11`, effective port; `projects/web/pipeline.cs:36`, service reload | Compare host-specific bytes. The reload runs once at the original flush point and a second apply leaves it unchanged. |
| `roles/myapp/tasks/main.yml:12` | `custom` | `modules/FeatureModule.cs:7`, `Reconcile` for feature state | Mock enabled, disabled, and unexpected probe responses. An unexpected response produces no write. |
| `inventory/cloud.yml:1` | `unresolved` | Obtain a sanitized inventory snapshot or review the plugin before a separate inspection | Host membership and variable precedence remain unknown for that inventory. Block live use of the affected targets. |

Record which checks actually ran, their outcomes, and any coverage deferred by `--skip-secrets`, mock data, or unresolved source behavior. Omit secret values, sensitive variable output, and decrypted data.
