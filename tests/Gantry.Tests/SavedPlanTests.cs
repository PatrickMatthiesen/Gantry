using System.Linq.Expressions;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gantry.Cli;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine.Testing;
using Gantry.Host;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

public sealed class SavedPlanTests : IDisposable
{
    private const string RemotePath = "/test.conf";
    private const string Inventory = """
        targets:
          - {id: first, address: first.example.test, os: linux}
          - {id: idle, address: idle.example.test, os: linux}
        """;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("gantry-saved-plan-");
    private readonly InMemoryTargetTransport _transport = new();
    private readonly InMemoryTarget _first;

    private string Manifest => Path.Combine(_root.FullName, "gantry.solution.yaml");
    private string Artifact => Path.Combine(_root.FullName, "review.json");
    private string Overlay => Path.Combine(_root.FullName, "projects", "app", "config.yaml");
    private string Project => Path.Combine(_root.FullName, "Example.csproj");

    public SavedPlanTests()
    {
        File.WriteAllText(Manifest, "name: example\nenvironments: [dev.yaml, prod.yaml]\nprojects: [Example.csproj]\n");
        File.WriteAllText(Project, """<Project Sdk="Microsoft.NET.Sdk" />""");
        File.WriteAllText(Path.Combine(_root.FullName, "dev.yaml"), Inventory);
        File.WriteAllText(Path.Combine(_root.FullName, "prod.yaml"), Inventory);
        Directory.CreateDirectory(Path.GetDirectoryName(Overlay)!);
        File.WriteAllText(Overlay, "inputs: { value: inventory-private }");
        _first = _transport.AddHost(new TargetHost("first", "first.example.test", TargetOs.Linux));
        _transport.AddHost(new TargetHost("idle", "idle.example.test", TargetOs.Linux));
        _first.Files[RemotePath] = "original\n"u8.ToArray();
    }

