# File-based pipeline test

After reviewing dependencies, use the .NET 11 SDK from the Gantry solution root and set `GANTRY_VERSION` to the version used by the reviewed host.

```sh
dotnet new xunit --framework net11.0 --no-restore -o PipelineTests
dotnet add PipelineTests/PipelineTests.csproj package Gantry.Testing --version "$GANTRY_VERSION"
```

Add these entries to `PipelineTests/PipelineTests.csproj`. Narrow the globs to match the host's `#:include` directives if necessary.

```xml
<ItemGroup>
  <Compile Include="../projects/**/*.cs;../modules/**/*.cs"
           Exclude="../projects/**/bin/**;../projects/**/obj/**;../modules/**/bin/**;../modules/**/obj/**" />
</ItemGroup>
```

For module packages such as `Gantry.Modules.Apt` or `Gantry.Modules.Dnf`, add the same version used by the host. If the host uses `#:project` for a module, add a `ProjectReference` to that project and omit its files from the source glob. Verify that the pinned Core APIs support validated `WriteFile` and `ServiceEnsure` with `reloadOnChange` before using this example.

Use this pipeline in `projects/api/pipeline.cs`. In an existing solution, exercise the registered factory from its actual source file. To register this example in a file-based host, add `.AddPipeline("api", ApiProject.Build, project: "api")` to the builder before `RunAsync`.

```csharp
using System.Text.Json;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

internal static class ApiProject
{
    public const string ConfigPath = "/etc/example-api.json";
    public const string ServiceName = "example-api";

    public static Pipeline Build(IReadOnlyDictionary<string, object?> inputs)
    {
        var workers = new PipelineInputs(inputs).Get("workers", 1L);
        var desired = JsonSerializer.SerializeToUtf8Bytes(new { workers });
        return PipelineBuilder.Build("api", graph =>
            graph.Scope(new GroupSelector("api"), scope =>
            {
                scope.ReadExec(new ShellCommand("hostname"), name: "Check hostname");
                var config = scope.WriteFile(scope.Platform.Linux(ConfigPath), desired,
                    validateCommand: "jq -e . %s", name: "Write config");
                scope.ServiceEnsure(scope.Platform.Linux(new SystemdServiceSpec(ServiceName)),
                    name: "Ensure API", reloadOnChange: [config]);
            }));
    }
}
```

This pipeline also ensures the service is running when the file is unchanged. For a notification-only handler, keep the service step inside a `When` on the file's actual change result and assert that the handler step is absent on a converged apply.

Put the test in `PipelineTests/ApiTests.cs`. The hostname probe has one call in the explicit plan and two in each apply. The fixture simulates `jq` and systemd.

```csharp
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Testing;
using Xunit;

public sealed class ApiTests
{
    private const string Node = "api-01";
    private const string Other = "other-01";
    private const string OldConfig = """{"workers":1}""";
    private const string NewConfig = """{"workers":2}""";

    [Fact]
    public async Task ChangedConfigReloadsOnce()
    {
        var fixture = CreateFixture(new CommandResult(0, "", ""));
        var target = fixture.Target(Node);

        (await fixture.PlanAsync(ApiProject.Build)).AssertSucceeded()
            .AssertChanged(Node, "Write config")
            .AssertChanged(Node, "Ensure API");
        target.AssertFile(ApiProject.ConfigPath, OldConfig);
        target.AssertCommandInvoked("hostname", count: 1);
        target.AssertCommandInvoked(IsValidator, count: 0);
        Assert.Empty(target.ServiceActions);

        (await fixture.ApplyAsync(ApiProject.Build)).AssertSucceeded()
            .AssertChanged(Node, "Write config")
            .AssertChanged(Node, "Ensure API");
        target.AssertFile(ApiProject.ConfigPath, NewConfig);
        target.AssertService(ApiProject.ServiceName, ServiceState.Running);
        target.AssertCommandInvoked("hostname", count: 3);
        target.AssertCommandInvoked(IsValidator, count: 1);
        Assert.Equal((ApiProject.ServiceName, ServiceAction.Reload), Assert.Single(target.ServiceActions));

        (await fixture.ApplyAsync(ApiProject.Build)).AssertSucceeded()
            .AssertStep(Node, "Write config", StepOutcome.Unchanged)
            .AssertStep(Node, "Ensure API", StepOutcome.Unchanged);
        target.AssertFile(ApiProject.ConfigPath, NewConfig);
        target.AssertCommandInvoked("hostname", count: 5);
        target.AssertCommandInvoked(IsValidator, count: 1);
        target.AssertServiceAction(ApiProject.ServiceName, ServiceAction.Reload, count: 1);
        Assert.Single(target.ServiceActions);

        var other = fixture.Target(Other);
        other.AssertFile(ApiProject.ConfigPath, OldConfig);
        Assert.Empty(other.Commands);
        Assert.Empty(other.ServiceActions);
    }

    [Fact]
    public async Task InvalidConfigLeavesLiveFileAndServiceAlone()
    {
        var fixture = CreateFixture(new CommandResult(1, "", "invalid configuration"));
        var target = fixture.Target(Node);

        var result = await fixture.ApplyAsync(ApiProject.Build);

        Assert.False(result.Succeeded);
        result.AssertStep(Node, "Write config", StepOutcome.Failed);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "FILE_VALIDATION");
        target.AssertCommandInvoked(IsValidator, count: 1);
        target.AssertFile(ApiProject.ConfigPath, OldConfig);
        target.AssertService(ApiProject.ServiceName, ServiceState.Running);
        Assert.Empty(target.ServiceActions);
    }

    private static PipelineFixture CreateFixture(CommandResult validation) => new PipelineFixture()
        .WithInput("workers", 2L)
        .WithTarget(new TargetHost(Node, "192.0.2.10", TargetOs.Linux) { Groups = ["api"] }, target => target
            .WithFile(ApiProject.ConfigPath, OldConfig)
            .WithService(ApiProject.ServiceName, ServiceState.Running)
            .WithCommandResponse("hostname", new CommandResult(0, Node, ""))
            .WithCommandResponse(IsValidator, validation))
        .WithTarget(new TargetHost(Other, "192.0.2.11", TargetOs.Linux) { Groups = ["other"] }, target => target
            .WithFile(ApiProject.ConfigPath, OldConfig));

    private static bool IsValidator(ShellCommand command) =>
        command.Script == "jq -e . \"$GANTRY_VALIDATION_PATH\"" &&
        command.Environment?.TryGetValue("GANTRY_VALIDATION_PATH", out var path) == true &&
        path.StartsWith(ApiProject.ConfigPath + ".gantry-", StringComparison.Ordinal);
}
```

Run the test with `dotnet test PipelineTests/PipelineTests.csproj`. For a behavioral probe whose result changes, use `WithCommandResponses` in actual call order. For example, if it runs once in every phase above and an apply changes its result, supply drift for the explicit plan, preflight, and first apply probe, then converged state for the second apply's preflight and execution probes. Check where the probe sits relative to the write before choosing the responses.
