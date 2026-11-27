using System.Text.Json;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Secrets;
using Xunit;

namespace Gantry.Tests;

public sealed class EngineV02Tests
{
    [Fact]
    public void FolderEnvironmentMergesInputsAndTargetsInLayerOrder()
    {
        using var files = new ConfigurationFiles();
        var solutionFile = files.Write(SolutionLoader.DefaultFileName, """
            name: test
            defaultEnvironment: home
            defaults:
              tier: solution
              defaultOnly: true
              shared: solution
            """);
        var environmentFile = files.Write("environments/home/env.yaml", """
            protected: true
            inputs:
              tier: environment
              shared: environment
            targets:
              - id: panel
                address: panel.example.com
                os: linux
                groups: [inventory]
                variables:
                  tier: inventory
                  inlineOnly: true
            """);
        var metricsFile = files.Write("environments/home/metrics/config.yaml", """
            inputs:
              tier: project
            targets:
              - id: panel
                groups: [metrics]
                variables:
                  tier: metrics
                  merged: metrics
            """);
        var hostFile = files.Write("environments/home/metrics/panel.yaml", """
            variables:
              tier: direct-host
            """);
        var nestedHostFile = files.Write("environments/home/metrics/hosts/panel.yaml", """
            groups: [database]
            variables:
              tier: nested-host
            """);
        var webFile = files.Write("environments/home/web/config.yaml", """
            targets:
              - id: panel
                address: panel.example.com
                os: linux
                groups: [web, inventory]
                variables:
                  tier: later-project
                  merged: web
              - id: other
                address: other.example.com
                os: linux
            """);

        var solution = new SolutionLoader().Load(files.Root);
        var environment = Assert.Single(solution.Environments);
        Assert.Equal("home", solution.DefaultEnvironment);
        Assert.Equal("home", environment.Name);
        Assert.True(environment.Protected);
        Assert.Equal(environmentFile, environment.SourceFile);
        Assert.Equal("solution", solution.Defaults["tier"]);
        Assert.Equal("project", environment.Inputs["tier"]);
        Assert.Equal(new ConfigOrigin(ConfigLayer.Project, metricsFile, 2), environment.InputOrigins["tier"]);
        Assert.Equal("environment", environment.Inputs["shared"]);
        Assert.Equal(new ConfigOrigin(ConfigLayer.Environment, environmentFile, 4), environment.InputOrigins["shared"]);
        Assert.Equal(true, environment.Inputs["defaultOnly"]);
        Assert.Equal(new ConfigOrigin(ConfigLayer.SolutionDefaults, solutionFile, 5), environment.InputOrigins["defaultOnly"]);

        var panel = Assert.Single(environment.Targets, target => target.Id == "panel");
        Assert.Equal(new[] { "inventory", "metrics", "web", "database" }, panel.Groups);
        Assert.Equal("nested-host", panel.Variables["tier"]);
        Assert.Equal(new ConfigOrigin(ConfigLayer.Target, nestedHostFile, 3), panel.VariableOrigins["tier"]);
        Assert.Equal("web", panel.Variables["merged"]);
        Assert.Equal(new ConfigOrigin(ConfigLayer.Project, webFile, 8), panel.VariableOrigins["merged"]);
        Assert.Equal(true, panel.Variables["inlineOnly"]);
        Assert.Equal(new ConfigOrigin(ConfigLayer.Target, environmentFile, 12), panel.VariableOrigins["inlineOnly"]);
        Assert.Empty(Assert.Single(environment.Targets, target => target.Id == "other").Variables);

        File.Delete(nestedHostFile);
        var directOverride = Assert.Single(new SolutionLoader().LoadEnvironment(Path.GetDirectoryName(environmentFile)!)
            .Targets, target => target.Id == "panel");
        Assert.Equal("direct-host", directOverride.Variables["tier"]);
        Assert.Equal(new ConfigOrigin(ConfigLayer.Target, hostFile, 2), directOverride.VariableOrigins["tier"]);
    }

