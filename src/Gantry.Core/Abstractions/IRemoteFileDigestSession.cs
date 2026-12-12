namespace Gantry.Core.Abstractions;

/// <summary>Optional target session capability for comparing ordinary file content without downloading it.</summary>
public interface IRemoteFileDigestSession : ITargetSession
{
    /// <summary>Returns the hexadecimal SHA-256 revision of a regular file, using the same path and access rules as a file read.</summary>
    /// <remarks>A null result requests a normal file read. A revision with a null digest means the file is missing.
    /// Implementations must reject nonregular files and must not follow a symbolic link at the final path component.</remarks>
    ValueTask<FileRevision?> TryGetFileRevisionAsync(string path, CancellationToken cancellationToken = default);
}
