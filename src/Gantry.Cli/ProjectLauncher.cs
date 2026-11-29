using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Gantry.Engine;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Gantry.Cli;

internal static class ProjectLauncher
{
    private const string DelegatedVariable = "GANTRY_CLI_DELEGATED";
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly string[] BuildInputNames =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json"];

    public static Task<int> RunAsync(string[] args, HttpClient? nugetClient = null,
        IAnsiConsole? console = null, TextWriter? jsonOutput = null) =>
        Program.WithConsoleCancellationAsync(async token =>
        {
            if (args is ["--apply-staged-update", ..])
                return await WindowsUpdate.RunHelperAsync(args[1..], token);

            // Only pipeline commands launch a solution host.
            if (Environment.GetEnvironmentVariable(DelegatedVariable) != "1" &&
                args is ["check" or "list" or "plan" or "apply" or "show", ..] &&
                TryGetSolutionOption(args, out var solution))
            {
                // Terminal Ctrl+C reaches both processes. Keep the launcher alive to return the child's exit code.
                if (await TryLaunchAsync(solution, args, token) is { } exitCode)
                    return exitCode;
            }
            var terminal = console ?? AnsiConsole.Console;
            var output = jsonOutput ?? Console.Out;
            return await Program.RunWithConfigurationAsync(args, config =>
            {
                if (UpdateCommand.InstalledVersion is { } version)
                    config.SetApplicationVersion(version);
                config.AddCommand<UpdateCommand>("update").WithDescription("Update to the latest stable Gantry release.");
                ScaffoldCommands.Configure(config, args, terminal, output, nugetClient);
            }, console: terminal, jsonOutput: output, cancellationToken: token);
        });

    private static bool TryGetSolutionOption(string[] args, out string? solution)
    {
        solution = null;
        for (var index = 1; index < args.Length && args[index] != "--"; index++)
        {
            var argument = args[index];
            if (argument is "--help" or "-h" or "-?" or "--version")
                return false;
            if (argument == "--solution")
            {
                if (solution is not null || index + 1 == args.Length || args[index + 1].StartsWith('-'))
                    return false;
                solution = args[++index];
            }
            else if (argument.StartsWith("--solution=", StringComparison.Ordinal))
            {
                if (solution is not null)
                    return false;
                solution = argument["--solution=".Length..];
            }
        }
        return solution is null || !string.IsNullOrWhiteSpace(solution);
    }

    private static async Task<int?> TryLaunchAsync(string? solution, string[] args, CancellationToken cancellationToken)
    {
        try
        {
            var workingDirectory = Directory.GetCurrentDirectory();
            var manifest = CliContextResolver.FindSolution(solution, workingDirectory);
            if (manifest is null)
                return null;

            var (host, entries) = new SolutionLoader().LoadLaunchEntries(manifest);
            var solutionDirectory = Directory.Exists(manifest) ? manifest : Path.GetDirectoryName(manifest)!;
            if (host is null)
            {
                var declared = entries.Where(project => HasExtension(project.FullPath, ".csproj")).ToArray();
                var projects = declared.Where(project =>
                        File.Exists(project.FullPath) && !CommandRuntime.DeclaresHomelabRegistry(project.FullPath))
                    .DistinctBy(project => project.FullPath, PathComparer)
                    .ToArray();
                if (projects.Length > 1)
                {
                    var names = string.Join(", ", projects.Select(project => $"'{project.Declared}'"));
                    return Fail($"'{manifest}' declares multiple launchable projects ({names}). Keep one executable project in the project list.");
                }

                var file = Path.Combine(solutionDirectory, "gantry.cs");
                host = projects.SingleOrDefault();
                if (host is null && declared.Length == 0 && File.Exists(file))
                    host = new ProjectEntry("gantry.cs", file, manifest, null);
            }

            if (host is null)
                return null;
            if (!HasExtension(host.FullPath, ".csproj") && !HasExtension(host.FullPath, ".cs"))
                return Fail($"Host '{host.Declared}' must be a .cs file or an executable .csproj.");
            if (!File.Exists(host.FullPath))
                return Fail($"Host '{host.Declared}' does not exist.");

            var (assembly, buildExitCode) = await PrepareAssemblyAsync(host.FullPath, solutionDirectory, cancellationToken);
            if (assembly is null)
                return buildExitCode;

            cancellationToken.ThrowIfCancellationRequested();
            var start = Dotnet(workingDirectory, [assembly, .. args]);
            start.Environment[DelegatedVariable] = "1";
            using var child = Start(start);
            await child.WaitForExitAsync();
            return child.ExitCode;
        }
        catch (SolutionLoadException)
        {
            // The built-in command renders manifest errors in the requested output format.
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            Win32Exception or JsonException or ArgumentException)
        {
            return Fail(exception.Message);
        }
    }

