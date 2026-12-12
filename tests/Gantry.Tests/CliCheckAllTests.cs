using System.Text.Json;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Host;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

[Collection(nameof(CliV02Tests))]
public sealed class CliCheckAllTests
{
    [Theory]
    [InlineData("home", null)]
    [InlineData("home", "lab")]
    [InlineData(null, null)]
    [InlineData(null, "missing")]
    public async Task CheckAllChecksEveryRegisteredPipelineInEveryEnvironment(string? defaultEnvironment, string? variable)
    {
        using var solution = new SampleSolution(defaultEnvironment);
        var result = await solution.RunAsync(variable, "--all", "--json");

        Assert.Equal(0, result.ExitCode);
        var summary = AssertSummary(result, succeeded: true);
        var entries = summary.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(new[] { ("alpha", "home"), ("alpha", "lab"), ("beta", "home"), ("beta", "lab") },
            Pairs(entries));
        Assert.All(entries, entry =>
        {
            Assert.True(entry.GetProperty("succeeded").GetBoolean());
            Assert.Empty(entry.GetProperty("diagnostics").EnumerateArray());
        });

        Assert.Equal(new[] { ("alpha", "home-project"), ("alpha", "lab-project"), ("beta", "home"), ("beta", "lab") },
            solution.Builds.OrderBy(pair => pair.Pipeline).ThenBy(pair => pair.Environment));
        Assert.False(summary.TryGetProperty("environment", out _));
    }

