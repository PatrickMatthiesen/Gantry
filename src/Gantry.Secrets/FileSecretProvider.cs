using Gantry.Core.Abstractions;

namespace Gantry.Secrets;

public sealed class FileSecretProvider : ISecretProvider
{
    public string Id { get; }
    private readonly string _rootDirectory;

    /// <summary>
    /// Uses an OS-protected directory outside the repository. The latest version is stored as
    /// &lt;key&gt;. An explicit version is stored as .versions/&lt;key&gt;/&lt;version&gt;.
    /// </summary>
    public FileSecretProvider(string id, string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        if (!Path.IsPathFullyQualified(rootDirectory))
            throw new ArgumentException("The secret directory must be an absolute path.", nameof(rootDirectory));

        Id = id;
        _rootDirectory = Path.GetFullPath(rootDirectory);
        for (DirectoryInfo? directory = new(_rootDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, ".git")) ||
                Directory.Exists(Path.Combine(directory.FullName, ".git")))
                throw new ArgumentException("The secret directory must be outside a repository.", nameof(rootDirectory));

            RejectLink(directory.FullName);
        }
    }

    public async ValueTask<SecretResolveResult> ResolveAsync(string key, string version, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsValidComponent(key) || !IsValidComponent(version))
            return new SecretResolveResult.Failure(SecretFailureKind.InvalidConfiguration, "SECRET_PROVIDER_CONFIG",
                "Secret file keys and versions must be simple names.");

        var path = Path.Combine(_rootDirectory, key);
        try
        {
            ValidateDirectory(_rootDirectory);
            if (version != "latest")
            {
                var versionsPath = Path.Combine(_rootDirectory, ".versions");
                var keyPath = Path.Combine(versionsPath, key);
                ValidateDirectory(versionsPath);
                ValidateDirectory(keyPath);
                path = Path.Combine(keyPath, version);
            }
            RejectLink(path);
            if (!OperatingSystem.IsWindows() &&
                (File.GetUnixFileMode(path) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                    UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite |
                    UnixFileMode.OtherExecute)) != 0)
                return new SecretResolveResult.Failure(SecretFailureKind.AccessDenied, "SECRET_ACCESS_DENIED",
                    "The secret file must have owner-only permissions.");

            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            return new SecretResolveResult.Ok(new SecretLease(bytes, version == "latest" ? null : version));
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new SecretResolveResult.Failure(SecretFailureKind.NotFound, "SECRET_NOT_FOUND",
                "The file secret or version is missing.");
        }
        catch (UnauthorizedAccessException)
        {
            return new SecretResolveResult.Failure(SecretFailureKind.AccessDenied, "SECRET_ACCESS_DENIED",
                "Access to the OS-protected file secret was denied.");
        }
        catch (IOException)
        {
            return new SecretResolveResult.Failure(SecretFailureKind.Unavailable, "SECRET_PROVIDER_UNAVAILABLE",
                "The file secret could not be read.");
        }
    }

    private static bool IsValidComponent(string component)
    {
        if (string.IsNullOrWhiteSpace(component) || component[0] == '.' || component.EndsWith('.') ||
            component.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-' or '.')))
            return false;

        if (OperatingSystem.IsWindows())
        {
            var name = component.Split('.', 2)[0].ToUpperInvariant();
            if (name is "CON" or "PRN" or "AUX" or "NUL" ||
                (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) ||
                    name.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(name[3])))
                return false;
        }
        return true;
    }

    private static void ValidateDirectory(string path)
    {
        RejectLink(path);
        if (!OperatingSystem.IsWindows() && Directory.Exists(path) &&
            (File.GetUnixFileMode(path) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new UnauthorizedAccessException("The secret store requires owner-only write permissions.");
    }

    private static void RejectLink(string path)
    {
        if (Path.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("The secret store cannot use symbolic links.");
    }
}
