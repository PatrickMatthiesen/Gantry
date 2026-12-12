# Apply confirmation

Run `gantry apply <pipeline>` in a terminal to review the selected environment, affected targets, and preflight plan before Gantry applies changes. The preview includes planned change and deferred step counts, step summaries, and available file diffs. Deferred steps can run during apply. Enter `y` to continue or press Enter to decline. A declined apply exits with status `1` before any writes.

Use `--yes` for unattended runs. Apply requires `--yes` when the terminal is noninteractive or when you pass `--json`. A protected environment always requires `--env <name>`.

```bash
gantry apply web-config --env prod --target web-01
gantry apply web-config --env prod --target web-01 --json --yes
```

Apply runs its preflight plan once. After approval, Gantry evaluates operations against current target state.

## Engine integration

Embedded callers can set `EngineRequest.ApproveApplyAsync` to review the successful `PlanResult`. The built-in engine awaits the callback once after preflight and before apply starts. Returning `false` produces `APPLY_DECLINED`. If the caller leaves the callback unset, the engine proceeds after a successful preflight.

Custom engines can declare `IGantryEngine.SupportsApplyApproval` when they implement this contract. The CLI requires `--yes` for an engine that has yet to declare support.