    private static async Task<(string? Assembly, int ExitCode)> PrepareAssemblyAsync(
        string project, string solutionDirectory, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(project)!;
        var fileBased = HasExtension(project, ".cs");
        var obj = Directory.CreateDirectory(Path.Combine(directory, "obj")).FullName;
        var cachePath = Path.Combine(obj, "gantry-launcher.cache");
        // Only one launcher can check and update the build output at a time.
        using var buildLock = await AcquireBuildLockAsync(cachePath + ".lock", cancellationToken);
        var inputs = GetBuildInputs(project, directory).ToArray();
        var sources = fileBased
            ? FileBasedSources(directory, solutionDirectory)
                .Distinct(PathComparer).Order(PathComparer).Select(BuildInputForFile).ToArray()
            : [];
        var cached = ReadCache(cachePath);
        var sameProject = cached is { Assembly.Length: > 0, Inputs: not null } &&
            PathComparer.Equals(cached.Project, project);
        var metadata = sameProject && cached!.Inputs.SequenceEqual(inputs) ? cached : null;
        if (metadata is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The SDK evaluates file-based apps through dotnet build, not dotnet msbuild.
            string[] queryArgs = fileBased
                ? ["build", project, "-nologo", "-p:PublishAot=false", "-getProperty:TargetPath,OutputType"]
                : ["msbuild", project, "-nologo", "-getProperty:TargetPath,OutputType"];
            var start = Dotnet(directory, queryArgs);
            start.RedirectStandardOutput = true;
            using var query = Start(start);
            var output = await query.StandardOutput.ReadToEndAsync();
            await query.WaitForExitAsync();
            if (query.ExitCode != 0)
            {
                Console.Error.Write(output);
                return (null, query.ExitCode);
            }
            using var result = JsonDocument.Parse(output);
            var properties = result.RootElement.GetProperty("Properties");
            var target = properties.GetProperty("TargetPath").GetString();
            var outputType = properties.GetProperty("OutputType").GetString();
            if (string.IsNullOrWhiteSpace(target) || outputType is not ("Exe" or "WinExe"))
                return (null, Fail($"'{project}' must be an executable .NET project with one target framework."));
            metadata = new BuildMetadata(project, Path.GetFullPath(target, directory), inputs, NeedsBuild: false);
        }

        var assembly = metadata.Assembly;
        var lastBuild = File.GetLastWriteTimeUtc(assembly);
        var cachedBuildInvalid = sameProject && (cached!.NeedsBuild || metadata != cached);
        var needsBuild = cachedBuildInvalid ||
            !File.Exists(assembly) ||
            inputs.Any(input => input.LastWriteTicks > lastBuild.Ticks) ||
            (fileBased
                ? !sameProject || cached!.Sources is null || !cached.Sources.SequenceEqual(sources)
                : SourceFiles(directory).Any(file => File.GetLastWriteTimeUtc(file) > lastBuild));
        if (needsBuild)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A failed build can leave a new DLL without all of its dependencies.
            WriteCache(cachePath, metadata with { NeedsBuild = true, Sources = sources });
            // Persistent build workers can keep the redirected output stream open after dotnet exits.
            string[] buildArgs = ["build", project, "--nologo", "-v", "quiet", "--disable-build-servers"];
            // The SDK can skip compilation when changed inputs have older timestamps than the DLL.
            if (fileBased || cachedBuildInvalid)
                buildArgs = [.. buildArgs, "--no-incremental"];
            // File-based apps default to AOT publishing settings. Gantry runs the managed assembly.
            if (fileBased)
                buildArgs = [.. buildArgs, "-p:PublishAot=false", "-p:JsonSerializerIsReflectionEnabledByDefault=true"];
            var start = Dotnet(directory, buildArgs);
            start.RedirectStandardOutput = true;
            using var build = Start(start);
            using var stderr = Console.OpenStandardError();
            await build.StandardOutput.BaseStream.CopyToAsync(stderr);
            await build.WaitForExitAsync();
            if (build.ExitCode != 0)
                return (null, build.ExitCode);
            if (!File.Exists(assembly))
                return (null, Fail($"The build of '{project}' did not produce '{assembly}'. Check the project's output settings."));
        }

