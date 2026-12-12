# Execution history

Register one or more loggers in your C# host to record every `gantry plan` and `gantry apply` run. Add the registrations to your `GantryHostBuilder` before calling `RunAsync`.

```csharp
using Gantry.Host;

// Register the destinations you want on your existing builder.
builder.AddHistory(ExecutionHistorySinks.Directory("./history"));
builder.AddHistory(ExecutionHistorySinks.Jsonl("./logs/runs.jsonl"));
builder.AddHistory(ExecutionHistorySinks.Https("https://logs.example.com/gantry/runs"));
builder.AddHistory(ExecutionHistorySinks.Splunk("https://splunk.example.com:8088/services/collector/event"));
```

Use `--history <PATH>` to append one JSON object per line to an extra local file for a single run. Gantry also calls the loggers registered in the C# host.

```sh
gantry plan configure --env dev --history ./logs/review.jsonl
gantry apply configure --env dev --yes --json --history ./logs/deploy.jsonl
```

## Destinations

`Directory` writes one complete JSON file per run. Its filename contains the run's UTC start time and a unique ID. `Jsonl` appends one line and preserves existing records. Both resolve relative paths against the controller's working directory and create directories as needed.

`Https` posts the record as `application/json`. Set `GANTRY_HISTORY_BEARER_TOKEN` in the controller's environment if the endpoint requires bearer authentication.

`Splunk` posts the record under the `event` key to the full HTTPS `/services/collector/event` URL. Set `GANTRY_HISTORY_SPLUNK_TOKEN` in the controller's environment. Gantry authenticates with the `Splunk` scheme. The token's configuration supplies the index and other defaults. [Splunk HEC event format](https://help.splunk.com/en/data-management/collect-http-event-data/use-hec-in-splunk-enterprise/format-events-for-http-event-collector)

Both HTTP destinations require HTTPS URLs without user information, query strings, or fragments. Gantry validates TLS certificates and sends one POST per destination with a five-second timeout. It accepts a 2xx HTTP status and disables redirects and delivery retries. Use a Splunk HEC token with indexer acknowledgment disabled.

## Custom loggers

`AddHistory` accepts a `Func<ExecutionHistoryRecord, Task>`. The callback receives the same sanitized record as the built-in destinations, including its target counts. Gantry awaits each callback before returning from the run. Callbacks can run concurrently.

```csharp
builder.AddHistory(record => auditStore.SaveAsync(record));
```

Gantry delivers a record for each run that reaches the plan or apply command, including failed, cancelled, and declined runs. `--json` continues to write its event stream and summary to stdout. If a logger fails, Gantry writes a fixed warning to stderr and returns the plan or apply exit code.

## Record contents

The record includes a schema version, UTC start time, duration in milliseconds, phase, pipeline, environment, exit code and outcome. Outcomes are `succeeded`, `failed`, `cancelled` and `declined`. A name appears only after Gantry resolves it. History keeps identifiers of up to 128 ASCII letters, digits, periods, underscores and hyphens, and masks identifiers that match known credential patterns.

Target rows count changed, unchanged, deferred, skipped, failed and recovered steps. Plan rows describe proposed changes. Apply rows count completed apply steps, including steps completed before a failure or cancellation. A controller row counts local steps when present. Run and target error and warning counts can include failures before any step completes, such as a connection failure.

History excludes command text and output, configuration values, credential fields, step names, diagnostic text, summaries and diffs.
