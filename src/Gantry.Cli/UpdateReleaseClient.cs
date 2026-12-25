using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Gantry.Cli;

internal sealed class UpdateReleaseClient(HttpClient client)
{
    private const string LatestReleaseUrl = "https://api.github.com/repos/PatrickMatthiesen/Gantry/releases/latest";
    private const string ReleaseDownloadUrl = "https://github.com/PatrickMatthiesen/Gantry/releases/download";
    private const long MaxAssetSize = 256L * 1024 * 1024;

    public async Task<Version> GetLatestVersionAsync(CancellationToken cancellationToken)
    {
        using var deadline = CreateDeadline(cancellationToken);
        var metadata = await ReadMetadataAsync(LatestReleaseUrl, 1024 * 1024, deadline.Token);

        try
        {
            using var release = JsonDocument.Parse(metadata, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = release.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("GitHub returned invalid Gantry release metadata.");

            if ((root.TryGetProperty("draft", out var draft) && draft.ValueKind != JsonValueKind.False) ||
                (root.TryGetProperty("prerelease", out var prerelease) && prerelease.ValueKind != JsonValueKind.False))
            {
                throw new InvalidDataException("The latest Gantry release must be published and stable.");
            }

            if (!root.TryGetProperty("tag_name", out var tagProperty) ||
                tagProperty.ValueKind != JsonValueKind.String ||
                tagProperty.GetString() is not { Length: > 1 } tag || tag[0] != 'v' ||
                !Version.TryParse(tag.AsSpan(1), out var version) || version.Build < 0 || version.Revision >= 0 ||
                !tag.AsSpan(1).SequenceEqual(version.ToString(3)))
            {
                throw new InvalidDataException("The latest Gantry release must have a stable tag in the format vMAJOR.MINOR.PATCH.");
            }

            deadline.Token.ThrowIfCancellationRequested();
            return version;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException("GitHub returned invalid JSON for the latest Gantry release.", ex);
        }
    }

    internal async Task<(ReadOnlyMemory<byte> Content, byte[] Hash)> ReadVerifiedAssetAsync(
        string version, string assetName, int limit, CancellationToken cancellationToken)
    {
        using var deadline = CreateDeadline(cancellationToken);
        var releaseUrl = $"{ReleaseDownloadUrl}/v{version}";
        var checksums = await ReadMetadataAsync($"{releaseUrl}/SHA256SUMS.txt", 64 * 1024, deadline.Token);
        var expectedHash = ReadChecksum(Encoding.UTF8.GetString(checksums.Span), assetName);
        var asset = await ReadMetadataAsync($"{releaseUrl}/{assetName}", limit, deadline.Token);
        if (!CryptographicOperations.FixedTimeEquals(expectedHash, SHA256.HashData(asset.Span)))
            throw new InvalidDataException($"SHA-256 checksum mismatch for {assetName}.");

        return (asset, expectedHash);
    }

    public async Task<bool> StageAsync(Version version, string rid, string stagedPath, CancellationToken cancellationToken)
    {
        var extension = rid switch
        {
            "win-x64" => "zip",
            "linux-x64" or "osx-arm64" => "tar.gz",
            _ => throw new InvalidDataException($"Gantry does not publish a standalone archive for {rid}.")
        };
        if (version.Build < 0 || version.Revision >= 0)
            throw new InvalidDataException("A Gantry release version must have three components.");

        using var deadline = CreateDeadline(cancellationToken);
        var token = deadline.Token;
        var releaseUrl = $"{ReleaseDownloadUrl}/v{version}";
        var archiveName = $"gantry-{version}-{rid}.{extension}";
        var checksums = await ReadMetadataAsync($"{releaseUrl}/SHA256SUMS.txt", 64 * 1024, token);
        var checksumsText = Encoding.UTF8.GetString(checksums.Span);
        var expectedHash = ReadChecksum(checksumsText, archiveName);
        var hasTemplateBundle = HasValidChecksum(checksumsText, $"gantry-templates-{version}.zip");

        await using var archive = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        using (var response = await SendAsync($"{releaseUrl}/{archiveName}", token))
        {
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(token);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await CopyBoundedAsync(body, archive, MaxAssetSize, archiveName, token, hash);
            if (!CryptographicOperations.FixedTimeEquals(expectedHash, hash.GetHashAndReset()))
                throw new InvalidDataException($"SHA-256 checksum mismatch for {archiveName}.");
        }

        token.ThrowIfCancellationRequested();
        archive.Position = 0;
        if (extension == "zip")
            await StageZipExecutableAsync(archive, stagedPath, token);
        else
            await StageTarExecutableAsync(archive, stagedPath, token);
        token.ThrowIfCancellationRequested();
        return hasTemplateBundle;
    }

    private CancellationTokenSource CreateDeadline(CancellationToken cancellationToken)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeout = client.Timeout;
        deadline.CancelAfter(timeout == Timeout.InfiniteTimeSpan ? TimeSpan.FromMinutes(3) : timeout);
        return deadline;
    }