    [Theory]
    [InlineData("address", "wrong.example.com")]
    [InlineData("os", "windows")]
    public void ConflictingTargetDetailsIdentifyTheLaterProject(string field, string value)
    {
        using var files = new ConfigurationFiles();
        files.Write(SolutionLoader.DefaultFileName, "name: test");
        files.Write("environments/home/env.yaml", "name: home");
        files.Write("environments/home/a/config.yaml", """
            targets:
              - id: panel
                address: panel.example.com
                os: linux
            """);
        var conflicting = files.Write("environments/home/b/config.yaml", $"""
            targets:
              - id: panel
                {field}: {value}
            """);

        var error = Assert.Throws<SolutionLoadException>(() => new SolutionLoader().Load(files.Root));

        Assert.Equal("YAML_INVALID", error.Diagnostic.Code);
        Assert.Equal(conflicting, error.Diagnostic.FilePath);
        Assert.Equal(3, error.Diagnostic.Line);
        Assert.Contains($"conflicting {field}", error.Diagnostic.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("panel", error.Diagnostic.Message);
    }

    [Fact]
    public async Task RootEnvironmentValidatesCustomSchemasAtTheWinningSources()
    {
        using var files = new ConfigurationFiles();
        files.Write(SolutionLoader.DefaultFileName, """
            name: test
            environmentSchema:
              fields:
                - { name: dnsDomain, type: string, required: true, nonEmpty: true }
                - { name: uri, type: string, format: uri }
            targetSchemas:
              - group: ""
                fields:
                  - { name: ip, type: string, required: true, format: ip }
                  - { name: fqdn, type: string, required: true, format: fqdn }
              - group: metrics
                fields:
                  - { name: region, type: string, required: true, pattern: '^eu-[0-9]+$' }
            """);
        var root = files.Write("env.yaml", """
            name: root
            inputs:
              uri: https://example.com
            targets:
              - id: panel
                address: panel.example.com
                os: linux
                groups: [metrics]
                variables: { ip: 192.0.2.1, fqdn: panel.example.com }
              - id: worker
                address: worker.example.com
                os: linux
                variables: { fqdn: worker.example.com }
            """);
        var project = files.Write("metrics/config.yaml", """
            inputs:
              uri: relative/path
            """);
        var host = files.Write("metrics/hosts/panel.yaml", """
            variables:
              fqdn: localhost
              region: us-1
            """);

        var solution = new SolutionLoader().Load(files.Root);
        var environment = Assert.Single(solution.Environments);
        Assert.True(solution.EnvironmentSchema!.AllowUnknownKeys);
        var result = await Engine().CheckAsync(new EngineRequest(EmptyPipeline, environment));
        Assert.False(result.Succeeded);
        AssertDiagnostic("INPUT_REQUIRED", "dnsDomain", root, 3);
        AssertDiagnostic("INPUT_FORMAT", "uri", project, 2);
        AssertDiagnostic("INPUT_FORMAT", "Target 'panel': Input 'fqdn'", host, 2);
        AssertDiagnostic("INPUT_FORMAT", "Target 'panel': Input 'region'", host, 3);
        AssertDiagnostic("INPUT_REQUIRED", "Target 'worker': Input 'ip'", root, 10);
        Assert.Equal(5, result.Diagnostics.Count);

        var filtered = await Engine().CheckAsync(new EngineRequest(EmptyPipeline, environment) { TargetFilter = "panel" });
        Assert.Equal(4, filtered.Diagnostics.Count);
        Assert.DoesNotContain(filtered.Diagnostics, diagnostic => diagnostic.Message.Contains("worker", StringComparison.Ordinal));

        void AssertDiagnostic(string code, string message, string file, int line) =>
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == code &&
                diagnostic.Message.Contains(message, StringComparison.Ordinal) && diagnostic.FilePath == file &&
                diagnostic.Line == line);
    }

    [Fact]
    public async Task StrictSchemasKeepUnknownKeyChecksAndAllowDeclaredSharedInputsInPipelineSchema()
    {
        using var files = new ConfigurationFiles();
        files.Write(SolutionLoader.DefaultFileName, """
            name: test
            environmentSchema:
              fields:
                - { name: shared, type: string }
            targetSchemas:
              - allowUnknownKeys: false
                fields:
                  - { name: ip, type: string }
            """);
        var root = files.Write("env.yaml", """
            inputs:
              shared: shared-value
              pipeline: pipeline-value
              unknown: unknown-value
            targets:
              - id: panel
                address: panel.example.com
                os: linux
                variables:
                  typo: example
            """);
        var environment = Assert.Single(new SolutionLoader().Load(files.Root).Environments);
        var schema = new InputSchema([new("pipeline", InputFieldType.String, Required: true)]);
        var preflight = PipelineChecker.ValidateInputs(environment, schema);
        Assert.Equal(4, Assert.Single(preflight.Diagnostics).Line);
        var result = await Engine().CheckAsync(new EngineRequest(EmptyPipeline with { Inputs = schema }, environment));

        Assert.Collection(result.Diagnostics,
            input => Assert.Equal(("INPUT_UNKNOWN", root, 4), (input.Code, input.FilePath, input.Line!.Value)),
            target => Assert.Equal(("INPUT_UNKNOWN", root, 10), (target.Code, target.FilePath, target.Line!.Value)));
    }

