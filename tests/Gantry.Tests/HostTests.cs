using System.Collections.Concurrent;
using System.Text.Json;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Host;
using Gantry.Secrets.CyberArk;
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
        Assert.Equal(["custom-pipeline", "metricsService", "first-only", "wait-ready"],
            result.Summary.GetProperty("pipelines").EnumerateArray().Select(item => item.GetString()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ListCombinesDeclaredRegisteredAndConfiguredProjectsWithoutBuildingPipelines(bool useJson)
    {
        File.WriteAllText(_manifest, """
            name: external
            projects: [empty, nested/extra.csproj, external]
            environments: [stage.yaml, home]
            """);
        File.WriteAllText(Path.Combine(_directory.FullName, "stage.yaml"), "{}");
        var configured = _directory.CreateSubdirectory(Path.Combine("projects", "configured"));
        File.WriteAllText(Path.Combine(configured.FullName, "config.yaml"), "inputs: {label: configured}");
        var homeOnly = _directory.CreateSubdirectory(Path.Combine("home", "a-home-only"));
        File.WriteAllText(Path.Combine(homeOnly.FullName, "config.yaml"), "inputs: {label: home-only}");
        using var terminal = new StringWriter();
        using var output = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
            Out = new AnsiConsoleOutput(terminal)
        });
        console.Profile.Capabilities.Unicode = true;
        string[] args = ["list", "--solution", _manifest];
        if (useJson)
            args = [.. args, "--json"];

        var exit = await GantryHost.CreateBuilder(args)
            .AddPipeline("runtime-pipeline", FailIfBuilt, project: "runtime-[project]")
            .AddPipeline("deploy-[example]", FailIfBuilt, project: "external")
            .AddPipeline("case-sensitive", FailIfBuilt, project: "Configured")
            .AddPipeline("empty", FailIfBuilt)
            .AddPipeline("smoke", FailIfBuilt, project: "external")
            .AddPipeline("loose", FailIfBuilt)
            .RunAsync(console, output);

        Assert.Equal(0, exit);
        if (useJson)
        {
            Assert.Empty(terminal.ToString());
            using var document = JsonDocument.Parse(output.ToString());
            var summary = document.RootElement;
            Assert.Equal(1, summary.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("list", summary.GetProperty("phase").GetString());
            Assert.Equal("external", summary.GetProperty("solution").GetString());
            Assert.Equal(["stage", "home"], Names(summary, "environments"));
            Assert.Equal(["runtime-pipeline", "deploy-[example]", "case-sensitive", "empty", "smoke", "loose"],
                Names(summary, "pipelines"));
            Assert.Equal(["empty", "loose"], Names(summary, "unassignedPipelines"));
            Assert.Collection(summary.GetProperty("projects").EnumerateArray(),
                project => AssertProject(project, "empty"),
                project => AssertProject(project, "nested/extra.csproj"),
                project => AssertProject(project, "external", "deploy-[example]", "smoke"),
                project => AssertProject(project, "runtime-[project]", "runtime-pipeline"),
                project => AssertProject(project, "Configured", "case-sensitive"),
                project => AssertProject(project, "configured"),
                project => AssertProject(project, "a-home-only"));
        }
        else
        {
            Assert.Empty(output.ToString());
            Assert.Equal("""
                external
                ├── Environments
                │   ├── stage
                │   └── home
                ├── Projects
                │   ├── empty
                │   │   └── no pipelines
                │   ├── nested/extra.csproj
                │   │   └── no pipelines
                │   ├── external
                │   │   ├── deploy-[example]
                │   │   └── smoke
                │   ├── runtime-[project]
                │   │   └── runtime-pipeline
                │   ├── Configured
                │   │   └── case-sensitive
                │   ├── configured
                │   │   └── no pipelines
                │   └── a-home-only
                │       └── no pipelines
                └── Unassigned pipelines
                    ├── empty
                    └── loose
                """, terminal.ToString().TrimEnd(), ignoreLineEndingDifferences: true);
        }

        static Pipeline FailIfBuilt() => throw new InvalidOperationException("List must not build pipelines.");

        static IEnumerable<string?> Names(JsonElement element, string property) =>
            element.GetProperty(property).EnumerateArray().Select(item => item.GetString());

        static void AssertProject(JsonElement project, string name, params string[] pipelines)
        {
            Assert.Equal(name, project.GetProperty("name").GetString());
            Assert.Equal(pipelines, Names(project, "pipelines"));
        }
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

    [Theory]
    [InlineData("show", "custom-pipeline")]
    [InlineData("check", "--all")]
    public async Task OfflineCommandsDoNotSelectOrOpenTransports(string command, string option)
    {
        var result = await RunAsync(command, option);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.SelectedTargets);
        Assert.Empty(result.OpenedTargets);
    }

    [Fact]
    public async Task CheckAcceptsRegisteredCyberArkKindWithoutConstructingProviders()
    {
        var envPath = Path.Combine(_directory.FullName, "home", "env.yaml");
        var environment = File.ReadAllText(envPath).Replace("kind: custom, settings: {prefix: sample}",
            "kind: cyberark, settings: {}", StringComparison.Ordinal);
        File.WriteAllText(envPath, environment);

        var result = await RunAsync("check", "custom-pipeline");

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task PlanUsesTheCustomPipelineAndFiltersTargets()
    {
        var result = await RunAsync("plan", "custom-pipeline", "--target", "first.example.test");

        Assert.Equal(0, result.ExitCode);
        var step = Assert.Single(result.Summary.GetProperty("steps").EnumerateArray());
        Assert.Equal("first", step.GetProperty("targetId").GetString());
        Assert.Equal("Write project", step.GetProperty("path").EnumerateArray().Last().GetString());
        Assert.Equal(["first"], result.SelectedTargets);
        Assert.Equal(["first"], result.OpenedTargets);
    }

    [Fact]
    public async Task PlanUsesDifferentRegisteredTransportsForDifferentTargets()
    {
        var result = await RunAsync("plan", "custom-pipeline");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["first", "second"], result.Summary.GetProperty("steps").EnumerateArray()
            .Select(step => step.GetProperty("targetId").GetString()).Order());
        Assert.Equal(["first", "second"], result.SelectedTargets);
        Assert.Equal(["first", "second"], result.OpenedTargets);
    }

    [Theory]
    [InlineData("plan", false)]
    [InlineData("plan", true)]
    [InlineData("apply", false)]
    [InlineData("apply", true)]
    public async Task StrictTransportModeFailsWithActionableDiagnosticWhenNoSelectorMatches(
        string command, bool registerNonmatchingSelector)
    {
        ConfigureUnusableSshIdentity();
        var mode = registerNonmatchingSelector ? TransportMode.StrictFirstOnly : TransportMode.StrictWithoutSelectors;
        string[] args = command == "plan"
            ? ["plan", "custom-pipeline", "--target", "second"]
            : ["apply", "custom-pipeline", "--target", "second", "--env", "home", "--yes"];
        var result = await RunAsync(mode, args);

        Assert.Equal(1, result.ExitCode);
        Assert.False(result.Summary.GetProperty("succeeded").GetBoolean());
        var diagnostic = Assert.Single(result.Summary.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("TARGET_TRANSPORT_UNAVAILABLE", diagnostic.GetProperty("code").GetString());
        Assert.Contains("'second'", diagnostic.GetProperty("message").GetString());
        Assert.Contains("AddTargetTransport", diagnostic.GetProperty("message").GetString());
        Assert.Equal(registerNonmatchingSelector ? ["second"] : Array.Empty<string>(), result.SelectedTargets);
        Assert.Empty(result.OpenedTargets);
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("apply")]
    public async Task StrictTransportModeUsesRegisteredMatchingSelectors(string command)
    {
        ConfigureUnusableSshIdentity();
        string[] args = command == "plan"
            ? ["plan", "custom-pipeline"]
            : ["apply", "custom-pipeline", "--env", "home", "--yes"];
        var result = await RunAsync(TransportMode.StrictWithSelectors, args);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["first", "second"], result.SelectedTargets);
        Assert.Equal(["first", "second"], result.OpenedTargets);
        Assert.Equal(["first", "second"], result.Summary.GetProperty("steps").EnumerateArray()
            .Select(step => step.GetProperty("targetId").GetString()).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultTransportModeStillUsesSshWhenNoSelectorMatches(bool registerNonmatchingSelector)
    {
        ConfigureUnusableSshIdentity();
        var mode = registerNonmatchingSelector ? TransportMode.DefaultFirstOnly : TransportMode.DefaultWithoutSelectors;
        var result = await RunAsync(mode, "plan", "custom-pipeline", "--target", "second");

        Assert.Equal(1, result.ExitCode);
        var diagnostic = Assert.Single(result.Summary.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("SSH_HOST_KEY_PIN_MISSING", diagnostic.GetProperty("code").GetString());
        Assert.Equal(registerNonmatchingSelector ? ["second"] : Array.Empty<string>(), result.SelectedTargets);
        Assert.Empty(result.OpenedTargets);
    }

    [Fact]
    public async Task PlanDoesNotSelectTargetsOutsidePipelineScope()
    {
        var result = await RunAsync("plan", "first-only");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["first"], result.SelectedTargets);
        Assert.Equal(["first"], result.OpenedTargets);
    }

    [Fact]
    public async Task ApplyRequiresAnExplicitProtectedEnvironmentAndRunsAParameterlessPipeline()
    {
        var blocked = await RunAsync("apply", "--pipeline", "metricsService", "--target", "second", "--yes");
        Assert.Equal(1, blocked.ExitCode);
        Assert.Equal("ENVIRONMENT_PROTECTED", blocked.Summary.GetProperty("diagnostics")[0].GetProperty("code").GetString());
        Assert.Empty(blocked.SelectedTargets);
        Assert.Empty(blocked.OpenedTargets);

        var applied = await RunAsync("apply", "--pipeline", "metricsService", "--target", "second", "--env", "home", "--yes");
        Assert.Equal(0, applied.ExitCode);
        var step = Assert.Single(applied.Summary.GetProperty("steps").EnumerateArray());
        Assert.Equal("second", step.GetProperty("targetId").GetString());
        Assert.Equal("Write without inputs", step.GetProperty("path").EnumerateArray().Last().GetString());
        Assert.Equal(["second"], applied.SelectedTargets);
        Assert.Equal(["second"], applied.OpenedTargets);
    }

    [Fact]
    public async Task WaitUntilPlanAndApplyRenderJsonSummaries()
    {
        var plan = await RunAsync("plan", "wait-ready", "--target", "first");
        Assert.Equal(0, plan.ExitCode);
        var pending = Assert.Single(plan.Summary.GetProperty("steps").EnumerateArray());
        Assert.Equal("deferred", pending.GetProperty("disposition").GetString());
        Assert.StartsWith("Will wait until", pending.GetProperty("summary").GetString());

        var apply = await RunAsync("apply", "wait-ready", "--target", "first", "--env", "home", "--yes");
        Assert.Equal(0, apply.ExitCode);
        var ready = Assert.Single(apply.Summary.GetProperty("steps").EnumerateArray());
        Assert.Equal("unchanged", ready.GetProperty("outcome").GetString());
        Assert.Contains("3 attempts", ready.GetProperty("summary").GetString());
    }

    private Task<(int ExitCode, JsonElement Summary, string[] SelectedTargets, string[] OpenedTargets)> RunAsync(params string[] args) =>
        RunAsync(TransportMode.DefaultWithSelectors, args);

    private async Task<(int ExitCode, JsonElement Summary, string[] SelectedTargets, string[] OpenedTargets)> RunAsync(
        TransportMode mode, params string[] args)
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

        var transports = new Dictionary<string, InMemoryTargetTransport>();
        var hosts = new Dictionary<string, InMemoryTarget>();
        foreach (var target in Assert.Single(new SolutionLoader().Load(_manifest).Environments).Targets)
        {
            var transport = new InMemoryTargetTransport();
            transports.Add(target.Id, transport);
            var host = transport.AddHost(target);
            hosts.Add(target.Id, host);
            host.ThrowOnUnhandledCommand = true;
            host.CommandHandler = (_, command, _) => ValueTask.FromResult<CommandResult?>(
                command.Script == "true" ? new CommandResult(0, "", "") : null);
            host.WithCommandResponses("readiness", new CommandResult(1, "", "starting"),
                new CommandResult(1, "", "warming"), new CommandResult(0, "ready", ""));
        }
        var selections = new ConcurrentQueue<string>();
        ITargetTransport? Select(TargetHost target, string id)
        {
            selections.Enqueue(target.Id);
            return target.Id == id ? transports[id] : null;
        }

        var builder = GantryHost.CreateBuilder([.. args, "--solution", _manifest, "--json"])
            .AddPipeline("custom-pipeline", inputs =>
                Build($"Write {inputs["label"]}", new InputSchema([new InputField("label", InputFieldType.String)])),
                project: "external")
            .AddPipeline("metricsService", () => Build("Write without inputs"))
            .AddPipeline("first-only", () => PipelineBuilder.Build("first-only", pipeline =>
                pipeline.Scope(new HostSelector("first"), scope => scope.ExecWrite(new ShellCommand("true")))))
            .AddPipeline("wait-ready", () => PipelineBuilder.Build("wait-ready", pipeline =>
                pipeline.WaitUntil(new ShellCommand("readiness"), result => result.ExitCode == 0,
                    TimeSpan.FromMilliseconds(2), TimeSpan.FromSeconds(5), name: "Ready")))
            .AddSecretProvider("custom", _ => throw new InvalidOperationException("This command must not construct providers."))
            .AddCyberArkSecretProvider();
        if (mode is TransportMode.StrictWithSelectors or TransportMode.StrictFirstOnly or TransportMode.StrictWithoutSelectors)
            builder.DisableDefaultSshTransport();
        if (mode is TransportMode.DefaultWithSelectors or TransportMode.DefaultFirstOnly or
            TransportMode.StrictWithSelectors or TransportMode.StrictFirstOnly)
            builder.AddTargetTransport(target => Select(target, "first"));
        if (mode is TransportMode.DefaultWithSelectors or TransportMode.StrictWithSelectors)
            builder.AddTargetTransport(target => Select(target, "second"))
                .AddTargetTransport(_ => throw new InvalidOperationException("A later selector must not run after a match."));
        var exit = await builder.RunAsync(console, json);
        if (args[0] is "check" or "list" or "show")
            Assert.Empty(selections);
        using var summary = JsonDocument.Parse(json.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1]);
        return (exit, summary.RootElement.Clone(), selections.Distinct().Order().ToArray(),
            hosts.Where(entry => entry.Value.Sessions.Count > 0).Select(entry => entry.Key).Order().ToArray());
    }

    private void ConfigureUnusableSshIdentity()
    {
        // The missing proxy pin stops SSH before it loads an identity or connects.
        var missingKey = JsonSerializer.Serialize(Path.Combine(_directory.FullName, "missing-ssh-identity"));
        File.AppendAllText(Path.Combine(_directory.FullName, "home", "env.yaml"), "\n" + $$"""
            defaultProxy: test-jump
            sshProxies:
              test-jump:
                kind: proxyJump
                host: jump.example.test
                identityKey: {{missingKey}}
            """);
    }

    private enum TransportMode
    {
        DefaultWithSelectors,
        DefaultWithoutSelectors,
        DefaultFirstOnly,
        StrictWithSelectors,
        StrictWithoutSelectors,
        StrictFirstOnly
    }

    private static Pipeline Build(string step, InputSchema? schema = null) =>
        PipelineBuilder.Build("test", pipeline =>
            pipeline.Scope(new AllTargets(), scope => scope.ExecWrite(new ShellCommand("true"), step)), schema);

    public void Dispose() => _directory.Delete(recursive: true);
}
