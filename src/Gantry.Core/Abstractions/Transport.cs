using System.Security.Cryptography;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;

namespace Gantry.Core.Abstractions;

public interface ITargetTransport
{
    /// <summary>Connects to a target without installing or uploading Gantry binaries.</summary>
    ValueTask<ITargetSession> OpenSessionAsync(TargetHost target, CancellationToken cancellationToken = default);

    /// <summary>Opens a separate Linux session using the target's login credentials and the requested effective account.</summary>
    /// <remarks>The returned session and its children must verify the account before performing operations.</remarks>
    ValueTask<ITargetSession> OpenRunAsSessionAsync(TargetHost target, string user,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromException<ITargetSession>(new NotSupportedException("The selected transport does not support named Linux sessions."));
}

/// <summary>No configured transport matches the target.</summary>
public sealed class TargetTransportUnavailableException(string targetId)
    : InvalidOperationException($"No matching target transport is registered for target '{targetId}'. Register a matching selector with AddTargetTransport().");

/// <summary>A target session with stateful operations and cooperative cancellation.</summary>
/// <remarks>Implementations must honor cancellation tokens and finish or cancel in-flight I/O before returning.
/// Cancellation may require closing a session or waiting for transport cleanup. The caller must not abandon an
/// in-flight operation and concurrently reuse or dispose the session.</remarks>
public interface ITargetSession : IAsyncDisposable
{
    TargetHost Target { get; }

    /// <summary>Returns null when the remote file is missing.</summary>
    ValueTask<ReadOnlyMemory<byte>?> ReadFileAsync(string path, CancellationToken cancellationToken = default);

    ValueTask<ZeroingBuffer?> ReadSecretFileAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Resolves the cleanup path before any staging files are created.</summary>
    ValueTask<string> GetFileStagePathAsync(string destination, Guid token, CancellationToken cancellationToken = default);

    /// <summary>Writes through an exclusively created file in a private, same-volume staging directory.</summary>
    ValueTask StageFileAsync(string stagedPath, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default);

    /// <summary>Runs a validator on staged data, binding the unquoted standalone %s argument to the staged path.</summary>
    ValueTask<CommandResult> ValidateStagedFileAsync(string stagedPath, string validateCommand,
        CancellationToken cancellationToken = default);

    /// <summary>Checks the expected revision and publishes under a target-side lock where supported.</summary>
    /// <remarks>When backup is true, preserves the previous live file at destinationPath + ".bak" before publication.</remarks>
    ValueTask<bool> PublishStagedFileAsync(string stagedPath, string destinationPath, FileRevision? expected,
        bool preserveStagedAccess = false, CancellationToken cancellationToken = default, bool backup = false);

    ValueTask DeleteStagedFileAsync(string stagedPath, CancellationToken cancellationToken = default);

    ValueTask WriteFileAsync(
        string path,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken = default);

    /// <summary>Returns true for a missing directory. Creates it only when apply is true; rejects conflicting path kinds.</summary>
    ValueTask<bool> EnsureDirectoryAsync(string path, bool apply, CancellationToken cancellationToken = default,
        FileAccessSpec? access = null);

    /// <summary>Returns true for a missing symbolic link or a mismatched Linux link. Changes it only when apply is true; rejects other path kinds and mismatched Windows links.</summary>
    /// <remarks>allowMissingParent is valid only during planning when a prior directory operation will create the parent.</remarks>
    ValueTask<bool> EnsureSymlinkAsync(string path, string target, bool apply, CancellationToken cancellationToken = default,
        bool allowMissingParent = false);

    /// <summary>Returns null when the remote path is missing.</summary>
    ValueTask<RemoteFileStat?> StatAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Atomically moves a staged file into place. Throws if the target cannot replace it atomically.</summary>
    ValueTask AtomicReplaceAsync(string stagedPath, string destinationPath, CancellationToken cancellationToken = default);

    /// <summary>Returns true if a file or symbolic link is present. Removes it only when apply is true.</summary>
    /// <remarks>Refuses directories, other entry types and paths that traverse symbolic links.</remarks>
    ValueTask<bool> DeleteFileAsync(string path, bool apply, CancellationToken cancellationToken = default);

    ValueTask ChmodAsync(string path, UnixFileMode mode, CancellationToken cancellationToken = default);

    /// <summary>Executes a readable command in the session's persistent shell.</summary>
    ValueTask<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken = default);

    /// <summary>Opens an isolated persistent shell with the same target and independent shell state.</summary>
    ValueTask<ITargetSession> OpenChildSessionAsync(
        string name,
        ShellKind? shell = null,
        CancellationToken cancellationToken = default);

    /// <summary>Reboots the target, disposes this root session, and returns a fresh root session with a changed boot identity.</summary>
    /// <remarks>Requires a root session with no open child sessions. The timeout includes reconnect and required elevation verification.
    /// The old session may be disposed if reboot fails. A replacement without required elevation must be disposed before throwing
    /// <see cref="UnauthorizedAccessException"/>.</remarks>
    ValueTask<ITargetSession> RebootAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
        ValueTask.FromException<ITargetSession>(new NotSupportedException("The target session does not support reboot."));

    ValueTask<bool> CheckElevationAsync(CancellationToken cancellationToken = default);

    /// <summary>Verifies that commands and operations in this session use the requested effective account.</summary>
    ValueTask<bool> CheckRunAsAsync(string user, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(false);
}

public enum RemoteFileKind
{
    File,
    Directory,
    SymbolicLink,
    Other
}

public sealed record RemoteFileStat(
    RemoteFileKind Kind,
    long Length,
    DateTimeOffset LastWriteTime,
    UnixFileMode? Mode = null);


/// <summary>A null digest represents a destination that was missing when read.</summary>
public sealed record FileRevision(string? Sha256);

/// <summary>Owns the supplied array and clears it on dispose.</summary>
public sealed class ZeroingBuffer(byte[] bytes) : IDisposable
{
    private byte[]? _bytes = bytes;

    public ReadOnlyMemory<byte> Bytes => _bytes ?? throw new ObjectDisposedException(nameof(ZeroingBuffer));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _bytes, null) is { } data)
            CryptographicOperations.ZeroMemory(data);
    }
}
