using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Spectre.Console.Cli;

namespace Gantry.Cli;

internal sealed class UpdateCommand : AsyncCommand
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static string? InstalledVersion =>
        typeof(UpdateCommand).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];

    public override async Task<int> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
    {
        string? stagedPath = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var assembly = typeof(UpdateCommand).Assembly;
            if (!assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .Any(attribute => attribute is { Key: "GantryStandaloneRelease", Value: "true" }))
                return Fail(GetToolUpdateGuidance() ??
                    "This build cannot self-update. Use your installation method for updates, or use a Gantry release installer.");

            var rid = GetReleaseRid();
            if (rid is null)
                return Fail("Self-update supports Linux x64, macOS arm64 and Windows x64.");

            var destination = GetDestination();
            if (destination is null)
                return Fail("Self-update requires the executable at the Gantry installer's default path. " +
                    "For a manually placed executable, download and verify the latest release archive and replace it yourself.");

            var versionMatch = Regex.Match(InstalledVersion ?? "",
                @"\A(?<core>(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*))" +
                @"(?<preview>-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z");
            if (!versionMatch.Success || !Version.TryParse(versionMatch.Groups["core"].Value, out var current))
                return Fail("Could not determine the installed Gantry release version.");

            var preview = versionMatch.Groups["preview"];
            var currentLabel = $"{current}{preview.Value}";
            using var updateLock = OpenUpdateLock(destination + ".update.lock");
            if (OperatingSystem.IsWindows())
                WindowsUpdate.CleanPreviousUpdates(destination);
            var originalHash = await ReadExecutableHashAsync(destination, cancellationToken);
            if (!OperatingSystem.IsWindows())
            {
                // A running Unix process can outlive a replacement of its executable.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                var installed = await Process.RunAndCaptureTextAsync(destination, ["--version"], deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                if (installed.ExitStatus.ExitCode != 0 || installed.StandardOutput.Trim() != currentLabel)
                    return Fail("The installed executable no longer matches this process. Run the installed Gantry again.");
            }
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            var releases = new UpdateReleaseClient(http);
            var latest = await releases.GetLatestVersionAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (latest < current)
            {
                Console.WriteLine($"Gantry {currentLabel} is newer than the latest stable release ({latest}).");
                return 0;
            }
            if (latest == current && !preview.Success)
            {
                Console.WriteLine($"Gantry {currentLabel} is already up to date.");
                return 0;
            }

            stagedPath = Path.Combine(Path.GetDirectoryName(destination)!, $".gantry-update-{Guid.NewGuid():N}.staged");
            Console.WriteLine($"Downloading Gantry {latest} for {rid}...");
            var hasTemplateBundle = await releases.StageAsync(latest, rid, stagedPath, cancellationToken);
            if (!PathComparer.Equals(GetDestination(), destination))
                return Fail("The installed executable changed during the update. Run 'gantry update' again.");
            var installedHash = await ReadExecutableHashAsync(destination, cancellationToken);
            if (!CryptographicOperations.FixedTimeEquals(originalHash, installedHash))
                return Fail("The installed executable changed during the update. Run 'gantry update' again.");

            cancellationToken.ThrowIfCancellationRequested();
            if (OperatingSystem.IsWindows())
            {
                await WindowsUpdate.ScheduleAsync(destination, stagedPath, originalHash, latest, hasTemplateBundle,
                    updateLock, cancellationToken);
                stagedPath = null;
                Console.WriteLine($"Scheduled Gantry {latest} to install after this command exits.");
            }
            else
            {
                File.SetUnixFileMode(stagedPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                File.Move(stagedPath, destination, overwrite: true);
                stagedPath = null;
                Console.WriteLine($"Updated Gantry from {currentLabel} to {latest}.");
                if (hasTemplateBundle)
                    await TryWarmTemplateCacheAsync(destination, cancellationToken);
            }
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 130;
        }
        catch (OperationCanceledException)
        {
            return Fail("The update timed out.");
        }
        catch (WindowsUpdate.HandoffUnconfirmedException exception)
        {
            stagedPath = null;
            return Fail(exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            HttpRequestException or InvalidDataException or Win32Exception or ArgumentException)
        {
            return Fail(exception.Message);
        }
        finally
        {
            if (stagedPath is not null)
            {
                try
                {
                    File.Delete(stagedPath);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Gantry update: Could not remove '{stagedPath}': {exception.Message}");
                }
            }
        }
    }

    private static string? GetReleaseRid() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 when OperatingSystem.IsLinux() => "linux-x64",
        Architecture.X64 when OperatingSystem.IsWindows() => "win-x64",
        Architecture.Arm64 when OperatingSystem.IsMacOS() => "osx-arm64",
        _ => null
    };

    private static string? GetDestination()
    {
        var running = Environment.ProcessPath;
        if (running is null || !Path.IsPathFullyQualified(running))
            return null;

        var home = Environment.GetEnvironmentVariable("HOME");
        string? installed;
        try
        {
            installed = OperatingSystem.IsWindows() ? WindowsUpdate.GetInstalledPath() :
                home is not null && Path.IsPathFullyQualified(home)
                    ? Path.GetFullPath(Path.Combine(home, ".gantry", "bin", "gantry"))
                    : null;
        }
        catch (Exception exception) when (exception is DirectoryNotFoundException or FileNotFoundException)
        {
            return null;
        }
        if (installed is null)
            return null;
        if (!IsRegularExecutable(installed))
            return null;

        var canonicalInstalled = ResolveParentLinks(new FileInfo(installed));
        var runningFile = new FileInfo(running);
        var canonicalRunning = ResolveParentLinks(runningFile.ResolveLinkTarget(returnFinalTarget: true) ?? runningFile);
        if (!PathComparer.Equals(canonicalInstalled, canonicalRunning))
            return null;

        return canonicalInstalled;
    }

    internal static string ResolveParentLinks(FileSystemInfo entry) => entry switch
    {
        DirectoryInfo { Parent: { } parent } directory =>
            (directory.ResolveLinkTarget(returnFinalTarget: true) is DirectoryInfo target
                ? ResolveParentLinks(target)
                : Path.Combine(ResolveParentLinks(parent), directory.Name)),
        FileInfo { Directory: { } directory } file => Path.Combine(ResolveParentLinks(directory), file.Name),
        _ => entry.FullName
    };

    private static bool IsRegularExecutable(string path)
    {
        var info = new FileInfo(path);
        return info.Exists &&
            (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
            info.Length > 0;
    }

    private static async Task<byte[]> ReadExecutableHashAsync(string path, CancellationToken cancellationToken)
    {
        if (!IsRegularExecutable(path))
            throw new IOException($"Expected a regular Gantry executable at '{path}'.");
        await using var stream = File.OpenRead(path);
        return await SHA256.HashDataAsync(stream, cancellationToken);
    }

    private static FileStream OpenUpdateLock(string path)
    {
        if (new FileInfo(path).LinkTarget is not null)
            throw new IOException($"The update lock at '{path}' is a symbolic link.");
        try
        {
            // Keep the lock file so concurrent processes always lock the same file.
            return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception)
        {
            throw new IOException($"Could not acquire the update lock at '{path}': {exception.Message}", exception);
        }
    }

    private static string? GetToolUpdateGuidance()
    {
        var runtime = new DirectoryInfo(AppContext.BaseDirectory);
        var tools = runtime.Parent?.Parent;
        if (tools is not { Name: "tools", Parent.Parent: { } package } ||
            !package.Name.Equals("Gantry.Cli", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(runtime.FullName, "DotnetToolSettings.xml")))
            return null;

        var store = package.Parent?.Parent?.Parent;
        if (store is not { Name: ".store", Parent: { } toolDirectory })
            return "Update this local .NET tool with 'dotnet tool update Gantry.Cli' from its manifest directory.";

        var cliHome = Environment.GetEnvironmentVariable("DOTNET_CLI_HOME");
        if (string.IsNullOrEmpty(cliHome))
            cliHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (Path.IsPathFullyQualified(cliHome))
        {
            var globalTools = new DirectoryInfo(Path.Combine(cliHome, ".dotnet", "tools"));
            if (globalTools.Exists &&
                PathComparer.Equals(ResolveParentLinks(globalTools), ResolveParentLinks(toolDirectory)))
                return "Update this global .NET tool with 'dotnet tool update -g Gantry.Cli'.";
        }

        return $"Update this .NET tool with 'dotnet tool update Gantry.Cli --tool-path <directory>' using '{toolDirectory.FullName}' as the directory.";
    }

    internal static async Task<bool> TryWarmTemplateCacheAsync(string executable, CancellationToken cancellationToken,
        TextWriter? stderr = null, TimeSpan? timeout = null)
    {
        var warningWriter = stderr ?? Console.Error;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));
            var result = await Process.RunAndCaptureTextAsync(executable, ["templates", "update"], deadline.Token);
            if (result.ExitStatus.ExitCode == 0)
                return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception or
            InvalidOperationException or OperationCanceledException)
        {
            // Template caching is best effort after the executable update has succeeded.
        }

        warningWriter.WriteLine("Gantry update: Could not cache project templates. Retry with 'gantry templates update'.");
        return false;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine($"Gantry update: {message}");
        return 1;
    }
}