        if (needsBuild || metadata != cached)
            WriteCache(cachePath, metadata with { NeedsBuild = false, Sources = sources });
        return (assembly, 0);
    }

    private static bool HasExtension(string path, string extension) =>
        Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase);

    private static BuildInput BuildInputForFile(string file)
    {
        using var stream = File.OpenRead(file);
        return new BuildInput(file, File.GetLastWriteTimeUtc(file).Ticks, Convert.ToHexString(SHA256.HashData(stream)));
    }

    private static IEnumerable<string> FileBasedSources(string directory, string solutionDirectory)
    {
        foreach (var file in SourceFiles(directory, includeBuildFiles: true))
            yield return file;
        if (!PathComparer.Equals(directory, solutionDirectory))
        {
            foreach (var name in new[] { "modules", "projects" })
            {
                var path = Path.Combine(solutionDirectory, name);
                if (Directory.Exists(path))
                {
                    foreach (var file in SourceFiles(path, includeBuildFiles: true))
                        yield return file;
                }
            }
        }
    }

    private static IEnumerable<BuildInput> GetBuildInputs(string project, string directory)
    {
        yield return BuildInputForFile(project);
        for (DirectoryInfo? parent = new(directory); parent is not null; parent = parent.Parent)
        {
            foreach (var name in BuildInputNames)
            {
                var path = Path.Combine(parent.FullName, name);
                if (File.Exists(path))
                    yield return BuildInputForFile(path);
            }
        }
    }

    private static IEnumerable<string> SourceFiles(string directory, bool includeBuildFiles = false)
    {
        foreach (var file in Directory.EnumerateFiles(directory, includeBuildFiles ? "*" : "*.cs"))
        {
            if (!includeBuildFiles || HasExtension(file, ".cs") || HasExtension(file, ".csproj") ||
                BuildInputNames.Contains(Path.GetFileName(file), PathComparer))
                yield return file;
        }

        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var child in Directory.EnumerateDirectories(directory, "*", options))
        {
            var name = Path.GetFileName(child);
            if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("obj", StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var file in SourceFiles(child, includeBuildFiles))
                yield return file;
        }
    }

    private static BuildMetadata? ReadCache(string cachePath)
    {
        try
        {
            return File.Exists(cachePath) ? JsonSerializer.Deserialize<BuildMetadata>(File.ReadAllText(cachePath)) : null;
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            return null;
        }
    }

    private static void WriteCache(string cachePath, BuildMetadata metadata)
    {
        var temporary = cachePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(metadata));
        File.Move(temporary, cachePath, overwrite: true);
    }

    private static async Task<FileStream> AcquireBuildLockAsync(string path, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (timer.Elapsed < TimeSpan.FromSeconds(30))
            {
                await Task.Delay(100, cancellationToken);
            }
        }
    }

    private static ProcessStartInfo Dotnet(string workingDirectory, string[] args)
    {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        var start = new ProcessStartInfo(string.IsNullOrEmpty(dotnet) ? "dotnet" : dotnet)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false
        };
        foreach (var argument in args)
            start.ArgumentList.Add(argument);
        return start;
    }

    private static Process Start(ProcessStartInfo start) =>
        Process.Start(start) ?? throw new IOException($"Could not start '{start.FileName}'.");

    private static int Fail(string message)
    {
        Console.Error.WriteLine($"Gantry launcher: {message}");
        return 1;
    }

    private sealed record BuildInput(string Path, long LastWriteTicks, string? ContentHash);
    private sealed record BuildMetadata(string Project, string Assembly, BuildInput[] Inputs, bool NeedsBuild, BuildInput[]? Sources = null);
}