    [Fact]
    public async Task MatchingArtifactAppliesAndKeepsJsonOutputMachineReadable()
    {
        var plan = await SaveAsync();

        Assert.True(plan.GetProperty("succeeded").GetBoolean());
        Assert.Equal("original\n"u8.ToArray(), _first.Files[RemotePath]);
        var text = File.ReadAllText(Artifact);
        Assert.DoesNotContain(_root.FullName, text);
        Assert.DoesNotContain("first.example.test", text);
        Assert.DoesNotContain("inventory-private", text);
        Assert.DoesNotContain("desired-private", text);
        Assert.DoesNotContain("original", text);
        using var artifact = JsonDocument.Parse(text);
        Assert.Equal(1, artifact.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(["first", "idle"], artifact.RootElement.GetProperty("targets").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal("first", Assert.Single(artifact.RootElement.GetProperty("steps").EnumerateArray()).GetProperty("target").GetString());

        var (exit, applied) = await ApplyAsync();

        Assert.Equal(0, exit);
        Assert.Equal("apply", applied.GetProperty("phase").GetString());
        Assert.True(applied.GetProperty("succeeded").GetBoolean());
        Assert.Equal("desired-private\n"u8.ToArray(), _first.Files[RemotePath]);
    }

    [Theory]
    [InlineData("desired-private\n")]
    [InlineData("new state\n")]
    public async Task FreshObservableDriftBlocksEvenWithYes(string current)
    {
        await SaveAsync();
        _first.Files[RemotePath] = Encoding.UTF8.GetBytes(current);
        var sessions = _first.Sessions.Count;

        AssertFailure(await ApplyAsync(), "PLAN_ARTIFACT_DRIFT");

        Assert.Equal(sessions + 1, _first.Sessions.Count);
        Assert.Equal(current, Encoding.UTF8.GetString(_first.Files[RemotePath]));
    }

    [Theory]
    [InlineData("environment")]
    [InlineData("pipeline")]
    [InlineData("filter")]
    [InlineData("address")]
    [InlineData("overlay")]
    [InlineData("project")]
    public async Task ContextDriftFailsBeforePreflight(string change)
    {
        await SaveAsync();
        var args = change switch
        {
            "environment" => ApplyArgs(environment: "prod"),
            "pipeline" => ApplyArgs(pipeline: "other"),
            "filter" => [.. ApplyArgs(), "--target", "*"],
            _ => ApplyArgs()
        };
        if (change == "address")
            File.WriteAllText(Path.Combine(_root.FullName, "dev.yaml"), Inventory.Replace("idle.example.test", "moved.example.test"));
        if (change == "overlay")
            File.WriteAllText(Overlay, "inputs: { value: other-private }");
        if (change == "project")
            File.AppendAllText(Project, "\n<!-- new project input -->");
        var sessions = _first.Sessions.Count;

        AssertFailure(await RunAsync(args), "PLAN_ARTIFACT_CONTEXT_MISMATCH");

        Assert.Equal(sessions, _first.Sessions.Count);
        Assert.Equal("original\n"u8.ToArray(), _first.Files[RemotePath]);
    }

    [Theory]
    [InlineData("invalid json", "PLAN_ARTIFACT_INVALID")]
    [InlineData("schema version", "PLAN_ARTIFACT_INVALID")]
    [InlineData("duplicates", "PLAN_ARTIFACT_INVALID")]
    [InlineData("commands", "PLAN_ARTIFACT_INVALID")]
    [InlineData("null steps", "PLAN_ARTIFACT_INVALID")]
    [InlineData("edited targets", "PLAN_ARTIFACT_DRIFT")]
    [InlineData("edited steps", "PLAN_ARTIFACT_DRIFT")]
    public async Task MalformedAndEditedArtifactsNeverWrite(string edit, string code)
    {
        await SaveAsync();
        var content = File.ReadAllText(Artifact);
        var node = JsonNode.Parse(content)!.AsObject();
        switch (edit)
        {
            case "schema version": node["schemaVersion"] = 2; break;
            case "commands": node["commands"] = new JsonArray("dangerous command"); break;
            case "null steps": node["steps"] = null; break;
            case "edited targets": node["targets"]!.AsArray().RemoveAt(1); break;
            case "edited steps": node["steps"]![0]!["disposition"] = "noChange"; break;
        }
        File.WriteAllText(Artifact, edit switch
        {
            "invalid json" => "garbage",
            "duplicates" => content.Replace("\"schemaVersion\": 1,", "\"schemaVersion\": 1, \"schemaVersion\": 1,"),
            _ => node.ToJsonString()
        });

        AssertFailure(await ApplyAsync(), code);

        Assert.Equal("original\n"u8.ToArray(), _first.Files[RemotePath]);
    }

    [Fact]
    public async Task ExplicitEnvironmentAndSeparateConfirmationAreRequired()
    {
        AssertFailure(await RunAsync(["plan", "configure", "--out", Artifact]), "PLAN_ARTIFACT_ENV_REQUIRED");
        AssertFailure(await RunAsync(["apply", "configure", "--approved-plan", Artifact, "--yes"]), "PLAN_ARTIFACT_ENV_REQUIRED");
        Assert.False(File.Exists(Artifact));
        await SaveAsync();
        var sessions = _first.Sessions.Count;

        AssertFailure(await RunAsync(["apply", "configure", "--approved-plan", Artifact, "--env", "dev"]),
            "APPLY_CONFIRMATION_REQUIRED");

        Assert.Equal(sessions, _first.Sessions.Count);
        Assert.Equal("original\n"u8.ToArray(), _first.Files[RemotePath]);
    }

    [Fact]
    public async Task DeferredAndSkipSecretsPlansCannotBeSaved()
    {
        AssertFailure(await RunAsync(["plan", "configure", "--out", Artifact, "--env", "dev", "--skip-secrets"]),
            "PLAN_ARTIFACT_SKIP_SECRETS");
        AssertFailure(await RunAsync(["plan", "deferred", "--out", Artifact, "--env", "dev"]),
            "PLAN_ARTIFACT_DEFERRED");

        Assert.False(File.Exists(Artifact));
        Assert.Equal("original\n"u8.ToArray(), _first.Files[RemotePath]);
    }

    [Fact]
    public async Task SavedPlanCommandsRejectInMemoryPipelineBeforePreflight()
    {
        Expression<Func<IReadOnlyDictionary<string, object?>, Pipeline>> expression = _ => Build();
        var inMemoryBuild = expression.Compile();

        AssertFailure(await RunAsync(["plan", "configure", "--out", Artifact, "--env", "dev"], build: inMemoryBuild),
            "PLAN_ARTIFACT_INPUTS_UNAVAILABLE");
        Assert.False(File.Exists(Artifact));
        Assert.Empty(_first.Sessions);

        await SaveAsync();
        var sessions = _first.Sessions.Count;

        AssertFailure(await RunAsync(ApplyArgs(), build: inMemoryBuild), "PLAN_ARTIFACT_INPUTS_UNAVAILABLE");
        Assert.Equal(sessions, _first.Sessions.Count);
        Assert.Equal("original\n"u8.ToArray(), _first.Files[RemotePath]);
    }

    [Fact]
    public async Task UnsupportedEngineCannotApplyAnArtifactWithYes()
    {
        await SaveAsync();

        AssertFailure(await RunAsync(ApplyArgs(), new UnsupportedEngine()), "PLAN_ARTIFACT_APPROVAL_UNSUPPORTED");

        Assert.Equal("original\n"u8.ToArray(), _first.Files[RemotePath]);
    }

    [Fact]
    public async Task FailedArtifactWriteLeavesNoTemporaryFile()
    {
        Directory.CreateDirectory(Artifact);

        AssertFailure(await RunAsync(["plan", "configure", "--out", Artifact, "--env", "dev"]), "PLAN_ARTIFACT_UNWRITABLE");

        Assert.True(Directory.Exists(Artifact));
        Assert.Empty(Directory.GetFiles(_root.FullName, ".gantry-plan-*.tmp"));
    }

    private async Task<JsonElement> SaveAsync()
    {
        var (exit, summary) = await RunAsync(["plan", "configure", "--out", Artifact, "--env", "dev"]);
        Assert.True(exit == 0, summary.GetRawText());
        return summary;
    }

    private string[] ApplyArgs(string environment = "dev", string pipeline = "configure") =>
        ["apply", pipeline, "--approved-plan", Artifact, "--env", environment, "--yes"];

    private Task<(int Exit, JsonElement Summary)> ApplyAsync() => RunAsync(ApplyArgs());

    private async Task<(int Exit, JsonElement Summary)> RunAsync(string[] args, IGantryServiceFactory? factory = null,
        Func<IReadOnlyDictionary<string, object?>, Pipeline>? build = null)
    {
        using var terminal = new StringWriter();
        using var output = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(terminal)
        });
        var exit = await GantryHost.CreateBuilder([.. args, "--solution", Manifest, "--json"])
            .DisableDefaultSshTransport()
            .AddTargetTransport(_ => _transport)
            .AddPipeline("configure", build ?? (_ => Build()), project: "app")
            .AddPipeline("other", Build, project: "app")
            .AddPipeline("deferred", () => PipelineBuilder.Build("deferred", pipeline =>
                pipeline.Scope(new HostSelector("first"), scope => scope.ExecWrite(new ShellCommand("never run")))))
            .RunAsync(console, output, serviceFactory: factory);
        Assert.DoesNotContain("Apply this plan?", terminal.ToString());
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEmpty(lines);
        JsonElement summary = default;
        foreach (var line in lines)
        {
            using var document = JsonDocument.Parse(line);
            summary = document.RootElement.Clone();
        }
        Assert.Equal("summary", summary.GetProperty("type").GetString());
        return (exit, summary);
    }

