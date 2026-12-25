using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gantry.Cli;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

public sealed class CliUpdateTests : IDisposable
{
    private const string LatestReleaseUrl = "https://api.github.com/repos/PatrickMatthiesen/Gantry/releases/latest";
    private const string PinnedReleaseUrl = "https://github.com/PatrickMatthiesen/Gantry/releases/download/v1.2.3";
    private static readonly Version ReleaseVersion = new(1, 2, 3);
    private static readonly byte[] Executable = [1, 42, 0, 255];
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("gantry-cli-update-");

    private string StagedPath => Path.Combine(_directory.FullName, "gantry.staged");

    [Theory]
    [InlineData("osx-arm64", "gantry-1.2.3-osx-arm64.tar.gz")]
    [InlineData("linux-x64", "gantry-1.2.3-linux-x64.tar.gz")]
    [InlineData("win-x64", "gantry-1.2.3-win-x64.zip")]
    public async Task StagesTheVerifiedExecutableFromThePinnedRelease(string rid, string asset)
    {
        using var handler = new ReleaseHandler();
        handler.Responses.Add(LatestReleaseUrl, """{"tag_name":"v1.2.3","draft":false,"prerelease":false}"""u8.ToArray());
        SeedArchive(handler, asset, rid == "win-x64" ? ZipArchiveBytes() : TarArchiveBytes());
        using var http = new HttpClient(handler);
        var client = new UpdateReleaseClient(http);

        var version = await client.GetLatestVersionAsync(CancellationToken.None);
        Assert.Equal(ReleaseVersion, version);
        Assert.False(await client.StageAsync(version, rid, StagedPath, CancellationToken.None));

        Assert.Equal(Executable, await File.ReadAllBytesAsync(StagedPath));
        Assert.Equal(StagedPath, Assert.Single(Directory.GetFiles(_directory.FullName, "*", SearchOption.AllDirectories)));
        Assert.Empty(handler.Responses);
    }

    [Theory]
    [InlineData("v1.2.3", true, false)]
    [InlineData("v1.2.3", false, true)]
    [InlineData("v1.2.3-rc.1", false, false)]
    public async Task RejectsUnstableLatestReleases(string tag, bool draft, bool prerelease)
    {
        using var handler = new ReleaseHandler();
        handler.Responses.Add(LatestReleaseUrl, JsonSerializer.SerializeToUtf8Bytes(new { tag_name = tag, draft, prerelease }));
        using var http = new HttpClient(handler);
        var client = new UpdateReleaseClient(http);

        await Assert.ThrowsAsync<InvalidDataException>(() => client.GetLatestVersionAsync(CancellationToken.None));
        Assert.Empty(handler.Responses);
    }

    [Fact]
    public async Task RefusesToStageAnArchiveWithTheWrongChecksum()
    {
        using var handler = new ReleaseHandler();
        SeedArchive(handler, "gantry-1.2.3-osx-arm64.tar.gz", TarArchiveBytes(), new string('0', 64));
        using var http = new HttpClient(handler);
        var client = new UpdateReleaseClient(http);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.StageAsync(ReleaseVersion, "osx-arm64", StagedPath, CancellationToken.None));

