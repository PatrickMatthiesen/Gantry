using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Gantry.Cli;
using Gantry.Cli.Pipelines;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Secrets;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

public sealed class EndToEndIntegrationTests
{
    [Fact]
    public async Task HomelabChecksPlansAndConvergesAcrossBothPlatforms()
    {
        using var fixture = new HomelabFixture();
        string[] options = ["--solution", fixture.Solution, "--json"];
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

        var first = await Run("apply", [.. pipeline, "--yes"]);
        var changes = Steps(first).Where(step => step.GetProperty("outcome").GetString() == "changed").ToArray();
        Assert.Equal(new[] { "admin01", "dns01" },
            changes.Select(step => step.GetProperty("targetId").GetString()).Distinct().Order().ToArray());
        Assert.Equal(6, changes.Length);

        var second = await Run("apply", [.. pipeline, "--yes"]);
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
            var exit = await Program.RunAsync([command, .. arguments], fixture.Factory, console, output);
            var ndjson = output.ToString();
            Assert.True(exit == expectedExitCode, $"Unexpected exit code {exit} for {command}.\n{ndjson}\n{terminal}");
            Assert.Empty(terminal.ToString());
            Assert.DoesNotContain(HomelabFixture.Secret, ndjson);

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

    private sealed class HomelabFixture : IDisposable
    {
        public const string Secret = "gantry-test-metrics-token";
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("gantry-homelab-");

        public HomelabFixture()
        {
            var sample = FindSample();
            foreach (var source in Directory.EnumerateFiles(sample, "*.yaml", SearchOption.AllDirectories))
            {
                var destination = Path.GetFullPath(Path.Combine(_directory.FullName, Path.GetRelativePath(sample, source)));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination);
            }

            Solution = Path.GetFullPath(Path.Combine(_directory.FullName, SolutionLoader.DefaultFileName));
            File.WriteAllText(Solution, File.ReadAllText(Solution)
                .Replace("../../src/Gantry.Cli/Gantry.Cli.csproj", "Pipelines.csproj", StringComparison.Ordinal));
            File.WriteAllText(Path.Combine(_directory.FullName, "Pipelines.csproj"),
                "<Project><PropertyGroup><GantryPipelineRegistry>homelab</GantryPipelineRegistry></PropertyGroup></Project>");
            var linux = Artifact(TargetOs.Linux);
            var windows = Artifact(TargetOs.Windows);
            File.WriteAllText(Path.Combine(_directory.FullName, "projects", "metrics", "config.yaml"), $"""
                inputs:
                  metricsLinuxSha256: "{Convert.ToHexString(SHA256.HashData(linux))}"
                  metricsWindowsSha256: "{Convert.ToHexString(SHA256.HashData(windows))}"
                """);

            var transport = new InMemoryTargetTransport();
            var environment = new SolutionLoader().Load(Solution).Environments.Single(env => env.Name == "home");
            foreach (var target in environment.ProjectConfigs["metrics"].Targets)
            {
                var host = transport.AddHost(target);
                host.ThrowOnUnhandledCommand = true;
                if (target.Os == TargetOs.Linux)
                {
                    host.Services["metrics-agent"] = ServiceState.Running;
                    host.Artifacts[MetricsServicePipeline.DefaultLinux.Source] = linux;
                }
                else
                {
                    host.Services["MetricsAgent"] = ServiceState.Running;
                    host.Artifacts[MetricsServicePipeline.DefaultWindows.Source] = windows;
                }
            }

            var provider = new InMemorySecretProvider("homelab-vault",
                new Dictionary<string, string> { ["metrics-agent-config"] = Secret });
            Factory = new InMemoryServiceFactory(transport, new CompositeSecretResolver([provider]));
        }

        public string Solution { get; }
        public InMemoryServiceFactory Factory { get; }

        private static byte[] Artifact(TargetOs os)
        {
            using var output = new MemoryStream();
            if (os == TargetOs.Windows)
            {
                using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
                using var file = zip.CreateEntry("metrics.txt").Open();
                file.Write("Test metrics artifact"u8);
            }
            else
            {
                using var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true);
                using var tar = new TarWriter(gzip, TarEntryFormat.Ustar, leaveOpen: true);
                using var file = new MemoryStream("Test metrics artifact"u8.ToArray());
                tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "metrics.txt") { DataStream = file });
            }
            return output.ToArray();
        }

        private static string FindSample()
        {
            for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                var sample = Path.GetFullPath(Path.Combine(directory.FullName, "samples", "homelab"));
                if (File.Exists(Path.Combine(sample, SolutionLoader.DefaultFileName)))
                    return sample;
            }
            throw new FileNotFoundException("Could not locate the homelab sample solution.");
        }

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
