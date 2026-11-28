using System.Text.Json;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Host;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

public sealed class HostTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("gantry-host-");
    private readonly string _manifest;

    public HostTests()
    {
        _manifest = Path.Combine(_directory.FullName, "gantry.solution.yaml");
        File.WriteAllText(_manifest, """
            name: external
            projects: [External.csproj]
            defaultEnvironment: home
            environments: [home]
            """);
        File.WriteAllText(Path.Combine(_directory.FullName, "External.csproj"),
            """<Project Sdk="Microsoft.NET.Sdk" />""");
        var home = _directory.CreateSubdirectory("home");
        File.WriteAllText(Path.Combine(home.FullName, "env.yaml"), """
            protected: true
            inputs: {label: environment}
            secretProviders: [{id: sample, kind: custom, settings: {prefix: sample}}]
            targets:
              - {id: first, address: first.example.test, os: linux}
              - {id: second, address: second.example.test, os: linux}
            """);
        var project = home.CreateSubdirectory("external");
        File.WriteAllText(Path.Combine(project.FullName, "config.yaml"), "inputs: {label: project}");
    }

    [Fact]
    public async Task ListUsesRegisteredNamesWithoutAHomelabRegistry()
    {
        var result = await RunAsync("list");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["custom-pipeline", "metricsService"],
            result.Summary.GetProperty("pipelines").EnumerateArray().Select(item => item.GetString()));
    }

    [Fact]
    public async Task CheckExplainsProjectInputsAndAcceptsTheCustomProviderKind()
    {
        var result = await RunAsync("check", "custom-pipeline", "--explain", "--env", "home");

        Assert.Equal(0, result.ExitCode);
        var label = Assert.Single(result.Summary.GetProperty("provenance").EnumerateArray(),
            entry => entry.GetProperty("key").GetString() == "label");
        Assert.Equal("project", label.GetProperty("displayValue").GetString());
        Assert.Equal("project", label.GetProperty("origin").GetProperty("layer").GetString());
    }

    [Fact]
    public async Task CheckValidatesThePipelinesOwnInputSchema()
    {
        File.WriteAllText(Path.Combine(_directory.FullName, "home", "external", "config.yaml"), "inputs: {label: 42}");

        var result = await RunAsync("check", "custom-pipeline", "--explain", "--env", "home");

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("INPUT_TYPE", result.Summary.GetProperty("diagnostics")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task PlanDemoUsesTheCustomPipelineAndFiltersTargets()
    {
        var result = await RunAsync("plan", "custom-pipeline", "--demo", "--target", "first.example.test");

        Assert.Equal(0, result.ExitCode);
        var step = Assert.Single(result.Summary.GetProperty("steps").EnumerateArray());
        Assert.Equal("first", step.GetProperty("targetId").GetString());
        Assert.Equal("Write project", step.GetProperty("path").EnumerateArray().Last().GetString());
    }

    [Fact]
    public async Task ApplyDemoRequiresAnExplicitProtectedEnvironmentAndRunsAParameterlessPipeline()
    {
        var blocked = await RunAsync("apply", "--pipeline", "metricsService", "--demo", "--target", "second", "--yes");
        Assert.Equal(1, blocked.ExitCode);
        Assert.Equal("ENVIRONMENT_PROTECTED", blocked.Summary.GetProperty("diagnostics")[0].GetProperty("code").GetString());

        var applied = await RunAsync("apply", "--pipeline", "metricsService", "--demo", "--target", "second", "--env", "home");
        Assert.Equal(0, applied.ExitCode);
        var step = Assert.Single(applied.Summary.GetProperty("steps").EnumerateArray());
        Assert.Equal("second", step.GetProperty("targetId").GetString());
        Assert.Equal("Write without inputs", step.GetProperty("path").EnumerateArray().Last().GetString());
    }

    private async Task<(int ExitCode, JsonElement Summary)> RunAsync(params string[] args)
    {
        using var terminal = new StringWriter();
        using var json = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(terminal)
        });

        var exit = await GantryHost.CreateBuilder([.. args, "--solution", _manifest, "--json"])
            .AddPipeline("custom-pipeline", inputs =>
                Build($"Write {inputs["label"]}", new InputSchema([new InputField("label", InputFieldType.String)])),
                project: "external")
            .AddPipeline("metricsService", () => Build("Write without inputs"))
            .AddSecretProvider("custom", _ => throw new InvalidOperationException("This command must not construct providers."))
            .RunAsync(console, json);
        using var summary = JsonDocument.Parse(json.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1]);
        return (exit, summary.RootElement.Clone());
    }

    private static Pipeline Build(string step, InputSchema? schema = null) =>
        PipelineBuilder.Build("test", pipeline =>
            pipeline.Scope(new AllTargets(), scope => scope.ExecWrite(new ShellCommand("true"), step)), schema);

    public void Dispose() => _directory.Delete(recursive: true);
}
