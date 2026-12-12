using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Gantry.Core.Model;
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
    private static readonly Diagnostic DotnetNotFound = new("LAUNCHER_DOTNET_NOT_FOUND", DiagnosticSeverity.Error,
        "Gantry could not find dotnet. Install the .NET 11 SDK on the controller to build the generated C# host. " +
        "Make sure dotnet is on PATH or set DOTNET_HOST_PATH to its executable.");
    private static readonly Diagnostic SdkQueryFailed = new("LAUNCHER_SDK_QUERY_FAILED", DiagnosticSeverity.Error,
        "The .NET SDK could not determine how to launch the solution host.");
    private static readonly Diagnostic BuildFailed = new("LAUNCHER_BUILD_FAILED", DiagnosticSeverity.Error,
        "The .NET SDK could not build the solution host.");

    public static Task<int> RunAsync(string[] args, HttpClient? nugetClient = null,
        IAnsiConsole? console = null, TextWriter? jsonOutput = null) =>
        Program.WithConsoleCancellationAsync(async token =>
        {
            if (args is ["--apply-staged-update", ..])
                return await WindowsUpdate.RunHelperAsync(args[1..], token);

            var output = jsonOutput ?? Console.Out;
            // Only pipeline commands launch a solution host.
            if (Environment.GetEnvironmentVariable(DelegatedVariable) != "1" &&
                args is [("check" or "list" or "plan" or "apply" or "show") and var command, ..] &&
                TryGetLaunchOptions(args, out var solution, out var json))
            {
                // Terminal Ctrl+C reaches both processes. Keep the launcher alive to return the child's exit code.
                var stopwatch = Stopwatch.StartNew();
                var (exitCode, failure) = await TryLaunchAsync(solution, args, UsesSavedPlan(args), token);
                if (failure is not null)
                {
                    if (failure.Error is { } error)
                        Console.Error.WriteLine($"Gantry launcher: {error}");
                    if (json)
                        new JsonEventRenderer(output).RenderFailure(command, failure.Diagnostic, stopwatch.Elapsed);
                    return failure.ExitCode;
                }
                if (exitCode is { } hostExitCode)
                    return hostExitCode;
            }
            var terminal = console ?? AnsiConsole.Console;
            return await Program.RunWithConfigurationAsync(args, config =>
            {
                if (UpdateCommand.InstalledVersion is { } version)
                    config.SetApplicationVersion(version);
                config.AddCommand<UpdateCommand>("update").WithDescription("Update to the latest stable Gantry release.");
                DiscoveryCommands.Configure(config, args, terminal, output);
                ScaffoldCommands.Configure(config, args, terminal, output, nugetClient);
                DiagnosticsCommands.Configure(config, args, terminal, output);
            }, console: terminal, jsonOutput: output, cancellationToken: token);
        });

    private static bool TryGetLaunchOptions(string[] args, out string? solution, out bool json)
    {
        solution = null;
        json = false;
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
            else if (argument == "--json")
            {
                json = index + 1 == args.Length || !bool.TryParse(args[index + 1], out var enabled) || enabled;
            }
            else if ((argument.StartsWith("--json=", StringComparison.Ordinal) ||
                      argument.StartsWith("--json:", StringComparison.Ordinal)) &&
                     bool.TryParse(argument["--json=".Length..], out var jsonValue))
            {
                json = jsonValue;
            }
        }
        return solution is null || !string.IsNullOrWhiteSpace(solution);
    }

    private static bool UsesSavedPlan(string[] args)
    {
        var option = args[0] switch
        {
            "plan" => "--out",
            "apply" => "--approved-plan",
            _ => null
        };
        return option is not null && args.Skip(1).TakeWhile(argument => argument != "--").Any(argument =>
            argument == option || argument.StartsWith(option + "=", StringComparison.Ordinal) ||
            argument.StartsWith(option + ":", StringComparison.Ordinal));
    }

    private static async Task<(int? ExitCode, LaunchFailure? Failure)> TryLaunchAsync(
        string? solution, string[] args, bool usesSavedPlan, CancellationToken cancellationToken)
    {
        Process child;
        try
        {
            var workingDirectory = Directory.GetCurrentDirectory();
            var manifest = CliContextResolver.FindSolution(solution, workingDirectory);
            if (manifest is null)
                return (null, null);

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
                    return (null, new LaunchFailure(new Diagnostic("LAUNCHER_MULTIPLE_HOSTS", DiagnosticSeverity.Error,
                        "The solution declares multiple launchable projects."),
                        $"'{manifest}' declares multiple launchable projects ({names}). Keep one executable project in the project list."));
                }

                var file = Path.Combine(solutionDirectory, "gantry.cs");
                host = projects.SingleOrDefault();
                if (host is null && declared.Length == 0 && File.Exists(file))
                    host = new ProjectEntry("gantry.cs", file, manifest, null);
            }

            if (host is null)
                return (null, null);
            if (!HasExtension(host.FullPath, ".csproj") && !HasExtension(host.FullPath, ".cs"))
                return (null, new LaunchFailure(new Diagnostic("LAUNCHER_HOST_INVALID", DiagnosticSeverity.Error,
                    "The solution host must be a .cs file or an executable .csproj."),
                    $"Host '{host.Declared}' must be a .cs file or an executable .csproj."));
            if (!File.Exists(host.FullPath))
                return (null, new LaunchFailure(new Diagnostic("LAUNCHER_HOST_MISSING", DiagnosticSeverity.Error,
                    "The declared solution host does not exist."), $"Host '{host.Declared}' does not exist."));

            var (assembly, failure) = await PrepareAssemblyAsync(host.FullPath, solutionDirectory, usesSavedPlan, cancellationToken);
            if (assembly is null)
                return (null, failure);

            cancellationToken.ThrowIfCancellationRequested();
            var start = Dotnet(workingDirectory, [assembly, .. args]);
            start.Environment[DelegatedVariable] = "1";
            child = StartDotnet(start);
        }
        catch (SolutionLoadException)
        {
            // The built-in command renders manifest errors in the requested output format.
            return (null, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (null, new LaunchFailure(new Diagnostic("RUN_CANCELLED", DiagnosticSeverity.Error,
                "Gantry cancelled the operation."), ExitCode: 130));
        }
        catch (DotnetNotFoundException)
        {
            return (null, new LaunchFailure(DotnetNotFound, DotnetNotFound.Message));
        }
        catch (Exception exception) when (IsLauncherException(exception))
        {
            return (null, new LaunchFailure(new Diagnostic("LAUNCHER_FAILED", DiagnosticSeverity.Error,
                "Gantry could not launch the solution host."), exception.Message));
        }

        using (child)
        {
            try
            {
                await child.WaitForExitAsync();
                return (child.ExitCode, null);
            }
            catch (Exception exception) when (IsLauncherException(exception))
            {
                Console.Error.WriteLine($"Gantry launcher: {exception.Message}");
                return (1, null);
            }
        }
    }

    private static async Task<(string? Assembly, LaunchFailure? Failure)> PrepareAssemblyAsync(
        string project, string solutionDirectory, bool usesSavedPlan, CancellationToken cancellationToken)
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
        var metadata = !usesSavedPlan && sameProject && cached!.Inputs.SequenceEqual(inputs) ? cached : null;
        if (metadata is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (target, failure) = await QueryAssemblyAsync(project, directory, fileBased);
            if (target is null)
                return (null, failure);
            metadata = new BuildMetadata(project, target, inputs, NeedsBuild: false);
        }

        var assembly = metadata.Assembly;
        var lastBuild = File.GetLastWriteTimeUtc(assembly);
        var cachedBuildInvalid = sameProject && (cached!.NeedsBuild || metadata != cached);
        // A reviewed plan must use current compiled inputs, including custom imports and project references.
        var needsBuild = usesSavedPlan || cachedBuildInvalid ||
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
            if (await BuildAsync(project, directory, fileBased, usesSavedPlan || cachedBuildInvalid) is { } failure)
                return (null, failure);
            if (!File.Exists(assembly))
                return (null, new LaunchFailure(BuildFailed,
                    $"The build of '{project}' did not produce '{assembly}'. Check the project's output settings."));
        }

        if (needsBuild || metadata != cached)
            WriteCache(cachePath, metadata with { NeedsBuild = false, Sources = sources });
        return (assembly, null);
    }

    private static async Task<(string? Assembly, LaunchFailure? Failure)> QueryAssemblyAsync(
        string project, string directory, bool fileBased)
    {
        try
        {
            // The SDK evaluates file-based apps through dotnet build, not dotnet msbuild.
            string[] queryArgs = fileBased
                ? ["build", project, "-nologo", "-p:PublishAot=false", "-getProperty:TargetPath,OutputType"]
                : ["msbuild", project, "-nologo", "-getProperty:TargetPath,OutputType"];
            var start = Dotnet(directory, queryArgs);
            start.RedirectStandardOutput = true;
            using var query = StartDotnet(start);
            var output = await query.StandardOutput.ReadToEndAsync();
            await query.WaitForExitAsync();
            if (query.ExitCode != 0)
            {
                Console.Error.Write(output);
                return (null, new LaunchFailure(SdkQueryFailed, ExitCode: query.ExitCode));
            }

            using var result = JsonDocument.Parse(output);
            var root = result.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Properties", out var properties) ||
                properties.ValueKind != JsonValueKind.Object ||
                !properties.TryGetProperty("TargetPath", out var targetPath) ||
                targetPath.ValueKind is not (JsonValueKind.String or JsonValueKind.Null) ||
                !properties.TryGetProperty("OutputType", out var outputType) ||
                outputType.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                return (null, new LaunchFailure(SdkQueryFailed, "The .NET SDK returned invalid project properties."));

            var target = targetPath.GetString();
            if (string.IsNullOrWhiteSpace(target) || outputType.GetString() is not ("Exe" or "WinExe"))
                return (null, new LaunchFailure(new Diagnostic("LAUNCHER_HOST_NOT_EXECUTABLE", DiagnosticSeverity.Error,
                    "The solution host must be an executable .NET project with one target framework."),
                    $"'{project}' must be an executable .NET project with one target framework."));
            return (Path.GetFullPath(target, directory), null);
        }
        catch (Exception exception) when (IsLauncherException(exception))
        {
            return (null, new LaunchFailure(SdkQueryFailed, exception.Message));
        }
    }

    private static async Task<LaunchFailure?> BuildAsync(
        string project, string directory, bool fileBased, bool noIncremental)
    {
        try
        {
            // Persistent build workers can keep the redirected output stream open after dotnet exits.
            string[] buildArgs = ["build", project, "--nologo", "-v", "quiet", "--disable-build-servers"];
            // The SDK can skip compilation when changed inputs have older timestamps than the DLL.
            if (fileBased || noIncremental)
                buildArgs = [.. buildArgs, "--no-incremental"];
            // File-based apps default to AOT publishing settings. Gantry runs the managed assembly.
            if (fileBased)
                buildArgs = [.. buildArgs, "-p:PublishAot=false", "-p:JsonSerializerIsReflectionEnabledByDefault=true"];
            var start = Dotnet(directory, buildArgs);
            start.RedirectStandardOutput = true;
            using var build = StartDotnet(start);
            using var stderr = Console.OpenStandardError();
            await build.StandardOutput.BaseStream.CopyToAsync(stderr);
            await build.WaitForExitAsync();
            return build.ExitCode == 0 ? null : new LaunchFailure(BuildFailed, ExitCode: build.ExitCode);
        }
        catch (Exception exception) when (IsLauncherException(exception))
        {
            return new LaunchFailure(BuildFailed, exception.Message);
        }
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

    private static Process StartDotnet(ProcessStartInfo start)
    {
        const int fileNotFound = 2; // ENOENT on Unix and ERROR_FILE_NOT_FOUND on Windows.
        const int windowsPathNotFound = 3;
        try
        {
            return Process.Start(start) ?? throw new IOException($"Could not start '{start.FileName}'.");
        }
        catch (Win32Exception exception) when (
            (exception.NativeErrorCode == fileNotFound ||
             (OperatingSystem.IsWindows() && exception.NativeErrorCode == windowsPathNotFound)) &&
            Directory.Exists(start.WorkingDirectory))
        {
            throw new DotnetNotFoundException(exception);
        }
    }

    private static bool IsLauncherException(Exception exception) => exception is IOException or UnauthorizedAccessException or
        Win32Exception or JsonException or ArgumentException or InvalidOperationException or NotSupportedException;

    private sealed class DotnetNotFoundException(Win32Exception innerException)
        : Exception(DotnetNotFound.Message, innerException);

    private sealed record LaunchFailure(Diagnostic Diagnostic, string? Error = null, int ExitCode = 1);
    private sealed record BuildInput(string Path, long LastWriteTicks, string? ContentHash);
    private sealed record BuildMetadata(string Project, string Assembly, BuildInput[] Inputs, bool NeedsBuild, BuildInput[]? Sources = null);
}
