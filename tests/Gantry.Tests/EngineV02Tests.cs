using System.Text;
using System.Text.Json;
using Gantry.Cli.Pipelines;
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
    public void RequiredProtocolsAreNormalizedAndFollowTargetOverlayPrecedence()
    {
        using var files = new ConfigurationFiles();
        files.Write(SolutionLoader.DefaultFileName, "name: test");
        files.Write("environments/home.yaml", """
            targets:
              - { id: inherit, address: a.example.com, os: linux, requiredProtocols: [SSH, WinRM, Corp.Shell_V2] }
              - { id: replace, address: b.example.com, os: linux, requiredProtocols: [ssh] }
              - { id: clear, address: c.example.com, os: linux, requiredProtocols: [ssh] }
              - { id: omitted, address: d.example.com, os: linux }
            """);
        files.Write("projects/app/config.yaml", """
            targets:
              - { id: inherit, user: app }
              - { id: replace, requiredProtocols: [WinRM] }
              - { id: clear, requiredProtocols: [Corp-Shell] }
            """);
        files.Write("projects/app/envs/home.yaml", """
            targets:
              - { id: replace, user: deploy }
              - { id: clear, requiredProtocols: [] }
            """);

        var environment = Assert.Single(new SolutionLoader().Load(files.Root).Environments);
        var targets = environment.Targets.ToDictionary(target => target.Id);
        Assert.Equal(["ssh", "winrm", "corp.shell_v2"], targets["inherit"].RequiredProtocols);
        Assert.Equal(["ssh"], targets["replace"].RequiredProtocols);
        Assert.Equal(["ssh"], targets["clear"].RequiredProtocols);
        Assert.Empty(targets["omitted"].RequiredProtocols);

        var project = environment.ProjectConfigs["app"].Targets.ToDictionary(target => target.Id);
        Assert.Equal(["ssh", "winrm", "corp.shell_v2"], project["inherit"].RequiredProtocols);
        Assert.Equal(["winrm"], project["replace"].RequiredProtocols);
        Assert.Empty(project["clear"].RequiredProtocols);
        Assert.Empty(project["omitted"].RequiredProtocols);
    }

    [Fact]
    public void LegacyHostFileAcceptsRequiredProtocolsAsATargetField()
    {
        using var files = new ConfigurationFiles();
        files.Write("env.yaml", """
            targets:
              - { id: node, address: node.example.com, os: linux, requiredProtocols: [ssh] }
            """);
        files.Write("app/hosts/node.yaml", "requiredProtocols: [CUSTOM-SSH]");

        var environment = new SolutionLoader().LoadEnvironment(files.Root);
        var host = Assert.Single(environment.ProjectConfigs["app"].Targets);
        Assert.Equal(["custom-ssh"], host.RequiredProtocols);
    }

    [Theory]
    [InlineData("ssh", "YAML sequence")]
    [InlineData("null", "YAML sequence")]
    [InlineData("[ssh, ssh]", "Duplicate protocol 'ssh'")]
    [InlineData("[ssh, SSH]", "Duplicate protocol 'ssh'")]
    [InlineData("[true]", "ASCII letter")]
    [InlineData("[123]", "ASCII letter")]
    [InlineData("['']", "ASCII letter")]
    [InlineData("[' ssh']", "ASCII letter")]
    [InlineData("[\"ssh\\n\"]", "ASCII letter")]
    [InlineData("[ssh/tcp]", "ASCII letter")]
    [InlineData("[äther]", "ASCII letter")]
    [InlineData("[{ ssh: true }]", "ASCII letter")]
    public void RejectsMalformedOrRepeatedRequiredProtocols(string yaml, string message)
    {
        using var files = new ConfigurationFiles();
        var file = files.Write("home.yaml", $"""
            targets:
              - id: node
                address: node.example.com
                os: linux
                requiredProtocols: {yaml}
            """);

        var error = Assert.Throws<SolutionLoadException>(() => new SolutionLoader().LoadEnvironment(file));
        Assert.Equal(("YAML_INVALID", file, 5), (error.Diagnostic.Code, error.Diagnostic.FilePath, error.Diagnostic.Line));
        Assert.Contains("requiredProtocols", error.Diagnostic.Message);
        Assert.Contains(message, error.Diagnostic.Message);
    }

    [Fact]
    public void FolderEnvironmentMergesEachProjectWithTheSharedLayers()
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
            inputs:
              tier: web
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
        Assert.Equal("environment", environment.Inputs["tier"]);
        Assert.Equal("inventory", Assert.Single(environment.Targets).Variables["tier"]);
        var metrics = environment.ProjectConfigs["metrics"];
        var web = environment.ProjectConfigs["web"];
        Assert.Equal("project", metrics.Inputs["tier"]);
        Assert.Equal(new ConfigOrigin(ConfigLayer.Project, metricsFile, 2), metrics.InputOrigins["tier"]);
        Assert.Equal("web", web.Inputs["tier"]);
        Assert.Equal("environment", environment.Inputs["shared"]);
        Assert.Equal(new ConfigOrigin(ConfigLayer.Environment, environmentFile, 4), environment.InputOrigins["shared"]);
        Assert.Equal(true, environment.Inputs["defaultOnly"]);
        Assert.Equal(new ConfigOrigin(ConfigLayer.SolutionDefaults, solutionFile, 5), environment.InputOrigins["defaultOnly"]);

        var panel = Assert.Single(metrics.Targets);
        Assert.Equal(new[] { "inventory", "metrics", "database" }, panel.Groups);
        Assert.Equal("nested-host", panel.Variables["tier"]);
        Assert.Equal(new ConfigOrigin(ConfigLayer.Target, nestedHostFile, 3), panel.VariableOrigins["tier"]);
        Assert.Equal("metrics", panel.Variables["merged"]);
        Assert.Equal(new ConfigOrigin(ConfigLayer.Project, metricsFile, 8), panel.VariableOrigins["merged"]);
        Assert.Equal(true, panel.Variables["inlineOnly"]);
        Assert.Equal(new ConfigOrigin(ConfigLayer.Target, environmentFile, 12), panel.VariableOrigins["inlineOnly"]);
        var webPanel = Assert.Single(web.Targets, target => target.Id == "panel");
        Assert.Equal(new[] { "inventory", "web" }, webPanel.Groups);
        Assert.Equal("web", webPanel.Variables["merged"]);
        Assert.Equal(new ConfigOrigin(ConfigLayer.Project, webFile, 10), webPanel.VariableOrigins["merged"]);
        Assert.Empty(Assert.Single(web.Targets, target => target.Id == "other").Variables);

        File.Delete(nestedHostFile);
        var directOverride = Assert.Single(new SolutionLoader().LoadEnvironment(Path.GetDirectoryName(environmentFile)!)
            .ProjectConfigs["metrics"].Targets, target => target.Id == "panel");
        Assert.Equal("direct-host", directOverride.Variables["tier"]);
        Assert.Equal(new ConfigOrigin(ConfigLayer.Target, hostFile, 2), directOverride.VariableOrigins["tier"]);
    }

    [Theory]
    [InlineData("address", "wrong.example.com")]
    [InlineData("os", "windows")]
    public void ProjectTargetCannotChangeTheSharedTargetAddressOrOs(string field, string value)
    {
        using var files = new ConfigurationFiles();
        files.Write(SolutionLoader.DefaultFileName, "name: test");
        files.Write("environments/home/env.yaml", """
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

    [Theory]
    [InlineData("metrics", true)]
    [InlineData("metrics/hosts", true)]
    [InlineData("metrics/config.yaml", false)]
    [InlineData("metrics/hosts/panel.yaml", false)]
    [InlineData("env.yaml", false)]
    public void EnvironmentRejectsSymlinksThatResolveOutsideItsRoot(string relative, bool directoryLink)
    {
        using var files = new ConfigurationFiles();
        using var outside = new ConfigurationFiles();
        var environment = files.Write("home/env.yaml", "name: home");
        var link = Path.GetFullPath(Path.Combine(files.Root, "home", relative));
        var payload = outside.Write("config.yaml", "inputs: {outside: true}");
        if (relative == "env.yaml")
            File.Delete(environment);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        if (directoryLink)
            Directory.CreateSymbolicLink(link, outside.Root);
        else
            File.CreateSymbolicLink(link, payload);

        var error = Assert.Throws<SolutionLoadException>(() => new SolutionLoader().LoadEnvironment(Path.Combine(files.Root, "home")));

        Assert.Equal("ENVIRONMENT_PATH_ESCAPE", error.Diagnostic.Code);
        Assert.Equal(link, error.Diagnostic.FilePath);
        Assert.Contains("outside the environment root", error.Diagnostic.Message);
    }

    [Theory]
    [InlineData("projects")]
    [InlineData("projects/example")]
    [InlineData("projects/example/envs")]
    public void ProjectsFirstRejectsSymlinksThatResolveOutsideTheSolution(string relative)
    {
        using var files = new ConfigurationFiles();
        using var outside = new ConfigurationFiles();
        var manifest = files.Write("gantry.solution.yaml", "name: example");
        files.Write("environments/dev.yaml", "inputs: {local: true}");
        var link = Path.GetFullPath(Path.Combine(files.Root, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Directory.CreateSymbolicLink(link, outside.Root);

        var error = Assert.Throws<SolutionLoadException>(() => new SolutionLoader().Load(manifest));

        Assert.Equal("ENVIRONMENT_PATH_ESCAPE", error.Diagnostic.Code);
        Assert.StartsWith(link, error.Diagnostic.FilePath, StringComparison.Ordinal);
    }

    [Fact]
    public void EnvironmentResolvesRelativeSymlinkTargetsThroughLinkedDirectories()
    {
        using var files = new ConfigurationFiles();
        using var outside = new ConfigurationFiles();
        files.Write("home/env.yaml", "name: home");
        files.Write("home/.config.yaml", "inputs: {local: true}");
        outside.Write(".config.yaml", "inputs: {outside: true}");
        outside.Write("nested/file", "");
        var project = Directory.CreateDirectory(Path.Combine(files.Root, "home", "metrics")).FullName;
        var config = Path.Combine(project, "config.yaml");
        File.CreateSymbolicLink(config, Path.Combine("..", ".config.yaml"));
        var loader = new SolutionLoader();
        var home = Path.Combine(files.Root, "home");
        Assert.Equal(true, loader.LoadEnvironment(home).ProjectConfigs["metrics"].Inputs["local"]);

        File.Delete(config);
        Directory.CreateSymbolicLink(Path.Combine(project, "alias"), Path.Combine(outside.Root, "nested"));
        File.CreateSymbolicLink(config, Path.Combine("alias", "..", ".config.yaml"));
        var error = Assert.Throws<SolutionLoadException>(() => loader.LoadEnvironment(home));
        Assert.Equal("ENVIRONMENT_PATH_ESCAPE", error.Diagnostic.Code);
        Assert.Equal(config, error.Diagnostic.FilePath);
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
        var environment = Assert.Single(solution.Environments).ProjectConfigs["metrics"];
        Assert.True(environment.EnvironmentSchema!.AllowUnknownKeys);
        var result = await Engine().CheckAsync(new EngineRequest(EmptyPipeline, environment));
        Assert.False(result.Succeeded);
        AssertDiagnostic("INPUT_REQUIRED", "dnsDomain", root, 3);
        AssertDiagnostic("INPUT_FORMAT", "uri", project, 2);
        AssertDiagnostic("INPUT_FORMAT", "Target 'panel': Input 'fqdn'", host, 2);
        AssertDiagnostic("INPUT_FORMAT", "Target 'panel': Input 'region'", host, 3);
        AssertDiagnostic("INPUT_REQUIRED", "Target 'worker': Input 'ip'", root, 10);
        Assert.Equal(5, result.Diagnostics.Count);

        var copy = environment with { Name = "copied" };
        var copied = await Engine().CheckAsync(new EngineRequest(EmptyPipeline, copy));
        Assert.Equal(result.Diagnostics.Select(diagnostic => (diagnostic.Code, diagnostic.Message)),
            copied.Diagnostics.Select(diagnostic => (diagnostic.Code, diagnostic.Message)));

        var filtered = await Engine().CheckAsync(new EngineRequest(EmptyPipeline, environment) { TargetFilter = "panel" });
        Assert.Equal(5, filtered.Diagnostics.Count);
        Assert.Contains(filtered.Diagnostics, diagnostic => diagnostic.Code == "TARGET_FILTER_NO_PIPELINE_MATCH");
        Assert.DoesNotContain(filtered.Diagnostics, diagnostic => diagnostic.Message.Contains("worker", StringComparison.Ordinal));

        void AssertDiagnostic(string code, string message, string file, int line) =>
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == code &&
                diagnostic.Message.Contains(message, StringComparison.Ordinal) && diagnostic.FilePath == file &&
                diagnostic.Line == line);
    }

    [Fact]
    public async Task ProjectTargetSchemasMergeWithSolutionRulesAndStayWithinTheProject()
    {
        using var files = new ConfigurationFiles();
        files.Write(SolutionLoader.DefaultFileName, """
            name: test
            targetSchemas:
              - fields:
                  - { name: fqdn, type: string, required: true, format: fqdn }
            """);
        var inventory = files.Write("environments/home.yaml", """
            targets:
              - id: first
                address: first.example.com
                os: linux
                groups: [nodes]
                variables: { fqdn: first.example.com }
              - id: second
                address: second.example.com
                os: linux
                groups: [nodes]
                variables: { fqdn: second.example.com }
            """);
        files.Write("projects/a/config.yaml", """
            targetSchemas:
              - group: nodes
                fields:
                  - { name: ip, type: string, required: true, format: ip }
            """);
        files.Write("projects/b/config.yaml", "inputs: {}");
        var overlay = files.Write("projects/a/envs/home.yaml", """
            targets:
              - id: first
                variables:
                  ip: invalid
            """);

        EnvironmentConfig Load() => Assert.Single(new SolutionLoader().Load(files.Root).Environments);
        var shared = Load();
        Assert.Single(shared.TargetSchemas);
        Assert.Equal(2, shared.ProjectConfigs["a"].TargetSchemas.Count);
        Assert.Single(shared.ProjectConfigs["b"].TargetSchemas);

        Task<CheckResult> Check(EnvironmentConfig environment) =>
            Engine().CheckAsync(new EngineRequest(EmptyPipeline, environment));

        var invalid = await Check(shared.ProjectConfigs["a"]);
        Assert.Collection(invalid.Diagnostics,
            format =>
            {
                Assert.Equal(("INPUT_FORMAT", overlay, 4), (format.Code, format.FilePath, format.Line!.Value));
                Assert.Contains("Target 'first': Input 'ip'", format.Message);
            },
            missing =>
            {
                Assert.Equal(("INPUT_REQUIRED", inventory, 7), (missing.Code, missing.FilePath, missing.Line!.Value));
                Assert.Contains("Target 'second': Input 'ip'", missing.Message);
            });
        Assert.True((await Check(shared.ProjectConfigs["b"])).Succeeded);

        files.Write("projects/a/envs/home.yaml", """
            targets:
              - id: first
                variables: { ip: 192.0.2.1 }
              - id: second
                variables: { ip: 192.0.2.2 }
            """);
        Assert.True((await Check(Load().ProjectConfigs["a"])).Succeeded);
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

    [Theory]
    [InlineData("", false)]
    [InlineData("defaultElevate: false", false)]
    [InlineData("defaultElevate: true", true)]
    public void TargetElevationInheritsTheEnvironmentDefaultUnlessOverridden(string defaultSetting, bool expectedDefault)
    {
        using var files = new ConfigurationFiles();
        files.Write(SolutionLoader.DefaultFileName, """
            name: test
            environments: [environments/dev.yaml]
            projects: [example]
            """);
        files.Write("environments/dev.yaml", $$"""
            {{defaultSetting}}
            targets:
              - { id: inherited, address: 192.0.2.1, os: linux }
              - { id: elevate, address: 192.0.2.2, os: linux }
              - { id: unprivileged, address: 192.0.2.3, os: linux }
            """);
        files.Write("projects/example/envs/dev.yaml", """
            targets:
              - { id: inherited, groups: [example] }
              - { id: elevate, elevate: true }
              - { id: unprivileged, elevate: false }
              - { id: project-only, address: 192.0.2.4, os: linux }
            """);

        var environment = Assert.Single(new SolutionLoader().Load(files.Root).Environments);
        Assert.All(environment.Targets, target => Assert.Equal(expectedDefault, target.Elevate));
        var targets = environment.ProjectConfigs["example"].Targets.ToDictionary(target => target.Id);
        Assert.Equal(expectedDefault, targets["inherited"].Elevate);
        Assert.Equal(expectedDefault, targets["project-only"].Elevate);
        Assert.True(targets["elevate"].Elevate);
        Assert.False(targets["unprivileged"].Elevate);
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

        var outside = request with { TargetFilter = "panel01" };
        var diagnostic = Assert.Single((await engine.CheckAsync(outside)).Diagnostics);
        Assert.Equal("TARGET_FILTER_NO_PIPELINE_MATCH", diagnostic.Code);
        Assert.Contains("panel01", diagnostic.Message);
        Assert.Contains("configure", diagnostic.Message);
        Assert.Equal(diagnostic.Code, Assert.Single((await engine.PlanAsync(outside)).Diagnostics).Code);
        Assert.Equal(diagnostic.Code, Assert.Single((await engine.ApplyAsync(outside)).Diagnostics).Code);
        Assert.Empty(outsideScope.Sessions);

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

    [Fact]
    public async Task TargetOperandsResolvePerHostInPlanAndApply()
    {
        var transport = new InMemoryTargetTransport();
        var first = AddHost("first", "192.0.2.1");
        var second = AddHost("second", "192.0.2.2");
        var environment = new EnvironmentConfig("home") { Targets = [first.Target, second.Target] };
        var pipeline = PipelineBuilder.Build("configure", graph => graph.Scope(new GroupSelector("nodes"), scope =>
        {
            var ip = scope.TargetVar<string>("ip");
            var fqdn = scope.TargetVar<string>("fqdn");
            var path = scope.Compute(scope.Target(), target => $"/config-{target.Id}");
            var content = scope.Compute<string, string, ReadOnlyMemory<byte>>(ip, fqdn,
                (address, hostname) => Encoding.UTF8.GetBytes($"{address} {hostname}"));
            var command = scope.Compute(fqdn, hostname => new ShellCommand($"echo {hostname}"));
            var probe = scope.ReadExec(command);
            scope.Assert(scope.Compute(probe, fqdn, (result, hostname) => result.StandardOutput == $"echo {hostname}"));
            scope.WriteFile(path, content, name: "Write host configuration");
        }));
        var request = new EngineRequest(pipeline, environment);
        var engine = Engine(transport);
        first.Files["/config-first"] = "192.0.2.1 first.example.com"u8.ToArray();
        second.Files["/config-second"] = "outdated"u8.ToArray();

        var plan = await engine.PlanAsync(request);
        Assert.True(plan.Succeeded);
        var writes = plan.Steps.Where(step => step.Path[^1] == "Write host configuration")
            .ToDictionary(step => step.TargetId, step => step.Disposition);
        Assert.Equal(PlanDisposition.NoChange, writes["first"]);
        Assert.Equal(PlanDisposition.Change, writes["second"]);
        Assert.Equal("outdated"u8.ToArray(), second.Files["/config-second"]);

        var apply = await engine.ApplyAsync(request);
        Assert.True(apply.Succeeded);
        Assert.Equal("192.0.2.1 first.example.com"u8.ToArray(), first.Files["/config-first"]);
        Assert.Equal("192.0.2.2 second.example.com"u8.ToArray(), second.Files["/config-second"]);
        Assert.Single(first.Files);
        Assert.Single(second.Files);

        InMemoryTarget AddHost(string id, string ip)
        {
            var fqdn = $"{id}.example.com";
            var host = transport.AddHost(new TargetHost(id, fqdn, TargetOs.Linux)
            {
                Groups = ["nodes"],
                Variables = new Dictionary<string, object?> { ["ip"] = ip, ["fqdn"] = fqdn }
            });
            host.CommandHandler = (_, command, _) => ValueTask.FromResult<CommandResult?>(new(0, command.Script, ""));
            return host;
        }
    }

    [Fact]
    public async Task CheckReportsMissingAndMistypedTargetVariablesAtTheirInventoryLocations()
    {
        using var files = new ConfigurationFiles();
        files.Write(SolutionLoader.DefaultFileName, """
            name: test
            environments: [environments/lab.yaml]
            """);
        var path = files.Write("environments/lab.yaml", """
            targets:
              - id: missing
                address: missing.example.com
                os: linux
                groups: [nodes]
              - id: mistyped
                address: mistyped.example.com
                os: linux
                groups: [nodes]
                variables:
                  ip: 42
              - id: outside
                address: outside.example.com
                os: linux
            """);
        var environment = Assert.Single(new SolutionLoader().Load(files.Root).Environments);
        var pipeline = PipelineBuilder.Build("configure", graph => graph.Scope(new GroupSelector("nodes"), scope =>
            scope.Compute(scope.TargetVar<string>("ip"), ip => ip, name: "Render address")));

        var result = await Engine().CheckAsync(new EngineRequest(pipeline, environment));
        Assert.False(result.Succeeded);
        Assert.Collection(result.Diagnostics,
            missing =>
            {
                Assert.Equal(("TARGET_VAR_REQUIRED", path, 2), (missing.Code, missing.FilePath, missing.Line!.Value));
                Assert.Contains("variable 'ip' on target 'missing'", missing.Message);
            },
            mistyped =>
            {
                Assert.Equal(("TARGET_VAR_TYPE", path, 11), (mistyped.Code, mistyped.FilePath, mistyped.Line!.Value));
                Assert.Contains("variable 'ip' on target 'mistyped' to be String, but it is Int64", mistyped.Message);
            });
    }

    [Fact]
    public async Task TargetFilterDisambiguatesSharePointHostForCheckPlanAndApply()
    {
        var transport = new InMemoryTargetTransport();
        var a = transport.AddHost(new TargetHost("a", "a.example.com", TargetOs.Windows) { Groups = ["sharepoint"] });
        var b = transport.AddHost(new TargetHost("b", "b.example.com", TargetOs.Windows) { Groups = ["sharepoint"] });
        var environment = new EnvironmentConfig("home") { Targets = [a.Target, b.Target] };
        var engine = Engine(transport);
        var request = new EngineRequest(SharePointSessionPipeline.Build(), environment);

        Assert.Equal("SELECTOR_CARDINALITY", Assert.Single((await engine.CheckAsync(request)).Diagnostics).Code);
        var filtered = request with { TargetFilter = "a" };
        Assert.True((await engine.CheckAsync(filtered)).Succeeded);
        var plan = await engine.PlanAsync(filtered);
        Assert.True(plan.Succeeded);
        Assert.NotEmpty(plan.Steps);
        Assert.All(plan.Steps, step => Assert.Equal("a", step.TargetId));
        var apply = await engine.ApplyAsync(filtered);
        Assert.True(apply.Succeeded);
        Assert.NotEmpty(apply.Steps);
        Assert.All(apply.Steps, step => Assert.Equal("a", step.TargetId));
        Assert.Empty(b.Sessions);
    }

    [Fact]
    public async Task TargetFilterCannotSkipPelicanPanelPreflight()
    {
        var transport = new InMemoryTargetTransport();
        var panel = transport.AddHost(new TargetHost("panel01", "panel.example.com", TargetOs.Linux) { Groups = ["panel"] });
        var wings = transport.AddHost(new TargetHost("wings01", "wings.example.com", TargetOs.Linux) { Groups = ["wings"] });
        var environment = new EnvironmentConfig("home") { Targets = [panel.Target, wings.Target] };
        var engine = Engine(transport);
        var request = new EngineRequest(PelicanUpdatePipeline.Build(), environment);

        Assert.True((await engine.CheckAsync(request)).Succeeded);
        var filtered = request with { TargetFilter = "wings*" };
        Assert.Contains((await engine.CheckAsync(filtered)).Diagnostics, IsPreflightFailure);
        Assert.Contains((await engine.PlanAsync(filtered)).Diagnostics, IsPreflightFailure);
        Assert.Contains((await engine.ApplyAsync(filtered)).Diagnostics, IsPreflightFailure);
        Assert.Empty(panel.Sessions);
        Assert.Empty(wings.Sessions);

        static bool IsPreflightFailure(Diagnostic diagnostic) => diagnostic.Code == "SELECTOR_CARDINALITY" &&
            diagnostic.Message.Contains("Preflight Pelican update", StringComparison.Ordinal);
    }

    private static Pipeline EmptyPipeline { get; } = new("check", []);

    private static GantryEngine Engine(InMemoryTargetTransport? transport = null) =>
        new(transport ?? new InMemoryTargetTransport(), new CompositeSecretResolver([]));

    private sealed class ConfigurationFiles : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("gantry-v02-").FullName;

        public string Write(string name, string text)
        {
            var path = Path.GetFullPath(Path.Combine(Root, name));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
