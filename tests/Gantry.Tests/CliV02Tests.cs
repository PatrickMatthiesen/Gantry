using System.Text.Json;
using Gantry.Cli;
using Gantry.Cli.Pipelines;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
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
    [InlineData("gantry.solution.toml")]
    public void SolutionDiscoveryWalksParentDirectories(string fileName)
    {
        var directory = Directory.CreateTempSubdirectory("gantry-discovery-");
        try
        {
            var nested = directory.CreateSubdirectory("work/nested");
            var manifest = Path.Combine(directory.FullName, fileName);
            File.WriteAllText(manifest, "");
            Assert.Equal(manifest, CliContextResolver.ResolveSolution(null, nested.FullName));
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
        var result = await sample.RunAsync(factory, ["check", "adguardRewrites"], discover: true);

        Assert.Equal(0, result.ExitCode);
        Assert.StartsWith("env: home (default, protected)", result.Terminal);
        Assert.Equal(AdGuardRewritesPipeline.Name, Assert.IsType<EngineRequest>(factory.Request).Pipeline.Name);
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
        string[] pipeline = useOption ? ["--pipeline", MetricsServicePipeline.Name] : ["metricsService"];
        var arguments = command == "apply" ? new[] { "--env", "home" } : Array.Empty<string>();
        var result = await sample.RunAsync(factory,
            [command, .. pipeline, "--target", "*.home.arpa", .. arguments]);

        Assert.Equal(0, result.ExitCode);
        var request = Assert.IsType<EngineRequest>(factory.Request);
        Assert.Equal(MetricsServicePipeline.Name, request.Pipeline.Name);
        Assert.Equal("*.home.arpa", request.TargetFilter);
        Assert.Equal("home", request.Environment.Name);
    }

    [Theory]
    [InlineData("check", null, null, true, "default")]
    [InlineData("plan", null, null, true, "default")]
    [InlineData("apply", null, null, false, "default")]
    [InlineData("apply", null, "--inferred", false, "inferred from '*.home.arpa'")]
    [InlineData("apply", "home", null, false, "GANTRY_ENV")]
    [InlineData("apply", "lab", "--env", true, "explicit")]
    [InlineData("apply", null, "--yes", true, "default")]
    public async Task ProtectedEnvironmentRequiresAnExplicitApplyConfirmation(string command, string? variable,
        string? confirmation, bool succeeds, string reason)
    {
        using var sample = new FlatSolution();
        var factory = new RecordingFactory();
        string[] options = confirmation switch
        {
            "--env" => ["--env", "home"],
            "--yes" => ["--yes"],
            "--inferred" => ["--target", "*.home.arpa"],
            _ => []
        };

        var result = await sample.RunAsync(factory, [command, "adguardRewrites", .. options], variable);
        Assert.StartsWith($"env: home ({reason}, protected)", result.Terminal);
        Assert.Equal(succeeds ? 0 : 1, result.ExitCode);

        if (succeeds)
            Assert.NotNull(factory.Request);
        else
        {
            Assert.Null(factory.Request);
            Assert.Contains("ENVIRONMENT_PROTECTED", result.Terminal);
            Assert.Contains("--env home or --yes", result.Terminal);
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
        var terminal = await sample.RunAsync(factory, ["check", "metricsService", "--explain", "--target", "*.lab.arpa"]);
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

        var withoutExplain = await sample.RunAsync(factory, ["check", "metricsService", "--json"]);
        Assert.Equal(0, withoutExplain.ExitCode);
        using var regular = JsonDocument.Parse(withoutExplain.Json);
        Assert.False(regular.RootElement.TryGetProperty("provenance", out _));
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
                projects: [Pipelines.csproj]
                defaultEnvironment: home
                environments: [home.yaml, lab.yaml]
                """);
            File.WriteAllText(Path.Combine(_directory.FullName, "Pipelines.csproj"),
                "<Project><PropertyGroup><GantryPipelineRegistry>homelab</GantryPipelineRegistry></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(_directory.FullName, "home.yaml"), """
                protected: true
                targets: [{id: dns01, address: dns01.home.arpa, os: linux}]
                """);
            File.WriteAllText(Path.Combine(_directory.FullName, "lab.yaml"), """
                targets: [{id: lab-dns01, address: lab-dns01.lab.arpa, os: linux}]
                """);
        }

        public async Task<(int ExitCode, string Terminal, string Json)> RunAsync(RecordingFactory factory,
            string[] args, string? variable = null, bool discover = false)
        {
            using var terminal = new StringWriter();
            using var json = new StringWriter();
            var console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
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
                var exit = await Program.RunAsync(discover ? args : [.. args, "--solution", _manifest],
                    factory, console, json);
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
