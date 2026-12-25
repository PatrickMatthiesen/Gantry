using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Gantry.Cli;
using Xunit;
using static Gantry.Tests.CliLauncherTests;

namespace Gantry.Tests;

public sealed class TemplateBundleTests
{
    private const string Version = "2.3.4-preview.1";
    private const string ArchiveName = $"gantry-templates-{Version}.zip";

    [Fact]
    public async Task DownloadsMatchingReleaseAndReusesVerifiedCacheOffline()
    {
        using var fixture = new Fixture();
        var nginx = ScaffoldProjectTemplates.Select(ScaffoldProjectTemplates.CSharp, ["nginx"]);
        var loaded = Assert.Single(await fixture.Bundles.LoadAsync(Version, nginx, default));
        Assert.Equal(File.ReadAllText(SourcePath("nginx", "pipeline.cs")), loaded.Content.Pipeline);
        Assert.Equal(File.ReadAllText(SourcePath("nginx", "config.yaml")), loaded.Content.Config);
        Assert.Equal(File.ReadAllText(SourcePath("nginx", "target.yaml")), loaded.Content.Target);
        Assert.Equal(
            [
                $"https://github.com/PatrickMatthiesen/Gantry/releases/download/v{Version}/SHA256SUMS.txt",
                $"https://github.com/PatrickMatthiesen/Gantry/releases/download/v{Version}/{ArchiveName}"
            ],
            fixture.Downloads.Requests.Select(uri => uri.AbsoluteUri));
        Assert.True(File.Exists(fixture.CachePath));

        fixture.Downloads.Available = false;
        var docker = ScaffoldProjectTemplates.Select(ScaffoldProjectTemplates.CSharp, ["docker"]);
        loaded = Assert.Single(await fixture.Bundles.LoadAsync(Version, docker, default));
        Assert.Equal(File.ReadAllText(SourcePath("docker", "pipeline.cs")), loaded.Content.Pipeline);
        Assert.Equal(2, fixture.Downloads.Requests.Count);
    }

    [Fact]
    public async Task RepairsCorruptCacheOnDemand()
    {
        using var fixture = new Fixture();
        var path = await fixture.Bundles.UpdateAsync(Version, default);
        var original = File.ReadAllBytes(path);
        var corrupt = original.ToArray();
        corrupt[^1] ^= 0x01;
        File.WriteAllBytes(path, corrupt);

        var selection = ScaffoldProjectTemplates.Select(ScaffoldProjectTemplates.CSharp, ["nginx"]);
        Assert.Single(await fixture.Bundles.LoadAsync(Version, selection, default));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(4, fixture.Downloads.Requests.Count);
    }

    [Fact]
    public async Task FailedRefreshLeavesLastVerifiedBundleAvailable()
    {
        using var fixture = new Fixture();
        var path = await fixture.Bundles.UpdateAsync(Version, default);
        var original = File.ReadAllBytes(path);
        fixture.Downloads.Checksum = new string('0', 64);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Bundles.UpdateAsync(Version, default));

        Assert.Contains("SHA-256 checksum mismatch", error.Message);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Theory]
    [InlineData("unexpected")]
    [InlineData("duplicate")]
    [InlineData("missing")]
    [InlineData("symlink")]
    [InlineData("oversized")]
    public async Task RejectsInvalidArchiveBeforeCreatingCache(string change)
    {
        using var fixture = new Fixture();
        fixture.Downloads.Archive = CreateArchive(change);

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Bundles.UpdateAsync(Version, default));

        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.CachePath)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsCacheLinks(bool directoryLink)
    {
        if (OperatingSystem.IsWindows())
            return;

        using var fixture = new Fixture();
        var cache = Path.GetDirectoryName(fixture.CachePath)!;
        var unrelated = Path.Combine(fixture.Root, "unrelated");
        Directory.CreateDirectory(unrelated);
        if (directoryLink)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            Directory.CreateSymbolicLink(cache, unrelated);
        }
        else
        {
            Directory.CreateDirectory(cache);
            File.CreateSymbolicLink(fixture.CachePath, Path.Combine(unrelated, "missing.bundle"));
        }

        await Assert.ThrowsAsync<IOException>(() => fixture.Bundles.UpdateAsync(Version, default));
        Assert.Empty(fixture.Downloads.Requests);
        Assert.Empty(Directory.GetFileSystemEntries(unrelated));
    }

    private static string SourcePath(string template, string file) =>
        Path.Combine(FindRepoRoot(), "templates", template, file);

    private static byte[] CreateArchive(string? change = null)
    {
        const string alteredEntry = "nginx/pipeline.cs";
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var template in ScaffoldProjectTemplates.Catalog)
            {
                var name = template.Info.Name;
                foreach (var file in new[] { "pipeline.cs", "config.yaml", "target.yaml" })
                {
                    var path = $"{name}/{file}";
                    if (path == alteredEntry && change == "missing")
                        continue;
                    if (path == alteredEntry && change == "oversized")
                    {
                        using var data = zip.CreateEntry(path).Open();
                        data.Write(new byte[128 * 1024 + 1]);
                        continue;
                    }

                    var entry = zip.CreateEntryFromFile(SourcePath(name, file), path);
                    if (path == alteredEntry && change == "symlink")
                        entry.ExternalAttributes = 0xA000 << 16;
                }
            }

            if (change == "duplicate")
                zip.CreateEntryFromFile(SourcePath("nginx", "pipeline.cs"), alteredEntry);
            if (change == "unexpected")
                zip.CreateEntryFromFile(SourcePath("nginx", "pipeline.cs"), "../outside.cs");
        }
        return stream.ToArray();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _temporary = Directory.CreateTempSubdirectory("gantry-bundle-");
        private readonly HttpClient _client;

        public Fixture()
        {
            _client = new HttpClient(Downloads);
            Bundles = new TemplateBundle(_client, Root, Root);
        }

        public DownloadHandler Downloads { get; } = new();
        public TemplateBundle Bundles { get; }
        public string Root => _temporary.FullName;
        public string CachePath => Path.Combine(Root, ".gantry", "templates", $"v{Version}.bundle");

        public void Dispose()
        {
            _client.Dispose();
            _temporary.Delete(recursive: true);
        }
    }

    private sealed class DownloadHandler : HttpMessageHandler
    {
        public byte[] Archive { get; set; } = CreateArchive();
        public string? Checksum { get; set; }
        public bool Available { get; set; } = true;
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.True(Available, "An offline template load made a release request.");
            var uri = request.RequestUri!;
            Requests.Add(uri);
            var content = uri.Segments[^1] switch
            {
                "SHA256SUMS.txt" => (HttpContent)new StringContent(
                    $"{Checksum ?? Convert.ToHexString(SHA256.HashData(Archive))}  {ArchiveName}\n"),
                ArchiveName => new ByteArrayContent(Archive),
                _ => throw new InvalidOperationException($"Unexpected request for '{uri}'.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