    [Fact]
    public async Task FlatEnvironmentKeepsLegacyValuesAndRedactsSecretProvenance()
    {
        using var files = new ConfigurationFiles();
        files.Write(SolutionLoader.DefaultFileName, """
            name: test
            projects: [Test.csproj]
            environments: [environments/lab.yaml]
            """);
        var path = files.Write("environments/lab.yaml", """
            inputs:
              replicas: 2
              token: { provider: vault, key: private-input }
            secretProviders:
              - { id: vault, kind: file }
            targets:
              - id: node
                address: localhost
                os: windows
                port: 2222
                user: user
                elevate: true
                variables:
                  settings:
                    password: !secret { provider: vault, key: private-target }
            """);

        var solution = new SolutionLoader().Load(files.Root);
        Assert.Equal("Test.csproj", Assert.Single(solution.PipelineProjects));
        var environment = Assert.Single(solution.Environments);
        Assert.Equal("lab", environment.Name);
        Assert.False(environment.Protected);
        Assert.Equal(2L, environment.Inputs["replicas"]);
        var target = Assert.Single(environment.Targets);
        Assert.Equal(("localhost", TargetOs.Windows, 2222, "user", true),
            (target.Address, target.Os, target.Port, target.User, target.Elevate));

        var result = await Engine().CheckAsync(new EngineRequest(EmptyPipeline, environment));
        Assert.True(result.Succeeded);
        Assert.Contains(new ResolvedValueInfo("token", "input", "[redacted]",
            new ConfigOrigin(ConfigLayer.Environment, path, 3)), result.Provenance);
        Assert.Contains(new ResolvedValueInfo("settings", "target:node", """{"password":"[redacted]"}""",
            new ConfigOrigin(ConfigLayer.Target, path, 14)), result.Provenance);
        var json = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("private-input", json);
        Assert.DoesNotContain("private-target", json);
        Assert.DoesNotContain("vault", json);
    }

    [Fact]
    public async Task GlobFiltersValidationConnectionsPlanAndMutations()
    {
        var transport = new InMemoryTargetTransport();
        var selected = transport.AddHost(Target("wings01", "first.lab.example.com", TargetOs.Linux, ["wings"]));
        var excluded = transport.AddHost(Target("wings02", "second.other.example.com", TargetOs.Windows, ["wings"]));
        var outsideScope = transport.AddHost(Target("panel01", "panel.lab.example.com", TargetOs.Windows, ["panel"]));
        var environment = new EnvironmentConfig("home") { Targets = [selected.Target, excluded.Target, outsideScope.Target] };
        var pipeline = PipelineBuilder.Build("configure", graph =>
        {
            graph.Scope(new GroupSelector("wings"),
                scope => scope.WriteFile(scope.Platform.Linux("/config"), "updated"u8.ToArray()));
            graph.Scope(new HostSelector("wings02"), scope => scope.Assert(false));
        });
        var engine = Engine(transport);
        var request = new EngineRequest(pipeline, environment) { TargetFilter = "*.LAB.example.com" };

        var check = await engine.CheckAsync(request);
        Assert.True(check.Succeeded);
        Assert.Equal(new[] { "target:wings01", "target:panel01" }, check.Provenance.Select(value => value.Scope));
        Assert.All(new[] { selected, excluded, outsideScope }, host => Assert.Empty(host.Sessions));

        var plan = await engine.PlanAsync(request);
        Assert.True(plan.Succeeded);
        Assert.Equal("wings01", Assert.Single(plan.Steps).TargetId);
        Assert.Empty(selected.Files);
        var apply = await engine.ApplyAsync(request with { TargetFilter = "WINGS?1" });
        Assert.True(apply.Succeeded);
        Assert.Equal("wings01", Assert.Single(apply.Steps).TargetId);
        Assert.Equal("updated"u8.ToArray(), selected.Files["/config"]);
        Assert.All(new[] { excluded, outsideScope }, host =>
        {
            Assert.Empty(host.Sessions);
            Assert.Empty(host.Files);
        });

        var missed = request with { TargetFilter = "missing*" };
        var sessions = selected.Sessions.Count;
        Assert.Equal("TARGET_FILTER_EMPTY", Assert.Single((await engine.CheckAsync(missed)).Diagnostics).Code);
        Assert.Equal("TARGET_FILTER_EMPTY", Assert.Single((await engine.PlanAsync(missed)).Diagnostics).Code);
        Assert.Equal("TARGET_FILTER_EMPTY", Assert.Single((await engine.ApplyAsync(missed)).Diagnostics).Code);
        Assert.Equal(sessions, selected.Sessions.Count);

        static TargetHost Target(string id, string address, TargetOs os, string[] groups) => new(id, address, os)
        {
            Groups = groups,
            Variables = new Dictionary<string, object?> { ["fqdn"] = address }
        };
    }

    private static Pipeline EmptyPipeline { get; } = new("check", []);

    private static GantryEngine Engine(InMemoryTargetTransport? transport = null) =>
        new(transport ?? new InMemoryTargetTransport(), new CompositeSecretResolver([]));

    private sealed class ConfigurationFiles : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("gantry-v02-").FullName;

        public string Write(string name, string text)
        {
            var path = Path.Combine(Root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