    private async Task<HttpResponseMessage> SendAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("Gantry");
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private async Task<ReadOnlyMemory<byte>> ReadMetadataAsync(string url, int limit, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[limit + 1];
        var length = await body.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken);
        if (length > limit)
            throw new InvalidDataException($"Gantry release metadata at {url} exceeds {limit} bytes.");
        return buffer.AsMemory(0, length);
    }

    private static bool HasValidChecksum(string checksums, string archiveName)
    {
        try
        {
            return TryReadChecksum(checksums, archiveName) is not null;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static byte[] ReadChecksum(string checksums, string archiveName) =>
        TryReadChecksum(checksums, archiveName) ??
        throw new InvalidDataException($"No SHA-256 checksum was found for {archiveName}.");

    private static byte[]? TryReadChecksum(string checksums, string archiveName)
    {
        using var reader = new StringReader(checksums.TrimStart('\uFEFF'));
        byte[]? result = null;
        while (reader.ReadLine() is { } line)
        {
            var entry = line.AsSpan();
            var separator = entry.IndexOfAny(' ', '\t');
            if (separator < 0)
                continue;

            var name = entry[(separator + 1)..].TrimStart();
            if (!name.IsEmpty && name[0] == '*')
                name = name[1..];
            if (!name.SequenceEqual(archiveName))
                continue;

            var digest = entry[..separator];
            if (result is not null || digest.Length != 64 || digest.IndexOfAnyExcept("0123456789abcdefABCDEF") >= 0)
                throw new InvalidDataException($"Expected exactly one valid SHA-256 checksum for {archiveName}.");
            result = Convert.FromHexString(digest);
        }

        return result;
    }

    private static async Task StageZipExecutableAsync(Stream archive, string stagedPath, CancellationToken cancellationToken)
    {
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        ZipArchiveEntry? executable = null;
        foreach (var entry in zip.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.FullName != "gantry.exe")
                continue;

            // ZIP entries can store permissions without a Unix file type.
            var unixFileType = (entry.ExternalAttributes >> 16) & 0xF000;
            var specialDosAttributes = (int)(FileAttributes.Directory | FileAttributes.ReparsePoint);
            if (executable is not null || unixFileType is not (0 or 0x8000) ||
                (entry.ExternalAttributes & specialDosAttributes) != 0)
            {
                throw new InvalidDataException("Expected exactly one regular gantry.exe entry in the release archive.");
            }
            executable = entry;
        }

        if (executable is null)
            throw new InvalidDataException("Missing gantry.exe in the release archive.");

        await using var data = executable.Open();
        await WriteExecutableAsync(data, executable.Length, "gantry.exe", stagedPath, cancellationToken);
    }

    private static async Task StageTarExecutableAsync(Stream archive, string stagedPath, CancellationToken cancellationToken)
    {
        await using var gzip = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
        await using var tar = new TarReader(gzip, leaveOpen: true);
        var foundExecutable = false;
        while (await tar.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
        {
            if (entry.Name != "gantry")
                continue;

            if (foundExecutable || entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                throw new InvalidDataException("Expected exactly one regular gantry entry in the release archive.");

            var data = entry.DataStream ?? throw new InvalidDataException("The gantry entry in the release archive is empty.");
            await WriteExecutableAsync(data, entry.Length, "gantry", stagedPath, cancellationToken);
            foundExecutable = true;
        }

        if (!foundExecutable)
            throw new InvalidDataException("Missing gantry in the release archive.");
    }

    private static async Task WriteExecutableAsync(Stream data, long length, string name, string stagedPath,
        CancellationToken cancellationToken)
    {
        if (length <= 0 || length > MaxAssetSize)
            throw new InvalidDataException($"The {name} entry in the release archive has an invalid size of {length} bytes.");

        await using var output = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
            FileOptions.Asynchronous);
        if (await CopyBoundedAsync(data, output, length, name, cancellationToken) != length)
            throw new InvalidDataException($"The {name} entry in the release archive is truncated.");
    }

    private static async Task<long> CopyBoundedAsync(Stream source, Stream destination, long limit, string name,
        CancellationToken cancellationToken, IncrementalHash? hash = null)
    {
        var buffer = new byte[64 * 1024];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(), cancellationToken)) != 0)
        {
            total += read;
            if (total > limit)
                throw new InvalidDataException($"{name} exceeds its size limit of {limit} bytes.");
            hash?.AppendData(buffer, 0, read);
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return total;
    }
}
