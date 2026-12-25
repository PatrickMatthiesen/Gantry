using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Gantry.Cli;

internal sealed record TemplateContent(string Pipeline, string Config, string Target);
internal sealed record ResolvedProjectTemplate(ProjectTemplate Definition, TemplateContent Content);

internal sealed class TemplateBundle(HttpClient? http, string? userHome = null, string? applicationDirectory = null)
{
    private const int MaxBundleSize = 1024 * 1024;
    private const int MaxFileSize = 128 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string[] FileNames = ["pipeline.cs", "config.yaml", "target.yaml"];

    public async Task<ResolvedProjectTemplate[]> LoadAsync(string version, ProjectTemplate[] templates,
        CancellationToken cancellationToken)
    {
        if (templates.Length == 0)
            return [];

        cancellationToken.ThrowIfCancellationRequested();
        var source = FindSourceDirectory(applicationDirectory ?? AppContext.BaseDirectory);
        if (source is not null)
        {
            return templates.Select(template => new ResolvedProjectTemplate(template,
                ReadContent(name => File.ReadAllText(Path.Combine(source, template.Info.Name, name), Utf8)))).ToArray();
        }

        var path = CachePath(version);
        var contents = TryReadCache(path) ?? await DownloadAsync(version, path, cancellationToken);
        return templates.Select(template => new ResolvedProjectTemplate(template,
            ReadContent(name => contents[$"{template.Info.Name}/{name}"]))).ToArray();
    }

    public async Task<string> UpdateAsync(string version, CancellationToken cancellationToken)
    {
        var path = CachePath(version);
        await DownloadAsync(version, path, cancellationToken);
        return path;
    }

    private async Task<Dictionary<string, string>> DownloadAsync(string version, string path,
        CancellationToken cancellationToken)
    {
        var archiveName = $"gantry-templates-{version}.zip";
        using var defaultClient = http is null ? new HttpClient { Timeout = TimeSpan.FromSeconds(30) } : null;
        ReadOnlyMemory<byte> archive;
        byte[] hash;
        try
        {
            (archive, hash) = await new UpdateReleaseClient(http ?? defaultClient!)
                .ReadVerifiedAssetAsync(version, archiveName, MaxBundleSize, cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            throw new IOException($"Could not download the Gantry {version} template bundle. {exception.Message}", exception);
        }

        var contents = ReadArchive(archive);
        cancellationToken.ThrowIfCancellationRequested();
        Publish(path, hash, archive);
        return contents;
    }

    private static Dictionary<string, string>? TryReadCache(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length is <= SHA256.HashSizeInBytes or > MaxBundleSize + SHA256.HashSizeInBytes)
            return null;

        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= SHA256.HashSizeInBytes or > MaxBundleSize + SHA256.HashSizeInBytes)
                return null;

            var digest = new byte[SHA256.HashSizeInBytes];
            var archive = new byte[file.Length - digest.Length];
            file.ReadExactly(digest);
            file.ReadExactly(archive);
            return CryptographicOperations.FixedTimeEquals(digest, SHA256.HashData(archive)) ? ReadArchive(archive) : null;
        }
        catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException or FileNotFoundException)
        {
            return null;
        }
    }

    private static Dictionary<string, string> ReadArchive(ReadOnlyMemory<byte> archive)
    {
        using var stream = new MemoryStream(archive.ToArray(), writable: false);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var expected = ScaffoldProjectTemplates.Catalog.SelectMany(template =>
            FileNames.Select(name => $"{template.Info.Name}/{name}")).ToHashSet(StringComparer.Ordinal);
        var contents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries)
        {
            var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            var specialAttributes = (int)(FileAttributes.Directory | FileAttributes.ReparsePoint);
            if (!expected.Remove(entry.FullName) || unixType is not (0 or 0x8000) ||
                (entry.ExternalAttributes & specialAttributes) != 0 || entry.Length is <= 0 or > MaxFileSize)
            {
                throw new InvalidDataException($"Unexpected, duplicate or invalid template file '{entry.FullName}'.");
            }

            using var data = entry.Open();
            var bytes = new byte[entry.Length];
            data.ReadExactly(bytes);
            if (data.ReadByte() != -1)
                throw new InvalidDataException($"Invalid length for template file '{entry.FullName}'.");
            try
            {
                var preamble = Encoding.UTF8.Preamble;
                var text = bytes.AsSpan();
                contents.Add(entry.FullName, Utf8.GetString(text.StartsWith(preamble) ? text[preamble.Length..] : text));
            }
            catch (DecoderFallbackException exception)
            {
                throw new InvalidDataException($"Template file '{entry.FullName}' must use UTF-8.", exception);
            }
        }

        if (expected.Count > 0)
            throw new InvalidDataException($"The template bundle is missing '{expected.Order(StringComparer.Ordinal).First()}'.");

        return contents;
    }

    private string CachePath(string version)
    {
        // Versions come from the CLI assembly. Keep the cache filename and URL within one path segment.
        if (version.Length == 0 || version.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-')))
            throw new InvalidOperationException("Could not determine the Gantry template release version.");

        var home = userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length == 0)
            throw new IOException("Could not determine the user home directory for the Gantry template cache.");

        var gantry = Path.Combine(home, ".gantry");
        CheckRegularPath(gantry, directory: true);
        var cache = Path.Combine(gantry, "templates");
        CheckRegularPath(cache, directory: true);
        var path = Path.Combine(cache, $"v{version}.bundle");
        CheckRegularPath(path, directory: false);
        return path;
    }

    private static void Publish(string path, ReadOnlySpan<byte> hash, ReadOnlyMemory<byte> archive)
    {
        var directory = Path.GetDirectoryName(path)!;
        CheckRegularPath(Path.GetDirectoryName(directory)!, directory: true);
        CheckRegularPath(directory, directory: true);
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        CheckRegularPath(path, directory: false);
        var temporary = Path.Combine(directory, $".bundle-{Guid.NewGuid():N}.tmp");
        try
        {
            // Publish the checksum and archive in a single rename so readers see one complete bundle.
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(hash);
                file.Write(archive.Span);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static void CheckRegularPath(string path, bool directory)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return;
        }
        if ((attributes & FileAttributes.ReparsePoint) != 0 ||
            ((attributes & FileAttributes.Directory) != 0) != directory)
        {
            throw new IOException($"Expected a regular {(directory ? "directory" : "file")} at '{path}'.");
        }
    }

    private static TemplateContent ReadContent(Func<string, string> read) =>
        new(read("pipeline.cs"), read("config.yaml"), read("target.yaml"));

    internal static string? FindSourceDirectory(string applicationDirectory)
    {
        for (var directory = new DirectoryInfo(applicationDirectory); directory is not null; directory = directory.Parent)
        {
            var root = directory.FullName;
            if (File.Exists(Path.Combine(root, "Gantry.slnx")) &&
                File.Exists(Path.Combine(root, "src", "Gantry.Cli", "Gantry.Cli.csproj")) &&
                Directory.Exists(Path.Combine(root, "templates")))
            {
                return Path.Combine(root, "templates");
            }
        }
        return null;
    }
}
