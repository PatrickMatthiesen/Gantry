# Execution history

`gantry plan` and `gantry apply` can write a sanitized record of each run to the controller's local filesystem or to an HTTPS endpoint. Select destinations with command-line options on the controller. You can combine the options in one run. Without a history option, Gantry saves and sends no history.

## Local files

Use `--history-dir <PATH>` for a separate JSON file per run, or `--history-jsonl <PATH>` for one JSON object per line in a shared log file. Gantry resolves relative paths against the controller's working directory and creates directories as needed.

```sh
gantry plan configure --env dev --history-dir ./history
gantry apply configure --env dev --yes --json --history-jsonl ./logs/runs.jsonl
```

With `--history-dir`, Gantry writes a complete file named with the run's UTC start time and a unique ID. With `--history-jsonl`, Gantry appends one line and preserves existing records.

## HTTPS JSON

Use `--history-https <URL>` to POST the JSON record to a logging endpoint with the `application/json` content type. If the endpoint requires bearer authentication, set `GANTRY_HISTORY_BEARER_TOKEN` in the controller's environment before running Gantry.

```sh
gantry plan configure --env dev --history-https https://logs.example.com/gantry/runs
```

## Splunk HTTP Event Collector

Set `GANTRY_HISTORY_SPLUNK_TOKEN` in the controller's environment. Supply the full HTTPS event URL with `--history-splunk <URL>`. Gantry sends the record under the `event` key and authenticates with the `Splunk` scheme. The HEC token's configuration supplies the index and other defaults. [Splunk HEC event format](https://help.splunk.com/en/data-management/collect-http-event-data/use-hec-in-splunk-enterprise/format-events-for-http-event-collector)

```sh
gantry apply configure --env dev --yes \
  --history-jsonl ./logs/runs.jsonl \
  --history-splunk https://splunk.example.com:8088/services/collector/event
```

## Delivery

The HTTPS options accept URLs without user information, query strings, or fragments. Put tokens in controller environment variables. A token alone does not enable a destination. Gantry sends one POST per configured HTTPS destination, accepts a 2xx HTTP status, and uses a five-second timeout per request. Gantry validates TLS certificates and does not follow redirects or retry failed deliveries. Splunk delivery uses the HTTP status and requires a HEC token with indexer acknowledgment disabled.

Gantry writes or sends a record at the end of each run that reaches the plan or apply command, including failed, cancelled, and declined runs. `--json` continues to write its normal event stream and summary to stdout. If a destination fails, Gantry writes a fixed warning to stderr and returns the plan or apply exit code.

## Record contents

The record includes a schema version, UTC start time, duration, phase, pipeline, environment, exit code and outcome. Outcomes include success, failure, cancellation and declined approval. A name appears only after Gantry resolves it. History keeps identifiers of up to 128 ASCII letters, digits, periods, underscores and hyphens, and masks identifiers that match known credential patterns.

Target rows count changed, unchanged, deferred, skipped, failed and recovered steps. Plan rows describe proposed changes. Apply rows count completed apply steps, including steps completed before a failure or cancellation. A controller row counts local steps when present. Run and target error and warning counts can include failures before any step completes, such as a connection failure.

History excludes command text and output, configuration values, credential fields, step names, diagnostic text, summaries and diffs.
