# Reviewed plans in CI

Save a plan with `--out` and give the review job access to its displayed preflight. Pass the approved artifact back to Gantry after review.

```sh
gantry plan deploy --env prod --target 'web-*' --out reviewed-plan.json --json > preflight.ndjson
```

Both commands require an explicit `--env`, even if the solution has a default environment. Use the same pipeline and target filter for both commands. Apply still requires `--yes` for JSON or a noninteractive runner. On an interactive terminal, omit `--yes` to see the matching fresh preflight and confirm it at the prompt.

## Set up the CI approval

1. Run plan against the commit you intend to deploy. Upload the artifact and retain the displayed plan for review only if the plan command succeeds. A failed plan can leave an older artifact at the same path.
2. Require approval before the apply job. Give reviewers the plan output and its associated commit and deployment environment.
3. Use a protected apply job that downloads the artifact from that same plan run. Pin the checkout, toolchain, dependencies, and deployment settings. The launcher rebuilds the host with `--no-incremental` for both commands. Use reproducible builds so runner-specific paths or timestamps do not change the compiled output.

Run this command only in the approved job.

```sh
gantry apply deploy --env prod --target 'web-*' --approved-plan reviewed-plan.json --yes --json
```

For example, suppose a reviewer approves a change to `web-01`. If the inventory now points that ID at another address, Gantry rejects the build context before connecting to the target. If the address matches but a fresh preflight reports a different file diff, Gantry stops before apply. If the CI job substitutes a different build and its matching plan, Gantry can accept both. The job must verify which commit and artifact the reviewer approved.

The host build and pipeline code run on the controller before Gantry can compare the plan. Run trusted code only. A workflow with production credentials must never run arbitrary pull request code. Keep write credentials out of the review job where possible.

Gantry compares the artifact with the current build, loaded solution and inventory files, pipeline, explicit environment, effective target identities, and filter. The standalone CLI can run both saved-plan commands by rebuilding and launching the declared C# host. Gantry hashes the host assemblies and the managed dependencies that the runtime selects outside the shared framework. If the running host is bundled or Gantry cannot read the binaries it needs, both commands fail with `PLAN_ARTIFACT_INPUTS_UNAVAILABLE` before preflight.

Gantry runs a new read-only preflight and compares the selected target IDs and ordered steps for each target, including dispositions and a fingerprint of sanitized observations. A mismatch blocks apply, even with `--yes`. Generate and review a new artifact when Gantry reports drift.

Saving a plan requires secret resolution. Gantry rejects `--skip-secrets` with `--out`, and rejects plans that have deferred steps. If a pipeline needs operations that Gantry can only evaluate after mutation, use the normal apply confirmation flow for that pipeline.

## What the artifact covers

The versioned JSON contains redacted labels, step dispositions, and fingerprints. It excludes command bodies, file diffs, inventory values, and resolved secrets. Gantry executes the current pipeline after approval. The artifact has no executable instructions.

Gantry does not sign the artifact or record reviewer identity. Use CI permissions and artifact provenance to approve a specific run and keep the artifact and plan logs accessible only to the intended audience. Anyone able to replace both the artifact and the plan shown for review can substitute their own plan. Keep sensitive values out of pipeline and step names.

Matching confirms what preflight reports. Redacted or truncated diffs, binary contents, secret rotation, external dependencies, and controller data that does not change the displayed result can all go undetected. Keep those inputs stable between jobs. Gantry checks again before starting apply, then evaluates target state during apply. The plan does not lock targets against intervening changes.