        Assert.Contains("checksum mismatch", error.Message);
        Assert.Empty(_directory.EnumerateFileSystemInfos());
        Assert.Empty(handler.Responses);
    }

    [Fact]
    public async Task RejectsDuplicateChecksumsBeforeDownloadingTheArchive()
    {
        const string asset = "gantry-1.2.3-win-x64.zip";
        var line = $"{new string('0', 64)}  {asset}\n";
        using var handler = new ReleaseHandler();
        handler.Responses.Add($"{PinnedReleaseUrl}/SHA256SUMS.txt", Encoding.UTF8.GetBytes(line + line));
        using var http = new HttpClient(handler);
        var client = new UpdateReleaseClient(http);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.StageAsync(ReleaseVersion, "win-x64", StagedPath, CancellationToken.None));

        Assert.Contains("exactly one valid SHA-256 checksum", error.Message);
        Assert.Empty(_directory.EnumerateFileSystemInfos());
        Assert.Empty(handler.Responses);
    }

    [Theory]
    [InlineData("osx-arm64", "gantry-1.2.3-osx-arm64.tar.gz")]
    [InlineData("win-x64", "gantry-1.2.3-win-x64.zip")]
    public async Task RejectsDuplicateExecutableEntries(string rid, string asset)
    {
        using var handler = new ReleaseHandler();
        SeedArchive(handler, asset, rid == "win-x64" ? ZipArchiveBytes(duplicate: true) : TarArchiveBytes(duplicate: true));
        using var http = new HttpClient(handler);
        var client = new UpdateReleaseClient(http);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.StageAsync(ReleaseVersion, rid, StagedPath, CancellationToken.None));

        Assert.Contains("exactly one regular", error.Message);
        Assert.Empty(handler.Responses);
    }

    [Theory]
    [InlineData("linux-x64", "gantry-1.2.3-linux-x64.tar.gz")]
    [InlineData("win-x64", "gantry-1.2.3-win-x64.zip")]
    public async Task RejectsAnExecutableSymlink(string rid, string asset)
    {
        using var handler = new ReleaseHandler();
        SeedArchive(handler, asset, rid == "win-x64" ? ZipArchiveBytes(symlink: true) : TarArchiveBytes(symlink: true));
        using var http = new HttpClient(handler);
        var client = new UpdateReleaseClient(http);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.StageAsync(ReleaseVersion, rid, StagedPath, CancellationToken.None));

        Assert.Contains("exactly one regular", error.Message);
        Assert.Empty(_directory.EnumerateFileSystemInfos());
        Assert.Empty(handler.Responses);
    }

    [Fact]
    public async Task UpdateHelpIsOnlyAvailableInTheLauncher()
    {
        var result = await RunLauncherAsync("update", "--help");
        Assert.True(result.ExitStatus.ExitCode == 0, result.StandardError);
        var help = Regex.Replace(result.StandardOutput, @"\x1b\[[0-9;]*m", "");
        Assert.Contains("gantry update", help);

        using var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(writer)
        });
        Assert.Equal(0, await Gantry.Host.Program.RunAsync(["--help"], console: console));
        Assert.Contains("check", writer.ToString());
        Assert.DoesNotContain("update", writer.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task VersionReportsTheInstalledAssemblyVersion()
    {
        var metadata = typeof(CliEntryPoint).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        Assert.NotNull(metadata);
        var expectedVersion = metadata.InformationalVersion.Split('+')[0];
        Assert.NotEmpty(expectedVersion);

        var result = await RunLauncherAsync("--version");

        Assert.True(result.ExitStatus.ExitCode == 0, result.StandardError);
        Assert.Equal(expectedVersion, result.StandardOutput.Trim());
    }

    [Fact]
    public async Task StageReportsWhenReleaseIncludesATemplateBundle()
    {
        const string asset = "gantry-1.2.3-linux-x64.tar.gz";
        using var handler = new ReleaseHandler();
        SeedArchive(handler, asset, TarArchiveBytes(), includeTemplateChecksum: true);
        using var http = new HttpClient(handler);
        var client = new UpdateReleaseClient(http);

        Assert.True(await client.StageAsync(ReleaseVersion, "linux-x64", StagedPath, CancellationToken.None));
        Assert.Equal(Executable, await File.ReadAllBytesAsync(StagedPath));
        Assert.Empty(handler.Responses);
    }

    [Theory]
    [InlineData("not-a-sha256  gantry-templates-1.2.3.zip\n")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  gantry-templates-1.2.3.zip\nbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb  gantry-templates-1.2.3.zip\n")]
    public async Task StageStillSucceedsWhenOptionalTemplateChecksumIsMalformedOrDuplicate(string templateLines)
    {
        const string asset = "gantry-1.2.3-linux-x64.tar.gz";
        var archive = TarArchiveBytes();
        var checksum = Convert.ToHexStringLower(SHA256.HashData(archive));
        using var handler = new ReleaseHandler();
        handler.Responses.Add($"{PinnedReleaseUrl}/SHA256SUMS.txt",
            Encoding.UTF8.GetBytes($"{templateLines}{checksum}  {asset}\n"));
        handler.Responses.Add($"{PinnedReleaseUrl}/{asset}", archive);
        using var http = new HttpClient(handler);
        var client = new UpdateReleaseClient(http);

        Assert.False(await client.StageAsync(ReleaseVersion, "linux-x64", StagedPath, CancellationToken.None));
        Assert.Equal(Executable, await File.ReadAllBytesAsync(StagedPath));
        Assert.Empty(handler.Responses);
    }

    [Fact]
    public async Task WindowsHelperRejectsInvalidTemplateFlagArgument()
    {
        var id = Guid.NewGuid().ToString("N");
        var hash = new string('a', 64);

        var result = await RunLauncherAsync("--apply-staged-update",
            $".gantry-update-helper-{id}.exe", $".gantry-update-{id}.staged", "1", "1", hash, hash, "1.2.3", "yes");

        Assert.NotEqual(0, result.ExitStatus.ExitCode);
        Assert.Contains("Invalid Windows update helper arguments.", result.StandardError);
    }

    [Fact]
    public async Task TryWarmTemplateCacheInvokesTemplatesUpdateAndTreatsFailureAsWarning()
    {
        using var missingError = new StringWriter();
        var missingPath = Path.Combine(_directory.FullName, "missing-gantry");
        Assert.False(await UpdateCommand.TryWarmTemplateCacheAsync(missingPath, CancellationToken.None, missingError));
        Assert.Contains("gantry templates update", missingError.ToString());

        if (OperatingSystem.IsWindows())
            return;

        var argsPath = Path.Combine(_directory.FullName, "args.txt");
        var okScript = Path.Combine(_directory.FullName, "gantry-ok");
        await File.WriteAllTextAsync(okScript, $"#!/usr/bin/env sh\nprintf '%s\\n' \"$*\" > '{argsPath}'\n");
        File.SetUnixFileMode(okScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var okError = new StringWriter();

        Assert.True(await UpdateCommand.TryWarmTemplateCacheAsync(okScript, CancellationToken.None, okError));
        Assert.Empty(okError.ToString());
        Assert.Equal("templates update", (await File.ReadAllTextAsync(argsPath)).Trim());

        var failScript = Path.Combine(_directory.FullName, "gantry-fail");
        await File.WriteAllTextAsync(failScript, "#!/usr/bin/env sh\nexit 1\n");
        File.SetUnixFileMode(failScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var failError = new StringWriter();

        Assert.False(await UpdateCommand.TryWarmTemplateCacheAsync(failScript, CancellationToken.None, failError));
        Assert.Contains("gantry templates update", failError.ToString());
    }

    [Fact]
    public async Task MalformedWindowsHelperInvocationLeavesTheStageUntouched()
    {
        await File.WriteAllBytesAsync(StagedPath, Executable);

        var result = await RunLauncherAsync("--apply-staged-update", "invalid-helper.exe", StagedPath);

        Assert.NotEqual(0, result.ExitStatus.ExitCode);
        Assert.Contains("Invalid Windows update helper arguments.", result.StandardError);
        Assert.Equal(StagedPath, Assert.Single(_directory.EnumerateFileSystemInfos()).FullName);
        Assert.Equal(Executable, await File.ReadAllBytesAsync(StagedPath));
    }

    private async Task<ProcessTextOutput> RunLauncherAsync(params string[] args)
    {
        var launcher = Path.Combine(AppContext.BaseDirectory, "gantry.dll");
        Assert.True(File.Exists(launcher), $"Could not find {launcher}.");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = _directory.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { launcher }
        };
        foreach (var argument in args)
            start.ArgumentList.Add(argument);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await Process.RunAndCaptureTextAsync(start, timeout.Token);
        timeout.Token.ThrowIfCancellationRequested();
        return result;
    }

    private static void SeedArchive(ReleaseHandler handler, string asset, byte[] archive, string? checksum = null,
        bool includeTemplateChecksum = false)
    {
        checksum ??= Convert.ToHexStringLower(SHA256.HashData(archive));
        var templateLine = includeTemplateChecksum ? $"{new string('a', 64)}  gantry-templates-1.2.3.zip\n" : "";
        handler.Responses.Add($"{PinnedReleaseUrl}/SHA256SUMS.txt",
            Encoding.UTF8.GetBytes($"{new string('0', 64)}  other.zip\n{templateLine}{checksum}  {asset}\n"));
        handler.Responses.Add($"{PinnedReleaseUrl}/{asset}", archive);
    }

    private static byte[] TarArchiveBytes(bool duplicate = false, bool symlink = false)
    {
        using var bytes = new MemoryStream();
        using (var gzip = new GZipStream(bytes, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Gnu, leaveOpen: true))
        {
            Write("LICENSE", [2]);
            Write("nested/gantry", [3]);
            if (symlink)
                tar.WriteEntry(new GnuTarEntry(TarEntryType.SymbolicLink, "gantry") { LinkName = "LICENSE" });
            else
                Write("gantry", Executable);
            if (duplicate)
                Write("gantry", [4]);

            void Write(string name, byte[] data)
            {
                using var contents = new MemoryStream(data);
                tar.WriteEntry(new GnuTarEntry(TarEntryType.RegularFile, name) { DataStream = contents });
            }
        }
        return bytes.ToArray();
    }

    private static byte[] ZipArchiveBytes(bool duplicate = false, bool symlink = false)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write("LICENSE", [2]);
            Write("nested/gantry.exe", [3]);
            var executable = Write("gantry.exe", symlink ? "LICENSE"u8 : Executable);
            if (symlink)
                executable.ExternalAttributes = 0xA000 << 16; // Unix symbolic link file type.
            if (duplicate)
                Write("gantry.exe", [4]);

            ZipArchiveEntry Write(string name, ReadOnlySpan<byte> data)
            {
                var entry = zip.CreateEntry(name);
                using var contents = entry.Open();
                contents.Write(data);
                return entry;
            }
        }
        return bytes.ToArray();
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class ReleaseHandler : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Responses { get; } = new(StringComparer.Ordinal);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.True(Responses.Remove(request.RequestUri!.AbsoluteUri, out var content),
                $"Unexpected request to {request.RequestUri}.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });
        }
    }
}
