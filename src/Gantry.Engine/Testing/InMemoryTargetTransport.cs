using System.Text.Json;
using System.Collections.Concurrent;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;

namespace Gantry.Engine.Testing;

public sealed class InMemoryTargetTransport
    : ITargetTransport
{
    private readonly ConcurrentDictionary<string, InMemoryTarget> _hosts = new(StringComparer.Ordinal);

    public InMemoryTarget AddHost(TargetHost target)
    {
        var host = new InMemoryTarget(target);
        if (!_hosts.TryAdd(target.Id, host))
            throw new ArgumentException($"Target '{target.Id}' already exists.", nameof(target));
        return host;
    }

    public ValueTask<ITargetSession> OpenSessionAsync(TargetHost target, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_hosts.TryGetValue(target.Id, out var host))
            throw new IOException($"The in-memory host '{target.Id}' does not exist.");

        return ValueTask.FromResult<ITargetSession>(new InMemoryTargetSession(host, target, name: null,
            target.Os == TargetOs.Linux ? ShellKind.Sh : ShellKind.Pwsh));
    }
}

public sealed class InMemoryTarget
{
    private readonly ConcurrentQueue<InMemoryTargetSession> _sessions = new();
    private int _unhandledCommandCount;

    public InMemoryTarget(TargetHost target)
    {
        Target = target;
        var paths = target.Os == TargetOs.Windows ? new WindowsPathComparer() : (IEqualityComparer<string>)StringComparer.Ordinal;
        Files = new ConcurrentDictionary<string, byte[]>(paths);
        Modes = new ConcurrentDictionary<string, UnixFileMode>(paths);
        Ownership = new ConcurrentDictionary<string, (string Owner, string Group)>(paths);
        AccessRules = new ConcurrentDictionary<string, string>(paths);
        Services = new ConcurrentDictionary<string, ServiceState>(
            target.Os == TargetOs.Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    public TargetHost Target { get; }
    public bool Elevated { get; set; } = true;
    /// <summary>Fails commands handled by neither the test nor the built-in simulation.</summary>
    public bool ThrowOnUnhandledCommand { get; set; }
    /// <summary>Number of commands rejected in strict mode, even if the pipeline recovered.</summary>
    public int UnhandledCommandCount => Volatile.Read(ref _unhandledCommandCount);
    public ConcurrentDictionary<string, byte[]> Files { get; }
    public ConcurrentDictionary<string, UnixFileMode> Modes { get; }
    public ConcurrentDictionary<string, (string Owner, string Group)> Ownership { get; }
    public ConcurrentDictionary<string, string> AccessRules { get; }
    public ConcurrentDictionary<string, ServiceState> Services { get; }
    public ConcurrentDictionary<string, ServiceSpec> ServiceSettings { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<Uri, byte[]> Artifacts { get; } = new();
    public IReadOnlyList<InMemoryTargetSession> Sessions => _sessions.ToArray();
    public Guid BootIdentity { get; internal set; } = Guid.NewGuid();
    public bool RebootChangesBootIdentity { get; set; } = true;
    public bool RebootTimesOut { get; set; }
    public bool RebootLosesElevation { get; set; }
    public TimeSpan? LastRebootTimeout { get; internal set; }

    /// <summary>Returns null to use the default simulation for the command.</summary>
    public Func<InMemoryTargetSession, ShellCommand, CancellationToken, ValueTask<CommandResult?>>? CommandHandler { get; set; }

    /// <summary>Runs when a service goes from running to stopped, before the action returns.</summary>
    public Func<InMemoryTarget, string, CancellationToken, ValueTask>? ServiceStopped { get; set; }

    /// <summary>Runs when a regular file read reaches the simulated target.</summary>
    public Action<InMemoryTargetSession, string>? FileRead { get; set; }
    public Func<string, CancellationToken, ValueTask<ZeroingBuffer?>>? SecretFileReader { get; set; }
    public Func<string, CancellationToken, ValueTask>? AfterFileStaging { get; set; }
    public Func<string, CancellationToken, ValueTask>? BeforeFilePublication { get; set; }
    public Action<InMemoryTargetSession>? SessionDisposed { get; set; }

    internal object FileLock { get; } = new();

    internal void Opened(InMemoryTargetSession session) => _sessions.Enqueue(session);
    internal void RejectUnhandledCommand() => Interlocked.Increment(ref _unhandledCommandCount);

    private sealed class WindowsPathComparer : IEqualityComparer<string>
    {
        public bool Equals(string? left, string? right) =>
            StringComparer.OrdinalIgnoreCase.Equals(left?.Replace('/', '\\'), right?.Replace('/', '\\'));

        public int GetHashCode(string path) => StringComparer.OrdinalIgnoreCase.GetHashCode(path.Replace('/', '\\'));
    }
}

public sealed class InMemoryTargetSession : ITargetSession
{
    private int _disposed;

    internal InMemoryTargetSession(InMemoryTarget host, TargetHost target, string? name, ShellKind shell)
    {
        Host = host;
        Target = target;
        Name = name;
        Shell = shell;
        BootIdentity = host.BootIdentity;
        host.Opened(this);
    }

    public InMemoryTarget Host { get; }
    public TargetHost Target { get; }
    public string? Name { get; }
    public ShellKind Shell { get; }
    public Guid BootIdentity { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    public Dictionary<string, object?> State { get; } = new(StringComparer.Ordinal);

    public ValueTask<ReadOnlyMemory<byte>?> ReadFileAsync(string path, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        Host.FileRead?.Invoke(this, path);
        ReadOnlyMemory<byte>? result = Host.Files.TryGetValue(path, out var bytes)
            ? new ReadOnlyMemory<byte>(bytes.ToArray()) : (ReadOnlyMemory<byte>?)null;
        return ValueTask.FromResult(result);
    }

    public async ValueTask<ZeroingBuffer?> ReadSecretFileAsync(string path, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        if (Host.SecretFileReader is { } read)
            return await read(path, cancellationToken).ConfigureAwait(false);
        return Host.Files.TryGetValue(path, out var content) ? new ZeroingBuffer(content.ToArray()) : null;
    }

    public ValueTask<string> GetFileStagePathAsync(string destination, Guid token, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        return ValueTask.FromResult($"{destination}.gantry-{token:N}");
    }

    public async ValueTask StageFileAsync(string stage, ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        lock (Host.FileLock)
        {
            if (!Host.Files.TryAdd(stage, content.ToArray()))
                throw new IOException("The stage already exists.");
            Host.Modes[stage] = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        if (Host.AfterFileStaging is { } after)
            await after(stage, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> PublishStagedFileAsync(string stagedPath, string destinationPath, FileRevision? expected, bool preserveStagedAccess = false,
        CancellationToken cancellationToken = default)
    {
        if (Host.BeforeFilePublication is { } before)
            await before(destinationPath, cancellationToken).ConfigureAwait(false);
        lock (Host.FileLock)
        {
            Check(cancellationToken);
            if (expected is not null)
            {
                var digest = Host.Files.TryGetValue(destinationPath, out var bytes) ? Convert.ToHexString(SHA256.HashData(bytes)) : null;
                if (!string.Equals(digest, expected.Sha256, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            AtomicReplaceAsync(stagedPath, destinationPath, cancellationToken).GetAwaiter().GetResult();
            return true;
        }
    }

    public ValueTask DeleteStagedFileAsync(string stagedPath, CancellationToken cancellationToken = default) =>
        DeleteFileAsync(stagedPath, cancellationToken);

    public ValueTask WriteFileAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        lock (Host.FileLock)
        {
            Host.Files[path] = content.ToArray();
            if (Target.Os == TargetOs.Linux)
                Host.Modes.TryAdd(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask<RemoteFileStat?> StatAsync(string path, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        RemoteFileStat? result = Host.Files.TryGetValue(path, out var bytes)
            ? new RemoteFileStat(RemoteFileKind.File, bytes.LongLength, DateTimeOffset.UnixEpoch,
                Host.Modes.TryGetValue(path, out var mode) ? mode : null)
            : null;
        return ValueTask.FromResult(result);
    }

    public ValueTask AtomicReplaceAsync(string stagedPath, string destinationPath, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        lock (Host.FileLock)
        {
            if (!Host.Files.TryGetValue(stagedPath, out var content))
                throw new FileNotFoundException("The staged file does not exist.", stagedPath);

            Host.Files[destinationPath] = content;
            Host.Files.TryRemove(stagedPath, out _);
            MoveMetadata(Host.Modes);
            MoveMetadata(Host.Ownership);
            MoveMetadata(Host.AccessRules);
        }
        return ValueTask.CompletedTask;

        void MoveMetadata<T>(ConcurrentDictionary<string, T> metadata)
        {
            if (metadata.TryRemove(stagedPath, out var value))
                metadata[destinationPath] = value;
            else
                metadata.TryRemove(destinationPath, out _);
        }
    }

    public ValueTask DeleteFileAsync(string path, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        lock (Host.FileLock)
        {
            Host.Files.TryRemove(path, out _);
            Host.Modes.TryRemove(path, out _);
            Host.Ownership.TryRemove(path, out _);
            Host.AccessRules.TryRemove(path, out _);
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask ChmodAsync(string path, UnixFileMode mode, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        if (Target.Os != TargetOs.Linux)
            throw new PlatformNotSupportedException("Windows targets have ACLs.");
        lock (Host.FileLock)
        {
            if (!Host.Files.ContainsKey(path))
                throw new FileNotFoundException("The file does not exist.", path);
            Host.Modes[path] = mode;
        }
        return ValueTask.CompletedTask;
    }

    public async ValueTask<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        if (Host.CommandHandler is { } handler &&
            await handler(this, command, cancellationToken).ConfigureAwait(false) is { } response)
            return response;

        string Arg(string key) => command.Environment?.GetValueOrDefault(key) ?? "";
        var path = Arg(TargetCommands.PathKey);
        var name = Arg(TargetCommands.NameKey);
        var argument = Arg(TargetCommands.ArgumentKey);
        var destination = Arg(TargetCommands.DestinationKey);
        switch (Arg(TargetCommands.OperationKey))
        {
            case "service-read":
                var state = Host.Services.GetValueOrDefault(name, ServiceState.Missing);
                return Success(JsonSerializer.Serialize(new { state = state.ToString() }));
            case "service-settings-check":
                var desired = DeserializeService();
                var actual = Host.ServiceSettings.GetValueOrDefault(name);
                return Success((desired, actual) switch
                {
                    (SystemdServiceSpec expected, SystemdServiceSpec observed) when
                        (expected.User is null || expected.User == observed.User) &&
                        (expected.WorkingDirectory is null || expected.WorkingDirectory == observed.WorkingDirectory)
                        => expected.Enabled is null || expected.Enabled == observed.Enabled ? "1" : "2",
                    (WindowsServiceSpec expected, WindowsServiceSpec observed) when
                        expected.Account is null || string.Equals(expected.Account, observed.Account, StringComparison.OrdinalIgnoreCase)
                        => expected.StartupType == observed.StartupType ? "1" : "2",
                    _ => "0"
                });
            case "service-settings-set":
                Host.ServiceSettings[name] = DeserializeService();
                return Success();
            case "service-change":
                if (!Host.Services.TryGetValue(name, out var prior))
                    return Failed("Service missing.");

                var stop = argument == nameof(ServiceAction.Stop);
                var restart = argument == nameof(ServiceAction.Restart);
                if (stop || restart)
                {
                    Host.Services[name] = ServiceState.Stopped;
                    if (prior == ServiceState.Running && Host.ServiceStopped is { } stopped)
                        await stopped(Host, name, cancellationToken).ConfigureAwait(false);
                }
                if (!stop)
                    Host.Services[name] = ServiceState.Running;
                return Success();
            case "posix-read":
                var ownership = Host.Ownership.GetValueOrDefault(path, ("root", "root"));
                return Success($"{ownership.Item1}\n{ownership.Item2}\n");
            case "posix-set":
                var oldOwner = Host.Ownership.GetValueOrDefault(path, ("root", "root"));
                var group = Arg(TargetCommands.GroupKey);
                Host.Ownership[path] = (argument.Length > 0 ? argument : oldOwner.Item1, group.Length > 0 ? group : oldOwner.Item2);
                return Success();
            case "ntfs-set":
                Host.AccessRules[path] = argument;
                return Success();
            case "ntfs-read":
                return Success(Host.AccessRules.GetValueOrDefault(path) == argument ? "1" : "0");
            case "digest":
                return Success(Host.Files.TryGetValue(path, out var data) ? Convert.ToHexString(SHA256.HashData(data)) : "");
            case "download":
                if (!Host.Artifacts.TryGetValue(new Uri(argument), out var artifact))
                    return Failed("Artifact missing.");
                await WriteFileAsync(path, artifact, cancellationToken).ConfigureAwait(false);
                return Success();
            case "extract":
                Extract(path, destination, Arg(TargetCommands.FormatKey), Arg(TargetCommands.DigestKey));
                return Success();
            case "publish-directory":
                lock (Host.FileLock)
                {
                    foreach (var source in DirectoryFiles(path))
                    {
                        var target = destination + source[path.Length..];
                        Host.Files[target] = Host.Files[source];
                        Host.Files.TryRemove(source, out _);
                    }
                }
                return Success();
            case "remove-directory":
                RemoveDirectory(path);
                return Success();
            default:
                if (Host.ThrowOnUnhandledCommand)
                {
                    Host.RejectUnhandledCommand();
                    throw new InvalidOperationException("The in-memory target has no handler for this command.");
                }
                return Success();
        }

        ServiceSpec DeserializeService() => Target.Os == TargetOs.Windows
            ? JsonSerializer.Deserialize<WindowsServiceSpec>(argument)!
            : JsonSerializer.Deserialize<SystemdServiceSpec>(argument)!;
    }

    private void Extract(string path, string directory, string format, string digest)
    {
        var data = Host.Files[path];
        using var archive = new MemoryStream(data, writable: false);
        if (format == "zip")
        {
            using var zip = new ZipArchive(archive, ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                if (entry.Name.Length == 0)
                    continue;
                using var input = entry.Open();
                Store(entry.FullName, input);
            }
        }
        else
        {
            using var decompressed = data.AsSpan().StartsWith(new byte[] { 0x1f, 0x8b })
                ? new GZipStream(archive, CompressionMode.Decompress) : null;
            using var tar = new TarReader(decompressed ?? (Stream)archive);
            while (tar.GetNextEntry() is { } entry)
            {
                if (entry.DataStream is { } content)
                    Store(entry.Name, content);
            }
        }
        Host.Files[Join(directory, TargetCommands.ArtifactReceipt)] = Encoding.ASCII.GetBytes(digest);

        void Store(string relative, Stream content)
        {
            var segments = relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            if (relative.StartsWith('/') || relative.StartsWith('\\') || segments.Any(segment => segment is ".." || segment.Contains(':')))
                throw new InvalidDataException("Archive entry must stay within the staging directory.");

            var path = segments.Where(segment => segment != ".").Aggregate(directory, Join);
            using var output = new MemoryStream();
            content.CopyTo(output);
            Host.Files[path] = output.ToArray();
        }
    }

    private string Join(string root, string name) => root + (Target.Os == TargetOs.Windows ? "\\" : "/") + name;

    private string[] DirectoryFiles(string path) => Host.Files.Keys.Where(file =>
        file.StartsWith(Join(path, ""), Target.Os == TargetOs.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        .ToArray();

    private void RemoveDirectory(string path)
    {
        foreach (var file in DirectoryFiles(path))
            Host.Files.TryRemove(file, out _);
    }

    private static CommandResult Success(string standardOutput = "") => new(0, standardOutput, "");
    private static CommandResult Failed(string standardError) => new(1, "", standardError);

    public ValueTask<ITargetSession> OpenChildSessionAsync(
        string name, ShellKind? shell = null, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return ValueTask.FromResult<ITargetSession>(new InMemoryTargetSession(Host, Target, name, shell ?? Shell));
    }

    public ValueTask<bool> CheckElevationAsync(CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        return ValueTask.FromResult(Host.Elevated);
    }

    public async ValueTask<ITargetSession> RebootAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        if (Name is not null || Host.Sessions.Any(session => session.Name is not null && !session.IsDisposed))
            throw new InvalidOperationException("Reboot requires a root session without open child sessions.");

        Host.LastRebootTimeout = timeout;
        foreach (var session in Host.Sessions.Where(session => !session.IsDisposed))
        {
            session.State.Clear();
            await session.DisposeAsync().ConfigureAwait(false);
        }

        if (Host.RebootTimesOut)
            throw new TimeoutException("The target did not return before the reboot deadline.");

        if (Host.RebootChangesBootIdentity)
            Host.BootIdentity = Guid.NewGuid();
        if (Host.RebootLosesElevation)
            Host.Elevated = false;

        var replacement = new InMemoryTargetSession(Host, Target, name: null, Shell);
        try
        {
            if (replacement.BootIdentity == BootIdentity)
                throw new TimeoutException("The target did not report a different boot identity before the reboot deadline.");
            if (Target.Elevate && !await replacement.CheckElevationAsync(cancellationToken).ConfigureAwait(false))
                throw new UnauthorizedAccessException("The target session could not verify elevation after reboot.");
            return replacement;
        }
        catch
        {
            try
            {
                await replacement.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Cleanup must not replace the reboot verification failure.
            }
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            Host.SessionDisposed?.Invoke(this);
        return ValueTask.CompletedTask;
    }

    private void Check(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
    }
}
