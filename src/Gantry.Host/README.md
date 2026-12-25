# Gantry.Host

Build a Gantry command-line app that runs your own configuration and automation pipelines.

In a .NET 11 console app, import `Gantry.Host` and register your pipeline factory. SSH is the default transport. Register any optional secret providers before starting the host.

```csharp
return await GantryHost.CreateBuilder(args)
    .AddPipeline("deploy", Build)
    .RunAsync();
```

[Gantry documentation](https://github.com/PatrickMatthiesen/Gantry/blob/main/README.md#using-gantry-in-your-own-repo-with-gantryhost)
