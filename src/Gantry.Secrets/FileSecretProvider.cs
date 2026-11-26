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

    public async ValueTask<SecretLease> ResolveAsync(string key, string version, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateComponent(key, nameof(key));
        ValidateComponent(version, nameof(version));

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
                throw new UnauthorizedAccessException("The secret file must have owner-only permissions.");

            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            var lease = new SecretLease(bytes);
            if (version != "latest")
                SecretLeaseVersion.Pin(lease, version);
            return lease;
        }
        catch (FileNotFoundException)
        {
            throw new KeyNotFoundException("The file secret or version is missing.");
        }
        catch (DirectoryNotFoundException)
        {
            throw new KeyNotFoundException("The file secret or version is missing.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new UnauthorizedAccessException("Access to the OS-protected file secret was denied.");
        }
        catch (IOException)
        {
            throw new IOException("The file secret could not be read.");
        }
    }

    private static void ValidateComponent(string component, string parameter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(component, parameter);
        if (component[0] == '.' || component.EndsWith('.') ||
            component.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-' or '.')))
            throw new ArgumentException("Secret file keys and versions must be simple names.", parameter);

        if (OperatingSystem.IsWindows())
        {
            var name = component.Split('.', 2)[0].ToUpperInvariant();
            if (name is "CON" or "PRN" or "AUX" or "NUL" ||
                (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) ||
                    name.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(name[3])))
                throw new ArgumentException("Secret file keys and versions cannot use reserved names.", parameter);
        }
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
