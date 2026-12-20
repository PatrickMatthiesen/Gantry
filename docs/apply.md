# Apply confirmation

Interactive apply confirmation was introduced in v0.5.0. With a v0.4.0 host, apply proceeds after a successful preflight without a prompt. Update the standalone CLI and host packages to use confirmation in an existing solution. See [Update Gantry](../README.md#update-gantry).

Run `gantry apply <pipeline>` in a terminal to review the selected environment, affected targets, and preflight plan before Gantry applies changes. The plan includes planned change and deferred step counts, step summaries, and available file diffs. Deferred steps can run during apply. Enter `y` to continue or press Enter to decline. A declined apply exits with status `1` before the apply phase starts.

A protected environment always requires `--env <name>`.

```bash
gantry apply web-config --env prod --target web-01
```

Apply runs its preflight plan once. After approval, Gantry evaluates operations against current target state.

## Approve deployments in CI

Run the review and apply jobs against the same trusted commit. Gantry builds and runs the solution's C# host on the controller. Use the same pipeline, explicit environment, and target filter in both jobs.

In the review job, run `plan` with `--json` for newline-delimited JSON. Give reviewers the successful plan output, commit SHA, and deployment environment.

```bash
gantry plan deploy --env prod --target 'web-*' --json
```

Require CI approval before the protected apply job runs. Check out the approved commit SHA in that job. Pass `--yes` for noninteractive apply or apply with `--json`.

```bash
gantry apply deploy --env prod --target 'web-*' --yes --json
```

Apply runs a fresh preflight and stops if it fails. Gantry does not compare the result with the earlier plan. If a target changes after review, `--yes` allows apply to proceed with the new changes.

## Engine integration

Embedded callers can set `EngineRequest.ApproveApplyAsync` to review the successful `PlanResult`. The built-in engine awaits the callback once after preflight and before apply starts. Returning `false` produces `APPLY_DECLINED`. If the caller leaves the callback unset, the engine proceeds after a successful preflight.

Custom engines can declare `IGantryEngine.SupportsApplyApproval` when they implement this contract. The CLI requires `--yes` for an engine that has yet to declare support.