    [Fact]
    public async Task CheckAllReportsOneFailedPairAndStillChecksEveryOtherPair()
    {
        using var solution = new SampleSolution();
        solution.MakeAlphaInvalidInHome();

        var result = await solution.RunAsync(null, "--all", "--json");

        Assert.Equal(1, result.ExitCode);
        var entries = AssertSummary(result, succeeded: false).GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(new[] { ("alpha", "home"), ("alpha", "lab"), ("beta", "home"), ("beta", "lab") },
            Pairs(entries));
        var failed = Assert.Single(entries, entry => !entry.GetProperty("succeeded").GetBoolean());
        Assert.Equal(("alpha", "home"), Pair(failed));
        var diagnostic = Assert.Single(failed.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("SELECTOR_EMPTY", diagnostic.GetProperty("code").GetString());
        Assert.Equal("error", diagnostic.GetProperty("severity").GetString());
        Assert.Contains("selects no targets", diagnostic.GetProperty("message").GetString());
        Assert.All(entries.Where(entry => entry.GetProperty("succeeded").GetBoolean()),
            entry => Assert.Empty(entry.GetProperty("diagnostics").EnumerateArray()));
        Assert.Equal(4, solution.Builds.Count);
    }

    [Theory]
    [InlineData("unexpected", "RUN_FAILED")]
    [InlineData("input", "INPUT_VALUE")]
    [InlineData("solution", "YAML_INVALID")]
    public async Task CheckAllContinuesAfterBuilderExceptions(string failure, string code)
    {
        using var solution = new SampleSolution();
        solution.OnBuild = (pipeline, marker) =>
        {
            if (pipeline == "alpha" && marker == "home-project")
                throw failure switch
                {
                    "input" => new PipelineInputException("marker"),
                    "solution" => new SolutionLoadException(new Diagnostic("YAML_INVALID", DiagnosticSeverity.Error, "Invalid project file.")),
                    _ => new InvalidOperationException("sensitive exception message")
                };
        };

        var result = await solution.RunAsync(null, "--all", "--json");

        Assert.Equal(1, result.ExitCode);
        var entries = AssertSummary(result, succeeded: false).GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(4, entries.Length);
        var failed = Assert.Single(entries, entry => !entry.GetProperty("succeeded").GetBoolean());
        Assert.Equal(("alpha", "home"), Pair(failed));
        Assert.Equal(code, failed.GetProperty("diagnostics")[0].GetProperty("code").GetString());
        Assert.DoesNotContain("sensitive exception message", result.Json);
        Assert.Equal(4, solution.Builds.Count);
    }

    [Fact]
    public async Task CheckAllStopsAfterCancellation()
    {
        using var solution = new SampleSolution();
        using var cancellation = new CancellationTokenSource();
        solution.CancellationToken = cancellation.Token;
        solution.OnBuild = (_, _) => cancellation.Cancel();

        var result = await solution.RunAsync(null, "--all", "--json");

        Assert.Equal(130, result.ExitCode);
        var diagnostic = Assert.Single(AssertSummary(result, succeeded: false).GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("RUN_CANCELLED", diagnostic.GetProperty("code").GetString());
        Assert.Single(solution.Builds);
    }

    [Theory]
    [InlineData(true, "CHECK_ALL_NO_ENVIRONMENTS")]
    [InlineData(false, "CHECK_ALL_NO_PIPELINES")]
    public async Task CheckAllRejectsAnEmptyMatrix(bool noEnvironments, string code)
    {
        using var solution = new SampleSolution();
        if (noEnvironments)
            solution.ClearEnvironments();
        else
            solution.RegisterPipelines = false;

        AssertFailure(await solution.RunAsync(null, "--all", "--json"), code);
        Assert.Empty(solution.Builds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CheckAllRetainsSolutionLoadFailureSemantics(bool explicitEnvironment)
    {
        using var solution = new SampleSolution();
        solution.MakeLabInvalidYaml();
        string[] options = explicitEnvironment ? ["--all", "--env", "home", "--json"] : ["--all", "--json"];

        AssertFailure(await solution.RunAsync(null, options), "YAML_INVALID");
        Assert.Empty(solution.Builds);
    }

    [Fact]
    public async Task CheckAllWithAnExplicitEnvironmentChecksOnlyThatEnvironment()
    {
        using var solution = new SampleSolution();
        solution.MakeAlphaInvalidInHome();

        var result = await solution.RunAsync("home", "--all", "--env", "lab", "--json");

        Assert.Equal(0, result.ExitCode);
        var entries = AssertSummary(result, succeeded: true).GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(new[] { ("alpha", "lab"), ("beta", "lab") }, Pairs(entries));
        Assert.All(entries, entry => Assert.True(entry.GetProperty("succeeded").GetBoolean()));
        Assert.Equal(new[] { ("alpha", "lab-project"), ("beta", "lab") },
            solution.Builds.OrderBy(pair => pair.Pipeline));
    }

    [Fact]
    public async Task CheckAllDisplaysEachPairsStatusAndDiagnosticsInATable()
    {
        using var solution = new SampleSolution();
        solution.MakeAlphaInvalidInHome();

        var result = await solution.RunAsync(null, "--all");

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Json);
        Assert.Matches(@"Pipeline\s+Environment\s+Status\s+Diagnostics", result.Terminal);
        Assert.Matches(@"alpha\s+home\s+failed\s+.*SELECTOR_EMPTY.*selects no targets", result.Terminal);
        Assert.Matches(@"alpha\s+lab\s+ok", result.Terminal);
        Assert.Matches(@"beta\s+home\s+ok", result.Terminal);
        Assert.Matches(@"beta\s+lab\s+ok", result.Terminal);
        Assert.Contains($"home{Path.DirectorySeparatorChar}env.yaml", result.Terminal);
        Assert.DoesNotContain("gantry-check-all-", result.Terminal);
        Assert.Contains("3 passed, 1 failed", result.Terminal);
    }

    [Theory]
    [InlineData("alpha", null)]
    [InlineData("--pipeline", "alpha")]
    [InlineData("--target", "*")]
    [InlineData("--explain", null)]
    [InlineData("--redact", null)]
    public async Task CheckAllRejectsConflictingOptions(string option, string? value)
    {
        using var solution = new SampleSolution();
        string[] conflictingOptions = value is null ? [option] : [option, value];

        var result = await solution.RunAsync(null, ["--all", "--json", .. conflictingOptions]);

        AssertFailure(result, "CHECK_ALL_CONFLICT");
        Assert.DoesNotContain("provenance", result.Json);
        Assert.Empty(solution.Builds);
    }

    [Fact]
    public async Task CheckAllRejectsAnUnknownExplicitEnvironment()
    {
        using var solution = new SampleSolution();

        var result = await solution.RunAsync(null, "--all", "--env", "unknown", "--json");

        AssertFailure(result, "ENVIRONMENT_UNKNOWN");
        Assert.Empty(solution.Builds);
    }

    [Fact]
    public async Task SingleCheckStillUsesEnvironmentResolutionAndTheOriginalJsonSummary()
    {
        using var solution = new SampleSolution();
        solution.MakeAlphaInvalidInHome();

        var result = await solution.RunAsync("lab", "alpha", "--json");

        Assert.Equal(0, result.ExitCode);
        var summary = AssertSummary(result, succeeded: true);
        Assert.Equal("lab", summary.GetProperty("environment").GetString());
        Assert.Equal("GANTRY_ENV", summary.GetProperty("environmentResolution").GetString());
        Assert.Empty(summary.GetProperty("diagnostics").EnumerateArray());
        Assert.False(summary.TryGetProperty("results", out _));
        Assert.Equal(("alpha", "lab-project"), Assert.Single(solution.Builds));
    }

    private static JsonElement AssertSummary((int ExitCode, string Terminal, string Json) result, bool succeeded)
    {
        Assert.Empty(result.Terminal);
        var line = Assert.Single(result.Json.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        using var document = JsonDocument.Parse(line);
        var summary = document.RootElement;
        Assert.Equal(1, summary.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("summary", summary.GetProperty("type").GetString());
        Assert.Equal("check", summary.GetProperty("phase").GetString());
        Assert.Equal(succeeded, summary.GetProperty("succeeded").GetBoolean());
        Assert.True(summary.GetProperty("durationMs").GetDouble() >= 0);
        return summary.Clone();
    }

    private static void AssertFailure((int ExitCode, string Terminal, string Json) result, string code)
    {
        Assert.Equal(1, result.ExitCode);
        var summary = AssertSummary(result, succeeded: false);
        var diagnostic = Assert.Single(summary.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal(code, diagnostic.GetProperty("code").GetString());
        Assert.Equal("error", diagnostic.GetProperty("severity").GetString());
    }

    private static (string Pipeline, string Environment) Pair(JsonElement entry) =>
        (entry.GetProperty("pipeline").GetString()!, entry.GetProperty("environment").GetString()!);

    private static (string Pipeline, string Environment)[] Pairs(IEnumerable<JsonElement> entries) =>
        entries.Select(Pair).OrderBy(pair => pair.Pipeline).ThenBy(pair => pair.Environment).ToArray();

    private sealed class SampleSolution : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("gantry-check-all-");
        private readonly string _manifest;

        public List<(string Pipeline, string Environment)> Builds { get; } = [];
        public Action<string, string>? OnBuild { get; set; }
        public CancellationToken CancellationToken { get; set; }
        public bool RegisterPipelines { get; set; } = true;

        public SampleSolution(string? defaultEnvironment = "home")
        {
            _manifest = Path.Combine(_directory.FullName, "gantry.solution.yaml");
            File.WriteAllText(_manifest, """
                name: test
                environments: [home, lab]
                """ + "\n" + (defaultEnvironment is null ? "" : $"defaultEnvironment: {defaultEnvironment}\n"));

            foreach (var environment in new[] { "home", "lab" })
            {
                Write($"{environment}/env.yaml", $$"""
                    protected: {{(environment == "home" ? "true" : "false")}}
                    inputs: {marker: {{environment}}, group: common}
                    secretProviders: [{id: sample, kind: custom}]
                    targets:
                      - {id: {{environment}}-node, address: {{environment}}.example.test, os: linux, groups: [common]}
                    """);
                Write($"{environment}/project-a/config.yaml", $"inputs: {{marker: {environment}-project}}");
            }
        }

        public void MakeAlphaInvalidInHome() =>
            Write("home/project-a/config.yaml", "inputs: {marker: home-project, group: missing}");

        public void ClearEnvironments() => Write("gantry.solution.yaml", "name: test\nenvironments: []");

        public void MakeLabInvalidYaml() => Write("lab/env.yaml", "unknownField: true");

        private void Write(string relativePath, string content)
        {
            var path = Path.Combine(_directory.FullName, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public async Task<(int ExitCode, string Terminal, string Json)> RunAsync(string? variable, params string[] options)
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
            console.Profile.Width = 300;

            var previous = Environment.GetEnvironmentVariable("GANTRY_ENV");
            try
            {
                Environment.SetEnvironmentVariable("GANTRY_ENV", variable);
                var builder = GantryHost.CreateBuilder(["check", "--solution", _manifest, .. options])
                    .AddSecretProvider("custom", _ => throw new InvalidOperationException("Check must not construct secret providers."));
                if (RegisterPipelines)
                    builder.AddPipeline("alpha", inputs => Build("alpha", inputs), project: "project-a")
                        .AddPipeline("beta", inputs => Build("beta", inputs));
                var exit = await builder.RunAsync(console, json, CancellationToken);
                return (exit, terminal.ToString(), json.ToString());
            }
            finally
            {
                Environment.SetEnvironmentVariable("GANTRY_ENV", previous);
            }
        }

        private Pipeline Build(string registration, IReadOnlyDictionary<string, object?> inputs)
        {
            Builds.Add((registration, (string)inputs["marker"]!));
            OnBuild?.Invoke(registration, (string)inputs["marker"]!);
            // The output must identify the CLI registration, not the pipeline's internal name.
            return PipelineBuilder.Build("internal-name", pipeline =>
                pipeline.Scope(new GroupSelector((string)inputs["group"]!),
                    scope => scope.ExecWrite(new ShellCommand("true"), "Write")));
        }

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
