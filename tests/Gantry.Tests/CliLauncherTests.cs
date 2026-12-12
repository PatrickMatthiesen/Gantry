using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace Gantry.Tests;

[Collection("CLI launcher builds")]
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

        var exit = await consumer.RunAsync(["list", "--json", "--solution", explicitManifest, "--test-exit"]);
        Assert.Equal(37, exit.ExitCode);
        Assert.Equal("""{"source":"test-host"}""", exit.Output.Trim());
        Assert.Equal(2, File.ReadAllLines(consumer.BuildLog).Length);

        var guarded = await consumer.RunAsync(["list", "--json", "--solution", explicitManifest], delegated: true);
        Assert.Equal(1, guarded.ExitCode);
        Assert.Contains("PROJECT_UNSUPPORTED", guarded.Output);
        Assert.Equal(2, File.ReadAllLines(consumer.BuildLog).Length);

        File.AppendAllText(consumer.ProgramPath, "\n#error LauncherTestBuildError\n");
        var failedBuild = await consumer.RunAsync(["check", "renamed-pipeline", "--explain", "--json",
            "--solution", explicitManifest]);
        Assert.Equal(1, failedBuild.ExitCode);
        AssertLauncherFailure(failedBuild, "check", "LAUNCHER_BUILD_FAILED");
        Assert.DoesNotContain("LauncherTestBuildError", failedBuild.Output);
        Assert.Contains("LauncherTestBuildError", failedBuild.Error);
    }

    [Fact]
    public async Task ReviewedPlansBindToTheActualLaunchedBuild()
    {
        using var consumer = new Consumer();
        consumer.WriteEnvironment("first");
        var artifact = Path.Combine(consumer.Root, "review.json");
        var marker = Path.Combine(consumer.Root, "apply-wrote");
        var source = $$"""
            using Gantry.Core.Dsl;
            using Gantry.Core.Ir;
            using Gantry.Core.Model;
            using Gantry.Engine.Testing;
            using Gantry.Host;

            var transport = new InMemoryTargetTransport();
            var target = transport.AddHost(new TargetHost("linux", "linux.example", TargetOs.Linux));
            target.BeforeFilePublication = (_, _) =>
            {
                File.WriteAllText({{JsonSerializer.Serialize(marker)}}, "published");
                return ValueTask.CompletedTask;
            };
            return await GantryHost.CreateBuilder(args)
                .DisableDefaultSshTransport()
                .AddTargetTransport(_ => transport)
                .AddPipeline("my-pipeline", () => PipelineBuilder.Build("my-pipeline", pipeline =>
                    pipeline.Scope(new AllTargets(), scope =>
                        scope.WriteFile(scope.Platform.Linux("/test.conf"), "desired\n"u8.ToArray(), name: "Write config"))))
                .RunAsync();
            """;
        File.WriteAllText(consumer.ProgramPath, source);
        var saved = await consumer.RunAsync(["plan", "my-pipeline", "--json", "--env", "dev", "--out", artifact]);
        Assert.True(saved.ExitCode == 0, saved.Output + saved.Error);
        Assert.False(File.Exists(marker));

        string[] apply = ["apply", "my-pipeline", "--json", "--env", "dev", "--approved-plan", artifact, "--yes"];
        var matching = await consumer.RunAsync(apply);
        Assert.True(matching.ExitCode == 0, matching.Output + matching.Error);
        Assert.Equal("published", File.ReadAllText(marker));
        File.Delete(marker);

        var timestamp = File.GetLastWriteTimeUtc(consumer.ProgramPath);
        File.WriteAllText(consumer.ProgramPath, source.Replace("desired", "changed", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(consumer.ProgramPath, timestamp);

        var drift = await consumer.RunAsync(apply);
        AssertLauncherFailure(drift, "apply", "PLAN_ARTIFACT_CONTEXT_MISMATCH");
        Assert.False(File.Exists(marker));
    }

    [Theory]
    [InlineData("--json")]
    [InlineData("--json=true")]
    public async Task ReportsMissingExplicitHostAsSafeJson(string jsonOption)
    {
        using var consumer = new Consumer();
        const string missingHost = "LauncherTestMissingHost.csproj";
        File.AppendAllText(consumer.ManifestPath, $"\nhost: {missingHost}\n");

        var result = await consumer.RunAsync(["show", "my-pipeline", jsonOption]);

        Assert.Equal(1, result.ExitCode);
        AssertLauncherFailure(result, "show", "LAUNCHER_HOST_MISSING");
        Assert.DoesNotContain(missingHost, result.Output);
        Assert.Contains(missingHost, result.Error);
    }

    [Fact]
    public async Task ReportsFailedSdkQueryAsSafeJson()
    {
        using var consumer = new Consumer();
        const string sdkMarker = "LauncherTestSdkQueryError";
        File.WriteAllText(consumer.ProjectPath, $"<Project><{sdkMarker}></Project>");

        var result = await consumer.RunAsync(["list", "--json"]);

        Assert.Equal(1, result.ExitCode);
        AssertLauncherFailure(result, "list", "LAUNCHER_SDK_QUERY_FAILED");
        Assert.DoesNotContain(sdkMarker, result.Output);
        Assert.Contains(sdkMarker, result.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportsMissingDotnetForFileBasedHost(bool json)
    {
        using var consumer = new Consumer();
        File.AppendAllText(consumer.ManifestPath, "\nhost: gantry.cs\n");
        File.WriteAllText(Path.Combine(consumer.Root, "gantry.cs"), "return 0;");
        var emptyPath = Directory.CreateDirectory(Path.Combine(consumer.Root, "empty-path")).FullName;

        var result = await RunFromAsync(consumer.Root, json ? ["list", "--json"] : ["list"], isolatedPath: emptyPath);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Install the .NET 11 SDK on the controller", result.Error);
        Assert.Contains("build the generated C# host", result.Error);
        Assert.Contains("PATH", result.Error);
        if (json)
        {
            AssertLauncherFailure(result, "list", "LAUNCHER_DOTNET_NOT_FOUND");
            Assert.Contains("Install the .NET 11 SDK on the controller", result.Output);
            Assert.DoesNotContain("empty-path", result.Output);
            Assert.DoesNotContain("gantry-launcher-", result.Output);
        }
        else
        {
            Assert.Empty(result.Output);
        }
    }

    [Fact]
    public async Task ReportsBuildDirectoryIoFailureAsSafeJson()
    {
        using var consumer = new Consumer();
        File.WriteAllText(Path.Combine(consumer.Root, "obj"), "blocks build directory creation");

        var result = await consumer.RunAsync(["list", "--json"]);

        Assert.Equal(1, result.ExitCode);
        AssertLauncherFailure(result, "list", "LAUNCHER_FAILED");
        Assert.DoesNotContain("gantry-launcher-", result.Output);
    }

    [Fact]
    public async Task LaunchesFileBasedHostWithNestedModulesAndRebuildsAfterSourceRestore()
    {
        var directory = Directory.CreateTempSubdirectory("gantry-file-launcher-");
        try
        {
            var root = directory.CreateSubdirectory("file consumer repo").FullName;
            var modules = Directory.CreateDirectory(Path.Combine(root, "modules", "adguard")).FullName;
            var project = Directory.CreateDirectory(Path.Combine(root, "projects", "example")).FullName;
            var envs = Directory.CreateDirectory(Path.Combine(project, "envs")).FullName;
            var environments = Directory.CreateDirectory(Path.Combine(root, "environments")).FullName;
            var manifest = Path.Combine(root, "gantry.solution.yaml");
            var entrypoint = Path.Combine(root, "gantry.cs");
            var reconciler = Path.Combine(modules, "Reconciler.cs");
            var pipeline = Path.Combine(project, "pipeline.cs");
            var home = Path.Combine(envs, "home.yaml");

            var host = Path.Combine(FindRepoRoot(), "src", "Gantry.Host", "Gantry.Host.csproj");
            File.WriteAllText(entrypoint, $$"""
                #!/usr/bin/env dotnet
                #:project {{host}}
                #:include modules/**/*.cs
                #:include projects/**/*.cs
                using Gantry.Host;

                return await GantryHost.CreateBuilder(args)
                    .AddPipeline(Words.Name, Example.Build, project: "example")
                    .RunAsync();
                """);
            File.WriteAllText(Path.Combine(modules, "Install.cs"),
                """static class Words { public const string Name = Reconciler.Name; }""");
            const string originalModule = """static class Reconciler { public const string Name = "example"; }""";
            File.WriteAllText(reconciler, originalModule);
            File.WriteAllText(pipeline, """
                using Gantry.Core.Dsl;
                using Gantry.Core.Ir;

                static class Example
                {
                    public static Pipeline Build() => PipelineBuilder.Build(Words.Name, pipeline =>
                        pipeline.Scope(new AllTargets(), scope =>
                            scope.ExecWrite(new ShellCommand("true"), name: "First step")));
                }
                """);
            File.WriteAllText(Path.Combine(root, "NuGet.Config"), """
                <configuration><packageSources><clear /></packageSources></configuration>
                """);
            File.WriteAllText(manifest, """
                name: file-app
                projects: [example]
                defaultEnvironment: home
                defaults: { baseOnly: baseline, greeting: from-solution }
                """);
            File.WriteAllText(Path.Combine(environments, "home.yaml"), """
                protected: true
                defaultUser: gantry
                defaultElevate: true
                inputs: { envOnly: global, greeting: from-environment }
                """);
            File.WriteAllText(Path.Combine(environments, "lab.yaml"), "inputs: { envOnly: lab }");
            File.WriteAllText(Path.Combine(project, "config.yaml"), """
                inputs: { shared: value, greeting: from-project }
                """);
            WriteHome("first");

            var list = await RunFromAsync(project, ["list", "--json"]);
            AssertSuccess(list);
            using (var listed = JsonDocument.Parse(list.Output))
                Assert.Equal("example", listed.RootElement.GetProperty("pipelines")[0].GetString());

            var cache = Path.Combine(root, "obj", "gantry-launcher.cache");
            var assembly = AssemblyFromCache();
            var builtAt = File.GetLastWriteTimeUtc(assembly);
            var cachedAt = File.GetLastWriteTimeUtc(cache);

            await CheckProvenance("first");
            WriteHome("second");
            File.AppendAllText(manifest, "\nhost: gantry.cs\n");
            await CheckProvenance("second");
            await AssertStep("First step");
            Assert.Equal(builtAt, File.GetLastWriteTimeUtc(assembly));
            Assert.Equal(cachedAt, File.GetLastWriteTimeUtc(cache));

            File.WriteAllText(pipeline, File.ReadAllText(pipeline).Replace("First step", "Changed step"));
            await AssertStep("Changed step");
            Assert.True(File.GetLastWriteTimeUtc(assembly) > builtAt);
            builtAt = File.GetLastWriteTimeUtc(assembly);

            File.WriteAllText(reconciler, originalModule.Replace("example", "renamed"));
            var editedAt = File.GetLastWriteTimeUtc(reconciler);
            await AssertStep("Changed step", "renamed");
            Assert.True(File.GetLastWriteTimeUtc(assembly) > builtAt);
            builtAt = File.GetLastWriteTimeUtc(assembly);

            File.WriteAllText(reconciler, originalModule);
            // Preserve the cached timestamp to require content-based invalidation.
            File.SetLastWriteTimeUtc(reconciler, editedAt);
            Assert.Equal(editedAt, File.GetLastWriteTimeUtc(reconciler));
            Assert.True(editedAt < builtAt);
            await AssertStep("Changed step");
            Assert.True(File.GetLastWriteTimeUtc(assembly) > builtAt);

            File.WriteAllText(entrypoint, File.ReadAllText(entrypoint).Replace("Words.Name, Example.Build", """ "registered", Example.Build """));
            var renamed = await RunFromAsync(project, ["list", "--json"]);
            AssertSuccess(renamed);
            using var registered = JsonDocument.Parse(renamed.Output);
            Assert.Equal("registered", registered.RootElement.GetProperty("pipelines")[0].GetString());
            Assert.Empty(Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories));

            void WriteHome(string greeting) => File.WriteAllText(home, $$"""
                inputs: { greeting: {{greeting}} }
                sshProxies: { jump: { kind: proxyJump, host: jump.home.test } }
                defaultProxy: jump
                targets:
                  - id: linux
                    address: linux.home.test
                    os: linux
                    variables:
                      tier: web
                """);

            string AssemblyFromCache()
            {
                using var metadata = JsonDocument.Parse(File.ReadAllText(cache));
                return metadata.RootElement.GetProperty("Assembly").GetString()!;
            }

            async Task CheckProvenance(string expected)
            {
                var result = await RunFromAsync(project, ["check", "example", "--target", "*.home.test", "--explain", "--json"]);
                AssertSuccess(result);
                using var response = JsonDocument.Parse(result.Output);
                var summary = response.RootElement;
                Assert.Equal("home", summary.GetProperty("environment").GetString());
                Assert.Equal("inferred from '*.home.test'", summary.GetProperty("environmentResolution").GetString());
                AssertOrigin("baseOnly", "solutionDefaults", manifest, 4);
                AssertOrigin("envOnly", "environment", Path.Combine(environments, "home.yaml"), 4);
                AssertOrigin("shared", "project", Path.Combine(project, "config.yaml"), 1);
                Assert.Equal(expected, AssertOrigin("greeting", "projectEnv", home, 1).GetProperty("displayValue").GetString());
                AssertOrigin("tier", "projectEnv", home, 9);
                AssertOrigin("jump", "projectEnv", home, 2);
                AssertOrigin("proxy", "projectEnv", home, 3);

                JsonElement AssertOrigin(string key, string layer, string file, int line)
                {
                    var value = Assert.Single(summary.GetProperty("provenance").EnumerateArray(),
                        entry => entry.GetProperty("key").GetString() == key);
                    var origin = value.GetProperty("origin");
                    Assert.Equal(layer, origin.GetProperty("layer").GetString());
                    Assert.Equal(file, origin.GetProperty("filePath").GetString());
                    Assert.Equal(line, origin.GetProperty("line").GetInt32());
                    return value;
                }
            }

            async Task AssertStep(string expected, string name = "example")
            {
                var result = await RunFromAsync(project, ["show", name, "--json"]);
                AssertSuccess(result);
                using var response = JsonDocument.Parse(result.Output);
                var summary = response.RootElement;
                Assert.Equal(name, summary.GetProperty("pipeline").GetString());
                Assert.Equal(expected, summary.GetProperty("tree")[0].GetProperty("body")[0].GetProperty("name").GetString());
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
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

    private static void AssertSuccess(CommandResult result) =>
        Assert.True(result.ExitCode == 0, $"Exit code {result.ExitCode}\n{result.Error}\n{result.Output}");

    private static void AssertLauncherFailure(CommandResult result, string phase, string code)
    {
        var line = Assert.Single(result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        using var document = JsonDocument.Parse(line);
        var summary = document.RootElement;
        Assert.Equal(1, summary.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("summary", summary.GetProperty("type").GetString());
        Assert.Equal(phase, summary.GetProperty("phase").GetString());
        Assert.False(summary.GetProperty("succeeded").GetBoolean());
        var diagnostic = Assert.Single(summary.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("error", diagnostic.GetProperty("severity").GetString());
        Assert.Equal(code, diagnostic.GetProperty("code").GetString());
    }

    private static void AssertProvenance(CommandResult result, string expected)
    {
        AssertSuccess(result);
        using var output = JsonDocument.Parse(result.Output);
        var entry = Assert.Single(output.RootElement.GetProperty("provenance").EnumerateArray(),
            value => value.GetProperty("key").GetString() == "greeting");
        Assert.Equal(expected, entry.GetProperty("displayValue").GetString());
        Assert.Equal("environment", entry.GetProperty("origin").GetProperty("layer").GetString());
    }

    internal sealed record CommandResult(int ExitCode, string Output, string Error);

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
            {
                Console.WriteLine("{\"source\":\"test-host\"}");
                return 37;
            }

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

        public Task<CommandResult> RunAsync(string[] args, bool delegated = false) =>
            RunFromAsync(_workingDirectory, args, delegated);

        public void Dispose() => _temporary.Delete(recursive: true);
    }

    internal static async Task<CommandResult> RunFromAsync(string workingDirectory, string[] args, bool delegated = false,
        string? isolatedPath = null)
    {
        var launcher = Path.GetFullPath("gantry.dll", AppContext.BaseDirectory);
        Assert.True(File.Exists(launcher), $"Could not find {launcher}.");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment.Remove("GANTRY_ENV");
        start.Environment.Remove("GANTRY_CLI_DELEGATED");
        start.Environment["NuGetAudit"] = "false";
        start.Environment["GITHUB_ACTIONS"] = "true";
        if (delegated)
            start.Environment["GANTRY_CLI_DELEGATED"] = "1";
        if (isolatedPath is null)
        {
            start.ArgumentList.Add(launcher);
        }
        else
        {
            // Start the apphost so dotnet is not in the child's executable directory or on its PATH.
            start.FileName = Path.GetFullPath(OperatingSystem.IsWindows() ? "gantry.exe" : "gantry", AppContext.BaseDirectory);
            start.Environment["PATH"] = isolatedPath;
            start.Environment.Remove("DOTNET_HOST_PATH");
            // The runtime directory is shared/Microsoft.NETCore.App/<version> under the .NET root.
            var dotnetRoot = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory()).Parent!.Parent!.Parent!.FullName;
            start.Environment["DOTNET_ROOT"] = dotnetRoot;
        }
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

    internal static string FindRepoRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Gantry.slnx")))
                return directory.FullName;
        }
        throw new DirectoryNotFoundException("Could not find the Gantry checkout.");
    }
}
