using System.Diagnostics;
using System.Text.Json;
using Gantry.Cli;
using Gantry.Cli.Pipelines;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

public sealed class EndToEndIntegrationTests
{
    [Fact]
    public async Task HomelabDemoChecksPlansAndConvergesAcrossBothPlatforms()
    {
        var solution = FindSample();
        string[] options = ["--solution", solution, "--demo", "--json"];
        string[] pipeline = [.. options, "--env", "home", "--pipeline", MetricsServicePipeline.Name];

        var started = Stopwatch.GetTimestamp();
        var check = await Run("check", pipeline);
        var elapsed = Stopwatch.GetElapsedTime(started);
        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"Offline check took {elapsed}.");
        Assert.Empty(Assert.Single(check).GetProperty("diagnostics").EnumerateArray());

        var list = Assert.Single(await Run("list", options));
        var environments = list.GetProperty("environments").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Contains("home", environments);
        Assert.Contains("lab", environments);
        Assert.Contains(list.GetProperty("pipelines").EnumerateArray(),
            entry => entry.GetString() == MetricsServicePipeline.Name);

        var plan = await Run("plan", pipeline);
        Assert.Contains(plan[..^1], item => item.GetProperty("kind").GetString() == "stepCompleted");
        Assert.Contains(Steps(plan), item => item.GetProperty("disposition").GetString() == "change");

        var skippedPlan = await Run("plan", [.. pipeline, "--skip-secrets"]);
        Assert.Equal(2, Steps(skippedPlan).Count(item =>
            item.GetProperty("disposition").GetString() == "deferred" &&
            item.TryGetProperty("summary", out var summary) &&
            summary.GetString() == "Unknown. Secret resolution was skipped."));

        var first = await Run("apply", pipeline);
        var changes = Steps(first).Where(step => step.GetProperty("outcome").GetString() == "changed").ToArray();
        Assert.Equal(new[] { "admin01", "dns01" },
            changes.Select(step => step.GetProperty("targetId").GetString()).Distinct().Order().ToArray());
        Assert.Equal(6, changes.Length);

        var second = await Run("apply", pipeline);
        Assert.Equal(6, Steps(second).Length);
        Assert.All(Steps(second), step => Assert.Equal("unchanged", step.GetProperty("outcome").GetString()));

        var rejected = Assert.Single(await Run("apply", [.. pipeline, "--skip-secrets"], expectedExitCode: 1));
        Assert.Equal("CLI_ARGUMENTS_INVALID", rejected.GetProperty("diagnostics")[0].GetProperty("code").GetString());

        async Task<JsonElement[]> Run(string command, string[] arguments, int expectedExitCode = 0)
        {
            using var output = new StringWriter();
            using var terminal = new StringWriter();
            var console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
                Out = new AnsiConsoleOutput(terminal),
                Interactive = InteractionSupport.No
            });
            var exit = await Program.RunAsync([command, .. arguments], console: console, jsonOutput: output);
            var ndjson = output.ToString();
            Assert.True(exit == expectedExitCode, $"Unexpected exit code {exit} for {command}.\n{ndjson}\n{terminal}");
            Assert.Empty(terminal.ToString());
            Assert.DoesNotContain("gantry-demo-metrics-token", ndjson);

            var records = ndjson.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
            {
                using var document = JsonDocument.Parse(line);
                return document.RootElement.Clone();
            }).ToArray();
            Assert.All(records, record => Assert.Equal(1, record.GetProperty("schemaVersion").GetInt32()));
            Assert.Equal("summary", records[^1].GetProperty("type").GetString());
            Assert.Equal(command, records[^1].GetProperty("phase").GetString());
            Assert.Equal(expectedExitCode == 0, records[^1].GetProperty("succeeded").GetBoolean());
            return records;
        }
    }

    private static JsonElement[] Steps(JsonElement[] records) => records[^1].GetProperty("steps").EnumerateArray().ToArray();

    private static string FindSample()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "samples", "homelab", "gantry.solution.yaml");
            if (File.Exists(path))
                return path;
        }
        throw new FileNotFoundException("Could not locate the homelab sample solution.");
    }
}
