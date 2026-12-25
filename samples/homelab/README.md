# Homelab sample

The [sample host](gantry.cs) uses [AddPipeline registrations](Pipelines/HomelabPipelines.cs) for AdGuard rewrites, a Linux and Windows metrics service, Pelican updates, and SharePoint sessions. Each registration selects a folder under [projects](projects) for shared inputs and environment-specific overlays.

Run these commands from this directory with the .NET 11 SDK. The CLI builds and runs the sample host locally. These commands do not connect to targets or resolve secrets.

```sh
dotnet run --project ../../src/Gantry.Cli -- list
dotnet run --project ../../src/Gantry.Cli -- check --all
dotnet run --project ../../src/Gantry.Cli -- check adguard-rewrites --env lab
dotnet run --project ../../src/Gantry.Cli -- show metrics-service --env home --details
```

For live use, supply your target addresses and SSH credentials, verified host key pins, release artifact URLs and digests, and SharePoint tenant settings. The metrics pipeline resolves its configuration from Azure Key Vault in the [home environment](environments/home.yaml). In `lab`, it reads the controller environment variable `GANTRY_LAB_METRICS_CONFIG`. For `home`, set the vault URL and grant the controller's Azure identity permission to read the configured secret. The `home` environment requires an explicit `--env home` on apply.
