using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace Gantry.Tests;

public sealed class CliLauncherTests
{
    [Fact]
    public async Task LaunchesExternalPipelineAndRebuildsOnlyWhenNeeded()
    {
        using var consumer = new Consumer();
        consumer.WriteEnvironment("first");

        var first = await consumer.RunAsync(["check", "my-pipeline", "--explain", "--json"]);
        AssertProvenance(first, "first");
        var builtAt = File.GetLastWriteTimeUtc(consumer.Assembly);
        Assert.Single(File.ReadAllLines(consumer.BuildLog));

        consumer.WriteEnvironment("second");
        var explicitManifest = consumer.RenameManifest("custom solution.yml");
        var second = await consumer.RunAsync(["check", "my-pipeline", "--explain", "--json",
            "--solution", explicitManifest]);
        AssertProvenance(second, "second");
        Assert.Equal(builtAt, File.GetLastWriteTimeUtc(consumer.Assembly));
        Assert.Single(File.ReadAllLines(consumer.BuildLog));

        consumer.WriteProgram("renamed-pipeline");
        var third = await consumer.RunAsync(["check", "renamed-pipeline", "--explain", "--json",
            $"--solution={explicitManifest}"]);
        AssertProvenance(third, "second");
        Assert.True(File.GetLastWriteTimeUtc(consumer.Assembly) > builtAt);
        Assert.Equal(2, File.ReadAllLines(consumer.BuildLog).Length);

        var exit = await consumer.RunAsync(["list", "--solution", explicitManifest, "--test-exit"]);
        Assert.Equal(37, exit.ExitCode);
        Assert.Equal(2, File.ReadAllLines(consumer.BuildLog).Length);

        var guarded = await consumer.RunAsync(["list", "--json", "--solution", explicitManifest], delegated: true);
        Assert.Equal(1, guarded.ExitCode);
        Assert.Contains("PROJECT_UNSUPPORTED", guarded.Output);
        Assert.Equal(2, File.ReadAllLines(consumer.BuildLog).Length);

        File.AppendAllText(consumer.ProgramPath, "\n#error LauncherTestBuildError\n");
        var failedBuild = await consumer.RunAsync(["check", "renamed-pipeline", "--explain", "--json",
            "--solution", explicitManifest]);
        Assert.Equal(1, failedBuild.ExitCode);
        Assert.Empty(failedBuild.Output);
        Assert.Contains("LauncherTestBuildError", failedBuild.Error);
    }

    [Fact]
    public async Task ReportsMultipleProjectsWithoutBuildingEither()
    {
        using var consumer = new Consumer();
        File.Copy(consumer.ProjectPath, Path.Combine(consumer.Root, "Other.csproj"));
        File.WriteAllText(consumer.ManifestPath, """
            name: external
            pipelineProjects: [Consumer.csproj, Other.csproj]
            """);

        var result = await consumer.RunAsync(["list"]);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Keep one executable project", result.Error);
        Assert.Contains("Consumer.csproj", result.Error);
        Assert.Contains("Other.csproj", result.Error);
        Assert.False(File.Exists(consumer.BuildLog));
    }

    private static void AssertProvenance(CommandResult result, string expected)
    {
        Assert.True(result.ExitCode == 0, $"Exit code {result.ExitCode}\n{result.Error}\n{result.Output}");
        using var output = JsonDocument.Parse(result.Output);
        var entry = Assert.Single(output.RootElement.GetProperty("provenance").EnumerateArray(),
            value => value.GetProperty("key").GetString() == "greeting");
        Assert.Equal(expected, entry.GetProperty("displayValue").GetString());
        Assert.Equal("environment", entry.GetProperty("origin").GetProperty("layer").GetString());
    }

    private sealed record CommandResult(int ExitCode, string Output, string Error);

    private sealed class Consumer : IDisposable
    {
        private readonly DirectoryInfo _temporary = Directory.CreateTempSubdirectory("gantry-launcher-");
        private readonly string _workingDirectory;

