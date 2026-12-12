---
name: gantry-testing
description: Write or debug offline Gantry pipeline tests with Gantry.Testing PipelineFixture. Use for target selection, command simulation, idempotency, file and service behavior, and separate solution and inventory checks.
---

# Test Gantry pipelines

Start with the pipeline factory registered by the host. Read the scopes, input types, and module calls to pick a target that exercises the behavior. Review the host, included C# and build files, and dependency sources and versions before running `dotnet test` or `gantry check`. Both can execute local project code. `PipelineFixture` simulates target operations, and apply still executes controller callbacks such as `LocalAction`. Use synthetic hosts, values, and files. If the pipeline needs a secret, use `WithSecret` with a fake value and the matching `SecretRef` provider, key, and version. Keep real secrets out of fixtures and output. Run live `gantry plan` or `gantry apply` only with authorization for that operation.

## Set up the fixture

Use a test framework and target framework compatible with the host's pinned packages. The file-based example uses xUnit and `net11.0`. Match `Gantry.Testing` to the host's Gantry version and verify optional APIs against those packages. For a file-based host, compile the same `projects/` and `modules/` sources into the test project so it can call internal factories. Omit the top-level `gantry.cs` entry point and mirror dependencies from `#:package` and `#:project` directives. For an SDK pipeline project, use a `ProjectReference` and expose its factory to the test assembly. See [the working example](references/file-based-example.md) for a validated file write with a reload.

Use `WithTarget(new TargetHost(...), configure)` to seed the matching OS, `Groups`, and any variables the real scope uses. Set inputs with `WithInput` and pass the factory to `PlanAsync` and `ApplyAsync` when it takes an input dictionary. Use `Target(id)` to inspect a target, `WithFile` and `WithService` to set its starting state, and `WithTargetFilter` when testing a CLI-style target filter.

## Assert the behavior

- Register an exact `WithCommandResponse` for custom scripts or a narrow `ShellCommand` predicate when environment or timeout matters. The first matching predicate precedes exact responses and built-in simulation. Leave built-in service commands to the simulator so it updates service state and records `ServiceActions`. Unknown commands and predicate exceptions produce fixture error diagnostics even if rescue recovers. Call `AssertSucceeded()` on every expected-success result.
- Match validators against the command Gantry executes. It rewrites a standalone `%s` to `"$GANTRY_VALIDATION_PATH"` on Linux or `$env:GANTRY_VALIDATION_PATH` on Windows and puts the staged path in that environment variable. Use the rewritten script and check the environment. Gantry runs the validator on a changed apply before publication. Plan and unchanged apply skip it.
- Run a fixture sequentially. Files, services, and command history persist. Each `ApplyAsync` runs a preflight plan before executing changes. A probe that runs once in each phase is called twice per apply, plus once per explicit plan. `WithCommandResponses` returns ordered results and repeats the final result. Check exact invocation counts or order to catch extra calls.
- Seed known drift. Assert named steps and verify plan preserves state. Check first-apply changes, exact rendered bytes, and action counts. On the second apply, assert `StepOutcome.Unchanged` for executed steps and absence of steps skipped by `When`. Check that action counts stay fixed. `AssertIdempotentAsync` checks the second apply for changes, failures, and recoveries. Assert first-apply effects explicitly.
- Test file metadata drift separately. Seed matching bytes with a different mode or group using a setup `WriteFile` and `PosixFileAccess`. Check that apply corrects access, preserves bytes, and triggers the expected handler once. For a notification-only handler, keep the `When` guard on the write's change result. Start another case with matching bytes and access and a stopped service. Assert that the handler step is absent and the service stays stopped.
- Assert the actual service action with `AssertServiceAction` or `ServiceActions`. Start and stop take precedence over restart, and restart over reload. For deferral tests, check `PlanDisposition.Deferred`, whether the service probe ran, and any dependent step's disposition. A deferred restart can hold back a known reload. A known restart can supersede a deferred host-local reload.
- Cover failures and untouched state relevant to the change. For example, return a nonzero validator result, require `FILE_VALIDATION` and a failed step, and assert the live file is intact and no service action ran. For a host outside the selector, assert its original file, empty command history, and zero service actions. An expected failure should match the intended diagnostic so an unhandled mock cannot satisfy it.

## Simulate optional operations

Use the cases that match the pinned Gantry APIs and the pipeline.

- For DNF, mock the module's actual RPM and DNF probe and apply scripts with representative snapshots. Cover drift, the expected transaction, and a converged second apply. Assert that plan issues only read probes and that the apply command runs only on drift.
- For typed facts, mock the OS-specific probe with a narrow predicate. Where supported, match its `GANTRY_ENGINE_OPERATION=host-facts` environment entry. Assert the typed values or the branch they select, no probe for an untaken branch, and cache reuse within each phase. Apply preflight and execution collect facts separately.
- For `ElevatedSession`, use an instrumented in-memory transport to assert elevation was requested and verified and that later steps return to the parent session. Use the checker to verify OS and operation restrictions. Live sudo permissions require separate verification.
- For C# or Liquid rendering, supply synthetic inputs and assert exact file bytes for both defaults and host overrides. Include whitespace, escaping, and missing values if they affect the destination format or template.
- To test apply confirmation, use a fake CLI console and in-memory engine, or set `EngineRequest.ApproveApplyAsync` with an engine that supports it. Assert that declining a successful preflight leaves target state intact. Fixture `ApplyAsync` exercises the engine without the interactive CLI prompt.

## Check the YAML and host registration

Check the installed CLI's help outside the solution. Where available, `gantry inventory` reads static inventory overlays and `gantry doctor` checks local SDK and default SSH prerequisites. Both run without the host or target sessions. Inspect YAML directly if these commands are unavailable. `gantry ping --env dev --target web-01` builds and runs the trusted host and opens a live session through the deployment transport selectors. SSH is the default. Get separate authorization before running it.

From the trusted solution root, use `gantry list` to see registered pipelines and their projects. Run `gantry check --all` separately from `dotnet test` where supported. It runs the host and validates the graph and resolved configuration for each pipeline and environment pair without connecting to targets. Only `--env <name>` narrows the matrix. On older versions, check pairs individually. Use `gantry check <pipeline> --env <name> --explain` where supported for provenance, and add `--redact` if available before sharing value output. Review remaining metadata and keep raw values private. Fixtures use only the targets and inputs supplied by the test.
