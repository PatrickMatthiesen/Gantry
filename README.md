<img src="assets/icon.svg" width="64" height="64" alt="">

# Gantry

Gantry is a controller-only configuration and automation engine for Linux and Windows. Pipelines use a C# builder. The SSH transport uses persistent shells and Windows SFTP without installing Gantry on targets.

See [Gantry concepts](docs/concepts.md) for terminology and the planned v0.2 configuration and CLI behavior.

## Quick start

Use the .NET 11 SDK.

```sh
dotnet build
dotnet test
```

Run the homelab metrics pipeline with in-memory Linux and Windows targets. Each CLI process starts with fresh demo targets.

```sh
solution=samples/homelab/gantry.solution.yaml
dotnet run --project src/Gantry.Cli -- list --solution "$solution"
dotnet run --project src/Gantry.Cli -- check --solution "$solution" --env home --pipeline metrics-service
dotnet run --project src/Gantry.Cli -- plan --solution "$solution" --env home --pipeline metrics-service --demo
dotnet run --project src/Gantry.Cli -- apply --solution "$solution" --env home --pipeline metrics-service --demo
```

`check` validates the pipeline locally. Add `--json` to any command for newline-delimited JSON. Use `--skip-secrets` with `plan` to defer secret operations.

The homelab manifest registers its pipeline project relative to `gantry.solution.yaml`. Set the reference pipeline inputs under `inputs` in [home.yaml](samples/homelab/environments/home.yaml). Artifact URLs and their pinned SHA-256 digests have separate inputs.

## Project interfaces

| Project | Core interfaces |
| --- | --- |
| Gantry.Transport.Ssh | [ITargetTransport and ITargetSession](src/Gantry.Core/Abstractions/Transport.cs) |
| Gantry.Secrets | [ISecretProvider, ISecretResolver, and SecretLease](src/Gantry.Core/Abstractions/Secrets.cs) |
| Gantry.Engine | [IGantryEngine and result types](src/Gantry.Core/Abstractions/Engine.cs), [IR](src/Gantry.Core/Ir), [IValueReader](src/Gantry.Core/Ir/ValueRef.cs) |
| Gantry.Cli | [IGantryEngine and ExecutionEvent](src/Gantry.Core/Abstractions/Engine.cs), [configuration model](src/Gantry.Core/Model/Configuration.cs) |

- The engine resolves selectors against the environment inventory. It waits for a scope's cohort before starting the next sibling. The inventory order determines batch and serial order.
- Output handles use reference identity. The engine resolves a handle in the current target and execution scope. An output that depends on an apply-only operation is deferred during planning. Don't infer a runtime value from the handle's name.
- The root transport session defaults to `sh` on Linux and `pwsh` on Windows. A child session with no shell specified inherits its parent's shell kind. That child has its own shell state and stays open through init and body. `ReadExec` declares a read-only probe. `ExecWrite`, including `SessionBuilder.Exec`, executes during apply. Plan defers session work whose required initialization is apply-only.
- Apply reads each transform's current file after preceding operations. Publication checks the revision under a target-side lock and atomically renames the staged file. The lock coordinates Gantry writers. A writer that ignores the lock can still modify the destination between the digest check and rename.
- File publication requires an existing destination directory trusted by the deployment account. Linux uses GNU coreutils, Bash and `flock`. Windows stages on NTFS and publishes the staged file with its ACL.
- Gantry records a stop before dispatch when the service is running. On cancellation or a lost stop response, Gantry gets up to 15 seconds to reconnect and restore previously running services.
- The resolver routes by provider ID and transfers ownership of the secret bytes in a `SecretLease`. The consumer disposes the lease after the last read. Compare secret content with a controller-held HMAC key. Keep secret content, digests, and raw command output out of plans and events.