    private static Pipeline Build() => PipelineBuilder.Build("configure", pipeline =>
    {
        pipeline.Scope(new HostSelector("first"), scope =>
            scope.WriteFile(scope.Platform.Linux(RemotePath), "desired-private\n"u8.ToArray()));
        pipeline.Scope(new HostSelector("idle"), _ => { });
    });

    private static void AssertFailure((int Exit, JsonElement Summary) result, string code)
    {
        Assert.Equal(1, result.Exit);
        Assert.False(result.Summary.GetProperty("succeeded").GetBoolean());
        Assert.Contains(result.Summary.GetProperty("diagnostics").EnumerateArray(),
            diagnostic => diagnostic.GetProperty("code").GetString() == code);
    }

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class UnsupportedEngine : IGantryServiceFactory, IGantryEngine
    {
        public IGantryEngine Create(EnvironmentConfig environment, bool skipSecrets) => this;

        public Task<CheckResult> CheckAsync(EngineRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlanResult> PlanAsync(EngineRequest request, IProgress<ExecutionEvent>? events, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ApplyResult> ApplyAsync(EngineRequest request, IProgress<ExecutionEvent>? events, CancellationToken cancellationToken)
        {
            Assert.Fail("An engine without apply approval must never start apply.");
            return Task.FromResult(new ApplyResult([], []));
        }
    }
}
