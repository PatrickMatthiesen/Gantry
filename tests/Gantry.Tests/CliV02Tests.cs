using System.Text.Json;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.Host;
using Gantry.Samples.Homelab;
using Gantry.Secrets;
using Gantry.Testing;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

[CollectionDefinition(nameof(CliV02Tests), DisableParallelization = true)]
public sealed class CliV02Collection;

[Collection(nameof(CliV02Tests))]
public sealed class CliV02Tests
{
    private static readonly EnvironmentConfig Home = new("home")
    {
        Protected = true,
        Targets = [new TargetHost("dns01", "dns01.home.arpa", TargetOs.Linux)]
    };

    private static readonly EnvironmentConfig Lab = new("lab")
    {
        Targets = [new TargetHost("lab-dns01", "lab-dns01.lab.arpa", TargetOs.Linux)]
    };

    private static readonly SolutionManifest Solution = new("test")
    {
        DefaultEnvironment = "home",
        Environments = [Home, Lab]
    };

    [Theory]
    [InlineData("gantry.solution.yaml")]
    [InlineData("gantry.solution.yml")]
    public void SolutionDiscoveryWalksParentDirectories(string fileName)
    {
        var directory = Directory.CreateTempSubdirectory("gantry-discovery-");
        try
        {
            var nested = directory.CreateSubdirectory("work/nested");
            var manifest = Path.Combine(directory.FullName, fileName);
            File.WriteAllText(manifest, "name: discovered");
            File.WriteAllText(Path.Combine(nested.FullName, "gantry.solution.toml"), "name = \"ignored\"");
            var discovered = CliContextResolver.ResolveSolution(null, nested.FullName);
            Assert.Equal(manifest, discovered);
            Assert.Equal("discovered", new SolutionLoader().Load(discovered).Name);
            Assert.Equal(Path.Combine(nested.FullName, "custom.yaml"),
                CliContextResolver.ResolveSolution("custom.yaml", nested.FullName));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CheckUsesTheDiscoveredSolutionFromANestedDirectory()
    {
        using var sample = new FlatSolution();
        var factory = new RecordingFactory();
        var result = await sample.RunAsync(factory, ["check", AdGuardRewritesPipeline.Name], discover: true);

        Assert.Equal(0, result.ExitCode);
        Assert.StartsWith("env: home (default, protected)", result.Terminal);
        Assert.Equal(AdGuardRewritesPipeline.Name, Assert.IsType<EngineRequest>(factory.Request).Pipeline.Name);
    }

    [Fact]
    public async Task TargetFilterAppliesToProjectInventoryWithAnInjectedTransport()
    {
        using var sample = new FlatSolution();
        sample.Write("projects/adguard/envs/home.yaml", """
            targets:
              - {id: adguard, address: adguard.home.arpa, os: linux, groups: [adguard]}
            """);
        var transport = new InMemoryTargetTransport();
        var target = transport.AddHost(new TargetHost("adguard", "adguard.home.arpa", TargetOs.Linux));
        target.ThrowOnUnhandledCommand = true;
        target.Services["AdGuardHome"] = ServiceState.Running;
        const string path = "/opt/AdGuardHome/AdGuardHome.yaml";
        target.Files[path] = "filtering: {rewrites: []}"u8.ToArray();

        var result = await sample.RunAsync(new InMemoryServiceFactory(transport),
            ["apply", "adguard-rewrites", "--target", "adguard.home.arpa", "--env", "home", "--json", "--yes"]);

        Assert.True(result.ExitCode == 0, result.Json);
        Assert.Contains("panel.home.arpa", System.Text.Encoding.UTF8.GetString(target.Files[path]));
        Assert.Equal(ServiceState.Running, target.Services["AdGuardHome"]);
    }

    [Theory]
    [InlineData("home", "lab", "*.lab.arpa", "home", "explicit")]
    [InlineData(null, "home", "*.lab.arpa", "home", "GANTRY_ENV")]
    [InlineData(null, null, "*.LAB.ARPA", "lab", "inferred from '*.LAB.ARPA'")]
    [InlineData(null, null, "LAB-DNS01", "lab", "inferred from 'LAB-DNS01'")]
    [InlineData(null, null, null, "home", "default")]
    public void EnvironmentResolutionUsesPrecedence(string? flag, string? variable, string? glob,
        string environment, string reason)
    {
        var resolved = CliContextResolver.ResolveEnvironment(Solution, "solution.yaml", flag, variable, glob);

        Assert.Equal(environment, resolved.Environment.Name);
        Assert.Equal(reason, resolved.Reason);
    }

    [Fact]
    public void SingleEnvironmentIsSelectedWithoutADefault()
    {
        var solution = Solution with { DefaultEnvironment = null, Environments = [Lab] };
        var resolved = CliContextResolver.ResolveEnvironment(solution, "solution.yaml", null, null, null);

        Assert.Same(Lab, resolved.Environment);
        Assert.Equal("only environment", resolved.Reason);
    }

    [Theory]
    [InlineData("*.arpa", "TARGET_AMBIGUOUS", "home, lab", "--env")]
    [InlineData("*.invalid", "TARGET_NO_MATCH", "matches no targets", "*.invalid")]
    [InlineData(null, "ENVIRONMENT_REQUIRED", "home, lab", "--env")]
    public void EnvironmentResolutionReportsAmbiguityAndMissingMatches(string? glob, string code, string detail, string instruction)
    {
        var solution = glob is null ? Solution with { DefaultEnvironment = null } : Solution;
        var error = Assert.Throws<CliDiagnosticException>(() =>
            CliContextResolver.ResolveEnvironment(solution, "solution.yaml", null, null, glob));

        Assert.Equal(code, error.Diagnostic.Code);
        Assert.Contains(detail, error.Diagnostic.Message);
        Assert.Contains(instruction, error.Diagnostic.Message);
    }

    [Theory]
    [InlineData("check", false)]
    [InlineData("plan", true)]
    [InlineData("apply", false)]
    public async Task CommandsAcceptPositionalAndOptionPipelineNames(string command, bool useOption)
    {
        using var sample = new FlatSolution();
        var factory = new RecordingFactory();
        string[] pipeline = useOption ? ["--pipeline", MetricsServicePipeline.Name] : [MetricsServicePipeline.Name];
        var arguments = command == "apply" ? new[] { "--env", "home", "--yes" } : Array.Empty<string>();
        var result = await sample.RunAsync(factory,
            [command, .. pipeline, "--target", "*.home.arpa", .. arguments]);

        Assert.Equal(0, result.ExitCode);
        var request = Assert.IsType<EngineRequest>(factory.Request);
        Assert.Equal(MetricsServicePipeline.Name, request.Pipeline.Name);
        Assert.Equal("*.home.arpa", request.TargetFilter);
        Assert.Equal("home", request.Environment.Name);
    }

    [Fact]
    public async Task PipelineNamesMustMatchTheirRegistration()
    {
        using var sample = new FlatSolution();
        var factory = new RecordingFactory();

        var result = await sample.RunAsync(factory, ["check", "metricsService", "--json"]);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("PIPELINE_UNKNOWN", result.Json);
        Assert.Null(factory.Request);
    }

    [Theory]
    [InlineData("check", null, null, true, "default")]
    [InlineData("plan", null, null, true, "default")]
    [InlineData("apply", null, null, false, "default")]
    [InlineData("apply", null, "--inferred", false, "inferred from '*.home.arpa'")]
    [InlineData("apply", "home", null, false, "GANTRY_ENV")]
    [InlineData("apply", "lab", "--env", false, "explicit")]
    [InlineData("apply", null, "--yes", false, "default")]
    [InlineData("apply", "home", "--yes", false, "GANTRY_ENV")]
    [InlineData("apply", "lab", "--env --yes", true, "explicit")]
    public async Task ProtectedEnvironmentRequiresAnExplicitEnvironmentForApply(string command, string? variable,
        string? confirmation, bool succeeds, string reason)
    {
        using var sample = new FlatSolution();
        var factory = new RecordingFactory();
        string[] options = confirmation switch
        {
            "--env" => ["--env", "home"],
            "--yes" => ["--yes"],
            "--env --yes" => ["--env", "home", "--yes"],
            "--inferred" => ["--target", "*.home.arpa"],
            _ => []
        };

        var result = await sample.RunAsync(factory, [command, AdGuardRewritesPipeline.Name, .. options], variable);
        Assert.StartsWith($"env: home ({reason}, protected)", result.Terminal);
        Assert.Equal(succeeds ? 0 : 1, result.ExitCode);

        if (succeeds)
            Assert.NotNull(factory.Request);
        else
        {
            Assert.Null(factory.Request);
            if (confirmation == "--env")
                Assert.Contains("APPLY_CONFIRMATION_REQUIRED", result.Terminal);
            else
            {
                Assert.Contains("ENVIRONMENT_PROTECTED", result.Terminal);
                Assert.Contains("Pass --env home to apply.", result.Terminal);
            }
        }
    }

    [Fact]
    public async Task CheckExplainRendersRedactedProvenanceInBothFormats()
    {
        const string secretKey = "private-secret-key";
        using var sample = new FlatSolution();
        var factory = new RecordingFactory
        {
            Provenance =
            [
                ResolvedValueInfo.FromValue("metricsSecret", "environment", new SecretRef("vault", secretKey),
                    new ConfigOrigin(ConfigLayer.Project, "metrics/config.yaml", 5))
            ]
        };
        var terminal = await sample.RunAsync(factory, ["check", MetricsServicePipeline.Name, "--explain", "--target", "*.lab.arpa"]);
        Assert.Equal(0, terminal.ExitCode);
        Assert.StartsWith("env: lab (inferred from '*.lab.arpa')", terminal.Terminal);
        Assert.Contains("Scope", terminal.Terminal);
        Assert.Contains("Key", terminal.Terminal);
        Assert.Contains("Value", terminal.Terminal);
        Assert.Contains("Layer", terminal.Terminal);
        Assert.Contains("Source", terminal.Terminal);
        Assert.Contains("[redacted]", terminal.Terminal);
        Assert.Contains("metrics/config.yaml:5", terminal.Terminal);
        Assert.DoesNotContain(secretKey, terminal.Terminal);

        var json = await sample.RunAsync(factory, ["check", "--pipeline", MetricsServicePipeline.Name, "--explain", "--json"]);
        Assert.Equal(0, json.ExitCode);
        Assert.Empty(json.Terminal);
        Assert.DoesNotContain(secretKey, json.Json);
        using var document = JsonDocument.Parse(json.Json);
        var summary = document.RootElement;
        Assert.Equal("home", summary.GetProperty("environment").GetString());
        Assert.Equal("default", summary.GetProperty("environmentResolution").GetString());
        var entry = Assert.Single(summary.GetProperty("provenance").EnumerateArray());
        Assert.Equal("metricsSecret", entry.GetProperty("key").GetString());
        Assert.Equal("[redacted]", entry.GetProperty("displayValue").GetString());
        Assert.Equal("project", entry.GetProperty("origin").GetProperty("layer").GetString());

        var withoutExplain = await sample.RunAsync(factory, ["check", MetricsServicePipeline.Name, "--json"]);
        Assert.Equal(0, withoutExplain.ExitCode);
        using var regular = JsonDocument.Parse(withoutExplain.Json);
        Assert.False(regular.RootElement.TryGetProperty("provenance", out _));
    }

    [Theory]
    [InlineData("adguard-rewrites", "adguard", "adguard01", "metrics01")]
    [InlineData("metrics-service", "metrics", "metrics01", "adguard01")]
    public async Task CheckExplainShowsOnlyTheSelectedProjectOverrides(string pipeline, string project,
        string target, string unrelatedTarget)
    {
        using var sample = new FlatSolution();
        sample.Write("home/adguard/config.yaml", """
            inputs:
              metricsLinuxUrl: https://adguard.example/download
            targets:
              - { id: adguard01, address: adguard01.home.arpa, os: linux, groups: [adguard], variables: { project: adguard } }
            """);
        sample.Write("home/metrics/config.yaml", """
            inputs:
              metricsLinuxUrl: https://metrics.example/download
              metricsSecret: { provider: env, key: METRICS_SECRET }
            targets:
              - { id: metrics01, address: metrics01.home.arpa, os: linux, groups: [metrics], variables: { project: metrics } }
            """);

        var result = await sample.RunAsync(null, ["check", pipeline, "--explain", "--json"]);
        Assert.Equal(0, result.ExitCode);
        using var document = JsonDocument.Parse(result.Json);
        var entries = document.RootElement.GetProperty("provenance").EnumerateArray().ToArray();
        var input = Assert.Single(entries, entry => entry.GetProperty("key").GetString() == "metricsLinuxUrl");
        Assert.Equal($"https://{project}.example/download", input.GetProperty("displayValue").GetString());
        Assert.Contains(entries, entry => entry.GetProperty("scope").GetString() == $"target:{target}");
        Assert.DoesNotContain(entries, entry => entry.GetProperty("scope").GetString() == $"target:{unrelatedTarget}");
    }

    [Fact]
    public async Task TargetInferenceFindsProjectOnlyTargetsAcrossEnvironmentOverlays()
    {
        using var sample = new FlatSolution();
        sample.Write("home/metrics/config.yaml", """
            targets:
              - { id: metrics01, address: metrics01.home.arpa, os: linux, groups: [metrics] }
            """);

        var factory = new RecordingFactory();
        var result = await sample.RunAsync(factory, ["check", "metrics-service", "--target", "metrics01"]);
        Assert.Equal(0, result.ExitCode);
        Assert.StartsWith("env: home (inferred from 'metrics01', protected)", result.Terminal);
        Assert.Contains(Assert.IsType<EngineRequest>(factory.Request).Environment.Targets, target => target.Id == "metrics01");

        result = await sample.RunAsync(factory, ["check", "adguard-rewrites", "--target", "metrics01"]);
        Assert.Equal(0, result.ExitCode);
        Assert.StartsWith("env: home (inferred from 'metrics01', protected)", result.Terminal);
        Assert.DoesNotContain(Assert.IsType<EngineRequest>(factory.Request).Environment.Targets, target => target.Id == "metrics01");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanRendersRedactedFileDiffsInGitHubActions(bool json)
    {
        const string secret = "resolved-private-first\nresolved-private-last";
        const string token = "ghp_exampletargettoken1234567890";
        var directory = Directory.CreateTempSubdirectory("gantry-cli-diff-");
        var previous = Environment.GetEnvironmentVariable("GITHUB_ACTIONS");
        try
        {
            Environment.SetEnvironmentVariable("GITHUB_ACTIONS", "true");
            var manifest = Path.Combine(directory.FullName, "gantry.solution.yaml");
            File.WriteAllText(manifest, "name: test\nenvironments: [home.yaml]");
            File.WriteAllText(Path.Combine(directory.FullName, "home.yaml"), """
                secretProviders: [{id: fixture, kind: env}]
                targets: [{id: node, address: node.example.com, os: linux}]
                """);
            var transport = new InMemoryTargetTransport();
            var host = transport.AddHost(new TargetHost("node", "node.example.com", TargetOs.Linux));
            host.Files["/secret"] = "old secret file contents"u8.ToArray();
            host.Files["/config"] = System.Text.Encoding.UTF8.GetBytes($"old [config] {secret}\nold {token}\nold ##[sample] :: text\n");
            host.Files["/same"] = "same\n"u8.ToArray();
            var provider = new InMemorySecretProvider("fixture", new Dictionary<string, string> { ["secret"] = secret });
            var factory = new InMemoryServiceFactory(transport, new CompositeSecretResolver([provider]));
            using var terminal = new StringWriter();
            using var output = new StringWriter();
            var console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Out = new AnsiConsoleOutput(terminal),
                Interactive = InteractionSupport.No
            });
            console.Profile.Width = 120;
            string[] args = ["plan", "diffs", "--solution", manifest, "--env", "home"];

            var exit = await GantryHost.CreateBuilder(json ? [.. args, "--json"] : args)
                .AddPipeline("diffs", () => PipelineBuilder.Build("diffs", graph =>
                {
                    graph.WriteSecretFile(graph.Platform.Linux("/secret"), new SecretRef("fixture", "secret"),
                        graph.Platform.Linux<FileAccessSpec>(new PosixFileAccess(null, null, UnixFileMode.UserRead)),
                        "Secret");
                    graph.WriteFile(graph.Platform.Linux("/config"),
                        System.Text.Encoding.UTF8.GetBytes($"new [config] {secret}\nnew {token}\nnew ##[sample] :: text\n"), name: "Update");
                    graph.WriteFile(graph.Platform.Linux("/same"), "same\n"u8.ToArray(), name: "Same");
                }))
                .RunAsync(console, output, serviceFactory: factory);

            var content = json ? output.ToString() : terminal.ToString();
            Assert.True(exit == 0, content);
            Assert.DoesNotContain("resolved-private-first", content);
            Assert.DoesNotContain("resolved-private-last", content);
            Assert.DoesNotContain(token, content);
            Assert.DoesNotContain("old secret file contents", content);
            Assert.DoesNotContain("##[", content);
            Assert.Contains("File content changes", content);
            if (json)
            {
                Assert.Empty(terminal.ToString());
                var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                var completed = new Dictionary<string, JsonElement>();
                foreach (var line in lines)
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    if (root.GetProperty("type").GetString() == "event" &&
                        root.GetProperty("kind").GetString() == "stepCompleted")
                        completed.Add(root.GetProperty("path").EnumerateArray().Last().GetString()!, root.Clone());
                }
                using var summary = JsonDocument.Parse(lines[^1]);
                var steps = summary.RootElement.GetProperty("steps").EnumerateArray()
                    .ToDictionary(step => step.GetProperty("path").EnumerateArray().Last().GetString()!);
                var diff = steps["Update"].GetProperty("diff").GetString();
                Assert.Contains("-old [config] [REDACTED]", diff);
                Assert.Contains("+new [config] [REDACTED]", diff);
                Assert.Contains("-old [redacted]", diff);
                Assert.Contains("+new [redacted]", diff);
                Assert.Contains("-old ##[sample] :: text", diff);
                Assert.Contains("+new ##[sample] :: text", diff);
                Assert.Equal(diff, completed["Update"].GetProperty("diff").GetString());
                Assert.Equal(steps["Update"].GetProperty("summary").GetString(),
                    completed["Update"].GetProperty("summary").GetString());
                foreach (var name in new[] { "Secret", "Same" })
                {
                    Assert.False(steps[name].TryGetProperty("diff", out _));
                    Assert.False(completed[name].TryGetProperty("diff", out _));
                }
            }
            else
            {
                Assert.Empty(output.ToString());
                Assert.Contains("-old [config] [REDACTED]", content);
                Assert.Contains("+new [config] [REDACTED]", content);
                Assert.Contains("-old [redacted]", content);
                Assert.Contains("+new [redacted]", content);
                Assert.Contains("-old ##\\u005Bsample] :\\u003A text", content);
                Assert.Contains("+new ##\\u005Bsample] :\\u003A text", content);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITHUB_ACTIONS", previous);
            directory.Delete(recursive: true);
        }
    }

    private sealed class FlatSolution : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("gantry-cli-v02-");
        private readonly string _manifest;

        public FlatSolution()
        {
            _manifest = Path.Combine(_directory.FullName, "gantry.solution.yaml");
            File.WriteAllText(_manifest, """
                name: test
                defaultEnvironment: home
                environments: [home, lab.yaml]
                """);
            Write("home/env.yaml", """
                protected: true
                secretProviders: [{ id: env, kind: env }]
                targets: [{id: dns01, address: dns01.home.arpa, os: linux}]
                """);
            File.WriteAllText(Path.Combine(_directory.FullName, "lab.yaml"), """
                targets: [{id: lab-dns01, address: lab-dns01.lab.arpa, os: linux}]
                """);
        }

        public void Write(string relativePath, string content)
        {
            var path = Path.Combine(_directory.FullName, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public async Task<(int ExitCode, string Terminal, string Json)> RunAsync(IGantryServiceFactory? factory,
            string[] args, string? variable = null, bool discover = false)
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
            console.Profile.Width = 120;

            var previous = Environment.GetEnvironmentVariable("GANTRY_ENV");
            var workingDirectory = Directory.GetCurrentDirectory();
            try
            {
                Environment.SetEnvironmentVariable("GANTRY_ENV", variable);
                if (discover)
                    Directory.SetCurrentDirectory(_directory.CreateSubdirectory("work/nested").FullName);
                var exit = await HomelabPipelines.CreateBuilder(discover ? args : [.. args, "--solution", _manifest])
                    .RunAsync(console, json, serviceFactory: factory);
                return (exit, terminal.ToString(), json.ToString());
            }
            finally
            {
                Environment.SetEnvironmentVariable("GANTRY_ENV", previous);
                if (discover)
                    Directory.SetCurrentDirectory(workingDirectory);
            }
        }

        public void Dispose() => _directory.Delete(recursive: true);
    }

    private sealed class RecordingFactory : IGantryServiceFactory, IGantryEngine
    {
        public EngineRequest? Request { get; private set; }
        public IReadOnlyList<ResolvedValueInfo> Provenance { get; init; } = [];

        public IGantryEngine Create(EnvironmentConfig environment, bool skipSecrets) => this;

        public Task<CheckResult> CheckAsync(EngineRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new CheckResult([]) { Provenance = Provenance });
        }

        public Task<PlanResult> PlanAsync(EngineRequest request, IProgress<ExecutionEvent>? events = null,
            CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new PlanResult([], []));
        }

        public Task<ApplyResult> ApplyAsync(EngineRequest request, IProgress<ExecutionEvent>? events = null,
            CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new ApplyResult([], []));
        }
    }
}
