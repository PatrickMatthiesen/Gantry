# Execution history

Pass `--history-dir <PATH>` to `gantry plan` or `gantry apply` to save a JSON record of the run. Gantry resolves relative paths against the working directory.

```sh
gantry plan configure --env dev --history-dir ./history
gantry apply configure --env dev --yes --json --history-dir ./history
```

Gantry creates the directory if needed. Each run that reaches the plan or apply command gets a separate file named with its UTC start time and a unique ID. Gantry publishes the complete JSON file and never updates or replaces it. Without the option, Gantry saves no history.

The record includes a schema version, UTC start time, duration, phase, pipeline, environment, exit code and outcome. Outcomes include success, failure, cancellation and declined approval. A name appears only after Gantry resolves it. History keeps identifiers of up to 128 ASCII letters, digits, periods, underscores and hyphens, and masks identifiers that match known credential patterns.

Target rows count changed, unchanged, deferred, skipped, failed and recovered steps. Plan rows describe proposed changes. Apply rows count completed apply steps, including steps completed before a failure or cancellation. A controller row counts local steps when present. Run and target error and warning counts can include failures before any step completes, such as a connection failure.

History excludes command text and output, configuration values, credential fields, step names, diagnostic text, summaries and diffs. `--json` continues to write its normal event stream and summary to stdout. If Gantry cannot save history, it warns on stderr and returns the plan or apply exit code. A history warning does not indicate the status of any target changes.
