# Scaling Gantry runs

Gantry opens up to 100 target connections at a time during startup and when entering an `ElevatedSession`. During startup, the limit covers the connection and any required elevation check across all selected targets. For `ElevatedSession`, it covers opening the elevated connection and named shell and verifying elevation in both. The limit applies to each plan or apply phase. Gantry keeps successful startup sessions open for the work in that phase.

Set `GANTRY_MAX_CONNECTIONS` to a positive integer to change the limit. Use `unlimited` or `0` to remove the connection cap. An unset, empty or invalid value uses the default of 100.

```bash
export GANTRY_MAX_CONNECTIONS=25
```

Engine callers can set `EngineRequest.MaxConnections` to override the environment. A positive integer caps concurrency, `0` allows unlimited concurrency, and `null` uses the environment and default. A negative request value is invalid.

```csharp
var request = new EngineRequest(pipeline, environment) { MaxConnections = 25 };
```

Gantry completes startup before running pipeline steps. If a target fails to connect or verify elevation, Gantry attempts the remaining targets, reports preflight failures and closes sessions that opened. Cancelling startup stops queued connections and closes sessions that opened.

Use scope dispatch and `maxInFlight` to control pipeline step concurrency and ordinary child shell openings. The lower of the connection and scope limits governs elevated session setup.

## Serial and batch dispatch

When a scope splits targets into cohorts, Gantry builds one index for all selected target IDs and a smaller index for each cohort's target IDs. Scope membership checks also account for ancestor cohorts, conditional branches and failures. Scope exports retain the same target membership and values across cohorts.

The allocation regression test runs one serial scope with one assertion per target against the in-memory transport. It records process-wide allocations and elapsed time for `PlanAsync`, including validation, startup, execution and cleanup. Target and transport setup happens outside the measured interval.

```bash
dotnet test tests/Gantry.Tests/Gantry.Tests.csproj -c Release \
  --filter FullyQualifiedName~SerialDispatchAllocationsScaleWithTargetCount \
  --logger "console;verbosity=detailed"
```

In-memory measurements on Linux with .NET 11 used Release builds of base revision `46b9406` and the scaling changes. Each value is the median of three runs after two warmup runs. Both builds used `DOTNET_TieredCompilation=0` for the measurement.

| Targets | Base elapsed | Updated elapsed | Base allocations | Updated allocations |
| ---: | ---: | ---: | ---: | ---: |
| 1,000 | 59.8 ms | 22.1 ms | 79.8 MiB | 10.0 MiB |
| 2,000 | 185.9 ms | 36.0 ms | 314.3 MiB | 20.1 MiB |
| 4,000 | 666.9 ms | 106.2 ms | 628.3 MiB | 39.6 MiB |
| 8,000 | 3,968.5 ms | 279.9 ms | 2,541.1 MiB | 79.1 MiB |