        public string Root { get; }
        public string ManifestPath => Path.Combine(Root, "gantry.solution.yml");
        public string ProgramPath => Path.Combine(Root, "pipelines", "Program.cs");
        public string ProjectPath => Path.Combine(Root, "Consumer.csproj");
        public string Assembly => Path.Combine(Root, "bin", "Debug", "net11.0", "External.Pipelines.dll");
        public string BuildLog => Path.Combine(Root, "obj", "builds.log");

        public Consumer()
        {
            Root = _temporary.CreateSubdirectory("consumer repo").FullName;
            _workingDirectory = Directory.CreateDirectory(Path.Combine(Root, "nested dir")).FullName;
            Directory.CreateDirectory(Path.GetDirectoryName(ProgramPath)!);
            var host = Path.Combine(FindRepoRoot(), "src", "Gantry.Host", "Gantry.Host.csproj");
            new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement("PropertyGroup",
                    new XElement("OutputType", "Exe"),
                    new XElement("TargetFramework", "net11.0"),
                    new XElement("ImplicitUsings", "enable"),
                    new XElement("Nullable", "enable")),
                new XElement("ItemGroup", new XElement("ProjectReference", new XAttribute("Include", host))),
                new XElement("Target", new XAttribute("Name", "RecordLauncherBuild"), new XAttribute("BeforeTargets", "Build"),
                    new XElement("WriteLinesToFile", new XAttribute("File", "$(MSBuildProjectDirectory)/obj/builds.log"),
                        new XAttribute("Lines", "build")))).Save(ProjectPath);
            File.WriteAllText(Path.Combine(_temporary.FullName, "Directory.Build.props"), """
                <Project><PropertyGroup><AssemblyName>External.Pipelines</AssemblyName></PropertyGroup></Project>
                """);
            File.WriteAllText(Path.Combine(Root, "NuGet.Config"), """
                <configuration><packageSources><clear /></packageSources></configuration>
                """);
            File.WriteAllText(ManifestPath, """
                name: external
                projects: [Consumer.csproj]
                """);
            WriteProgram("my-pipeline");
        }

        public void WriteEnvironment(string greeting) => File.WriteAllText(Path.Combine(Root, "env.yaml"), $$"""
            name: dev
            inputs: { greeting: {{greeting}} }
            targets: [{ id: linux, address: linux.example, os: linux }]
            """);

        public void WriteProgram(string pipeline) => File.WriteAllText(ProgramPath, $$"""
            using Gantry.Core.Dsl;
            using Gantry.Core.Ir;
            using Gantry.Host;

            if (Environment.GetEnvironmentVariable("GANTRY_CLI_DELEGATED") != "1")
                return 41;
            if (args.Contains("--test-exit"))
                return 37;

            return await GantryHost.CreateBuilder(args)
                .AddPipeline("{{pipeline}}", inputs => PipelineBuilder.Build("{{pipeline}}", pipeline =>
                    pipeline.Scope(new AllTargets(), scope =>
                        scope.ExecWrite(new ShellCommand($"echo {new PipelineInputs(inputs).Get("greeting", "default")}")))))
                .RunAsync();
            """);

        public string RenameManifest(string name)
        {
            var destination = Path.Combine(Root, name);
            File.Move(ManifestPath, destination);
            return Path.GetRelativePath(_workingDirectory, destination);
        }

        public async Task<CommandResult> RunAsync(string[] args, bool delegated = false)
        {
            var launcher = Path.GetFullPath("gantry.dll", AppContext.BaseDirectory);
            Assert.True(File.Exists(launcher), $"Could not find {launcher}.");
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = _workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            start.Environment.Remove("GANTRY_ENV");
            start.Environment.Remove("GANTRY_CLI_DELEGATED");
            start.Environment["NuGetAudit"] = "false";
            if (delegated)
                start.Environment["GANTRY_CLI_DELEGATED"] = "1";
            start.ArgumentList.Add(launcher);
            foreach (var argument in args)
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                return new CommandResult(process.ExitCode, await output, await error);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw new TimeoutException($"Gantry timed out.\n{await error}\n{await output}");
            }
        }

        private static string FindRepoRoot()
        {
            for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "Gantry.slnx")))
                    return directory.FullName;
            }
            throw new DirectoryNotFoundException("Could not find the Gantry checkout.");
        }

        public void Dispose() => _temporary.Delete(recursive: true);
    }
}
