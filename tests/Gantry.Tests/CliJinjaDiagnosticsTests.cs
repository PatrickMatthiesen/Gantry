using System.Text.Json;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Host;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

public sealed class CliJinjaDiagnosticsTests : IDisposable
{
    private const string Code = "JINJA_VARIABLES_INVALID";
    private const string SampleKey = "fixture-variable-key";
    private const string SampleValue = "fixture-variable-value";
    private const string SampleException = "fixture-exception-message";
    private const string Fix = "Use Dictionary<string, object?> for nested C# objects";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("gantry-jinja-diagnostics-");
    private readonly string _manifest;
    private readonly JinjaTemplate _template;
    private readonly InMemoryTargetTransport _transport = new();

    public CliJinjaDiagnosticsTests()
    {
        _manifest = Path.Combine(_directory.FullName, "gantry.solution.yaml");
        File.WriteAllText(_manifest, "name: test\nenvironments: [test.yaml]\n");
        File.WriteAllText(Path.Combine(_directory.FullName, "test.yaml"), """
            targets:
              - {id: test-node, address: test.example.test, os: linux}
            """);
        var target = Assert.Single(Assert.Single(new SolutionLoader().Load(_manifest).Environments).Targets);
        _transport.AddHost(target);
        _template = JinjaTemplate.FromSource("unused", Path.Combine(_directory.FullName, "missing-python"));
    }

    [Theory]
    [InlineData("check", "render", false)]
    [InlineData("check", "render", true)]
    [InlineData("check", "--all", false)]
    [InlineData("check", "--all", true)]
    [InlineData("show", "render", false)]
    [InlineData("show", "render", true)]
    [InlineData("plan", "render", false)]
    [InlineData("plan", "render", true)]
    public async Task InvalidLiteralVariablesReportHowToReplaceNestedAnonymousObjects(string command, string selection, bool json)
    {
        var run = await RunAsync(command, selection, json, () => PipelineBuilder.Build("render", pipeline =>
            pipeline.RenderJinja(_template, InvalidVariables())));

        AssertDiagnostic(run, command, selection, json, Code, Fix);
    }

    [Theory]
    [InlineData("size", "at most 32 levels of nesting and 10000 values")]
    [InlineData("text", "at most 1048576 characters across map keys and string values")]
    [InlineData("number", "pass only finite numbers")]
    public async Task InvalidLiteralValuesReportTheConstraint(string invalid, string fix)
    {
        object value = invalid switch
        {
            "size" => new int[10_000],
            "text" => new string('x', 1024 * 1024),
            "number" => double.NaN,
            _ => throw new ArgumentOutOfRangeException(nameof(invalid))
        };
        var variables = new Dictionary<string, object?> { [SampleKey] = value };
        var run = await RunAsync("check", "render", json: true, () => PipelineBuilder.Build("render", pipeline =>
            pipeline.RenderJinja(_template, variables)));

        AssertDiagnostic(run, "check", "render", json: true, Code, fix);
    }

    [Theory]
    [InlineData("check", "render")]
    [InlineData("check", "--all")]
    [InlineData("show", "render")]
    [InlineData("plan", "render")]
    public async Task ArbitraryArgumentExceptionsStillUseRedactedRunFailure(string command, string selection)
    {
        var run = await RunAsync(command, selection, json: true, () => throw new ArgumentException(SampleException));

        AssertDiagnostic(run, command, selection, json: true, "RUN_FAILED", "Gantry could not complete the operation.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InMemoryPlanReportsInvalidProjectedVariables(bool json)
    {
        var run = await RunAsync("plan", "render", json, () => Projected(InvalidVariables));

        AssertDiagnostic(run, "plan", "render", json, Code, Fix);
    }

    [Fact]
    public async Task InMemoryPlanKeepsProjectionExceptionsRedacted()
    {
        var run = await RunAsync("plan", "render", json: true,
            () => Projected(() => throw new ArgumentException(SampleException)));

        AssertDiagnostic(run, "plan", "render", json: true, "STEP_FAILED", "The step failed.");
    }

    private Pipeline Projected(Func<IReadOnlyDictionary<string, object?>> project) =>
        PipelineBuilder.Build("render", pipeline => pipeline.Scope(new AllTargets(), scope =>
        {
            var input = scope.Compute(() => 1);
            scope.RenderJinja(_template, input, _ => project());
        }));

    private static IReadOnlyDictionary<string, object?> InvalidVariables() => new Dictionary<string, object?>
    {
        [SampleKey] = new Dictionary<string, object?>
        {
            ["items"] = new[] { new { Label = SampleValue } }
        }
    };

    private async Task<(int ExitCode, string Terminal, string Json)> RunAsync(
        string command, string selection, bool json, Func<Pipeline> build)
    {
        using var terminal = new StringWriter();
        using var output = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
            Out = new AnsiConsoleOutput(terminal)
        });
        console.Profile.Width = 300;
        string[] args = [command, selection, "--solution", _manifest, "--env", "test"];
        if (json)
            args = [.. args, "--json"];

        var exit = await GantryHost.CreateBuilder(args)
            .DisableDefaultSshTransport()
            .AddTargetTransport(_ => _transport)
            .AddPipeline("render", build)
            .AddPipeline("healthy", () => PipelineBuilder.Build("healthy", _ => { }))
            .RunAsync(console, output);

        return (exit, terminal.ToString(), output.ToString());
    }

    private static void AssertDiagnostic((int ExitCode, string Terminal, string Json) run, string command,
        string selection, bool json, string code, string message)
    {
        Assert.Equal(1, run.ExitCode);
        var output = json ? run.Json : run.Terminal;
        Assert.DoesNotContain(SampleKey, output);
        Assert.DoesNotContain(SampleValue, output);
        Assert.DoesNotContain(SampleException, output);
        if (!json)
        {
            Assert.Empty(run.Json);
            Assert.Contains(code, output);
            Assert.Contains(message, output);
            if (selection == "--all")
                Assert.Contains("1 passed, 1 failed", output);
            return;
        }

        Assert.Empty(run.Terminal);
        using var summary = JsonDocument.Parse(output.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1]);
        var result = summary.RootElement;
        Assert.Equal("summary", result.GetProperty("type").GetString());
        Assert.Equal(command, result.GetProperty("phase").GetString());
        Assert.False(result.GetProperty("succeeded").GetBoolean());
        if (selection == "--all")
        {
            var results = result.GetProperty("results").EnumerateArray().ToArray();
            Assert.Equal(2, results.Length);
            var passed = Assert.Single(results, entry => entry.GetProperty("succeeded").GetBoolean());
            Assert.Equal("healthy", passed.GetProperty("pipeline").GetString());
            result = Assert.Single(results, entry => !entry.GetProperty("succeeded").GetBoolean());
            Assert.Equal("render", result.GetProperty("pipeline").GetString());
        }

        var diagnostic = Assert.Single(result.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal(code, diagnostic.GetProperty("code").GetString());
        Assert.Equal("error", diagnostic.GetProperty("severity").GetString());
        Assert.Contains(message, diagnostic.GetProperty("message").GetString());
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
