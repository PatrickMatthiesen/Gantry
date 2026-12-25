using System.Text.Json;
using System.Collections.Concurrent;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;

namespace Gantry.Testing;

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
    private readonly ConcurrentQueue<(string Name, ServiceAction Action)> _serviceActions = new();
    private readonly ConcurrentDictionary<string, Queue<CommandResult>> _commandResponses = new(StringComparer.Ordinal);
    private int _unhandledCommandCount;

    public InMemoryTarget(TargetHost target)
    {
        Target = target;
        var paths = new TargetPathComparer(target.Os);
        Files = new ConcurrentDictionary<string, byte[]>(paths);
        Directories = new ConcurrentDictionary<string, byte>(paths);
        Symlinks = new ConcurrentDictionary<string, string>(paths);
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
    public ConcurrentDictionary<string, byte> Directories { get; }
    public ConcurrentDictionary<string, string> Symlinks { get; }
    public ConcurrentDictionary<string, UnixFileMode> Modes { get; }
    public ConcurrentDictionary<string, (string Owner, string Group)> Ownership { get; }
    public ConcurrentDictionary<string, string> AccessRules { get; }
    public ConcurrentDictionary<string, ServiceState> Services { get; }
    /// <summary>A snapshot of successfully simulated service actions, in completion order.</summary>
    public IReadOnlyList<(string Name, ServiceAction Action)> ServiceActions => _serviceActions.ToArray();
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

    /// <summary>Registers exact script responses in order. The final response repeats on subsequent calls.</summary>
    public InMemoryTarget WithCommandResponses(string script, params CommandResult[] responses)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(responses);
        if (responses.Length == 0 || responses.Any(response => response is null))
            throw new ArgumentException("At least one non-null response is required.", nameof(responses));
        _commandResponses[script] = new Queue<CommandResult>(responses);
        return this;
    }

    internal CommandResult? NextCommandResponse(string script)
    {
        if (!_commandResponses.TryGetValue(script, out var responses))
            return null;
        lock (responses)
            return responses.Count > 1 ? responses.Dequeue() : responses.Peek();
    }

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
    internal void RecordServiceAction(string name, ServiceAction action) => _serviceActions.Enqueue((name, action));
    internal void RejectUnhandledCommand() => Interlocked.Increment(ref _unhandledCommandCount);

    internal static string NormalizePath(string path, TargetOs os)
    {
        if (os == TargetOs.Windows)
        {
            path = path.Replace('\\', '/');
            // OpenSSH also accepts a leading slash before a Windows drive.
            if (path.Length >= 4 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':' && path[3] == '/')
                path = path[1..];
        }

        var normalized = string.Join('/', path.Split('/').Where(component => component is not ("" or ".")));
        if (path.StartsWith('/'))
            normalized = "/" + normalized;
        if (os == TargetOs.Windows && normalized.Length == 2 && normalized[1] == ':' &&
            path.Length > 2 && path[2] == '/')
            normalized += "/";
        return normalized.Length == 0 ? "." : normalized;
    }

    private sealed class TargetPathComparer(TargetOs os) : IEqualityComparer<string>
    {
        private readonly StringComparer _comparer = os == TargetOs.Windows
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        public bool Equals(string? left, string? right) =>
            _comparer.Equals(left is null ? null : NormalizePath(left, os), right is null ? null : NormalizePath(right, os));

        public int GetHashCode(string path) => _comparer.GetHashCode(NormalizePath(path, os));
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
        lock (Host.FileLock)
        {
            RequireRegularFileOrMissing(path);
            ReadOnlyMemory<byte>? result = Host.Files.TryGetValue(path, out var bytes)
                ? new ReadOnlyMemory<byte>(bytes.ToArray()) : (ReadOnlyMemory<byte>?)null;
            return ValueTask.FromResult(result);
        }
    }

    public async ValueTask<ZeroingBuffer?> ReadSecretFileAsync(string path, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        lock (Host.FileLock)
            RequireRegularFileOrMissing(path);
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
            RequireRegularFileOrMissing(stage);
            if (!Host.Files.TryAdd(stage, content.ToArray()))
                throw new IOException("The stage already exists.");
            if (Target.Os == TargetOs.Linux)
                Host.Modes[stage] = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        if (Host.AfterFileStaging is { } after)
            await after(stage, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> PublishStagedFileAsync(string stagedPath, string destinationPath, FileRevision? expected, bool preserveStagedAccess = false,
        CancellationToken cancellationToken = default, bool backup = false)
    {
        if (Host.BeforeFilePublication is { } before)
            await before(destinationPath, cancellationToken).ConfigureAwait(false);
        lock (Host.FileLock)
        {
            Check(cancellationToken);
            RequireRegularFileOrMissing(stagedPath);
            RequireRegularFileOrMissing(destinationPath);
            if (!Host.Files.ContainsKey(stagedPath))
                throw new FileNotFoundException("The staged file does not exist.", stagedPath);
            if (expected is not null)
            {
                var digest = Host.Files.TryGetValue(destinationPath, out var bytes) ? Convert.ToHexString(SHA256.HashData(bytes)) : null;
                if (!string.Equals(digest, expected.Sha256, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            if (backup && Host.Files.TryGetValue(destinationPath, out var prior))
            {
                var backupPath = destinationPath + ".bak";
                RequireRegularFileOrMissing(backupPath);
                Host.Files[backupPath] = prior.ToArray();
                CopyMetadata(Host.Modes);
                CopyMetadata(Host.Ownership);
                CopyMetadata(Host.AccessRules);

                void CopyMetadata<T>(ConcurrentDictionary<string, T> metadata)
                {
                    if (metadata.TryGetValue(destinationPath, out var value))
                        metadata[backupPath] = value;
                    else
                        metadata.TryRemove(backupPath, out _);
                }
            }
            AtomicReplaceAsync(stagedPath, destinationPath, cancellationToken).GetAwaiter().GetResult();
            return true;
        }
    }

    public ValueTask DeleteStagedFileAsync(string stagedPath, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        lock (Host.FileLock)
        {
            RequireDirectoryAncestors(stagedPath);
            if (Kind(stagedPath) == RemoteFileKind.Directory)
                throw new IOException("The path names a directory.");
            // A validator can remove the staged file while its simulated metadata still exists.
            RemoveFileEntry(stagedPath);
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask WriteFileAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        lock (Host.FileLock)
        {
            RequireRegularFileOrMissing(path);
            Host.Files[path] = content.ToArray();
            if (Target.Os == TargetOs.Linux)
                Host.Modes.TryAdd(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask<RemoteFileStat?> StatAsync(string path, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        lock (Host.FileLock)
        {
            RequireDirectoryAncestors(path);
            var kind = Kind(path);
            if (kind is null)
                return ValueTask.FromResult<RemoteFileStat?>(null);
            if (kind == RemoteFileKind.Directory)
                path = InMemoryTarget.NormalizePath(path, Target.Os);
            var size = Host.Files.TryGetValue(path, out var bytes) ? bytes.LongLength : 0;
            UnixFileMode? mode = Host.Modes.TryGetValue(path, out var storedMode) ? storedMode :
                kind == RemoteFileKind.Directory && Target.Os == TargetOs.Linux ? DefaultDirectoryMode : null;
            return ValueTask.FromResult<RemoteFileStat?>(new RemoteFileStat(kind.Value, size, DateTimeOffset.UnixEpoch, mode));
        }
    }

    private const UnixFileMode DefaultDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite |
        UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    public ValueTask<bool> EnsureDirectoryAsync(string path, bool apply, CancellationToken cancellationToken = default,
        FileAccessSpec? access = null)
    {
        Check(cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        lock (Host.FileLock)
        {
            path = NormalizeEnsurePath(path, requireLeaf: false);
            RequireDirectoryAncestors(path);
            RequireTrustedAncestors(path);
            if (Target.Os == TargetOs.Linux && Parent(path) is { } parent && SharedWritable(parent) &&
                access is PosixFileAccess { Owner: not null })
                throw new IOException("Explicit directory ownership under a shared writable parent is not supported.");
            var kind = Kind(path);
            if (kind == RemoteFileKind.Directory)
            {
                RequireTrustedLeaf(path);
                return ValueTask.FromResult(false);
            }
            if (kind is not null)
                throw new IOException("The target path must name a directory.");
            if (apply)
            {
                foreach (var directory in Ancestors(path).Reverse().Append(path))
                {
                    if (Kind(directory) is not null)
                        continue;
                    Host.Directories[directory] = 0;
                    if (Target.Os == TargetOs.Linux)
                        Host.Modes[directory] = DefaultDirectoryMode;
                }
            }
            return ValueTask.FromResult(true);
        }
    }

    public ValueTask<bool> EnsureSymlinkAsync(string path, string target, bool apply,
        CancellationToken cancellationToken = default, bool allowMissingParent = false)
    {
        Check(cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        lock (Host.FileLock)
        {
            path = NormalizeEnsurePath(path, requireLeaf: true);
            RequireDirectoryAncestors(path);
            RequireTrustedAncestors(path);
            if (Ancestors(path).Any(parent => Kind(parent) is null))
            {
                if (apply || !allowMissingParent)
                    throw new IOException("The link parent must exist.");
                return ValueTask.FromResult(true);
            }
            var kind = Kind(path);
            if (kind is not null and not RemoteFileKind.SymbolicLink)
                throw new IOException("The target path must name a symbolic link.");
            if (Target.Os == TargetOs.Windows)
                target = target.Replace('/', '\\');
            if (Host.Symlinks.TryGetValue(path, out var existing))
            {
                if (string.Equals(existing, target, StringComparison.Ordinal))
                    return ValueTask.FromResult(false);
                if (Target.Os == TargetOs.Windows)
                    throw new IOException("Retargeting an existing Windows symbolic link is not supported.");
                RequireTrustedLeaf(path);
            }
            if (apply)
                Host.Symlinks[path] = target;
            return ValueTask.FromResult(true);
        }
    }

    public ValueTask<CommandResult> ValidateStagedFileAsync(string stagedPath, string validateCommand,
        CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        if (!FileValidationTemplate.IsValid(validateCommand, Target.Os))
            throw new ArgumentException("Expected a standalone %s file argument.", nameof(validateCommand));
        if ((Target.Os == TargetOs.Linux && stagedPath.Any(char.IsControl)) || stagedPath.Contains('\0'))
            throw new ArgumentException("A staged path cannot contain invalid control characters.", nameof(stagedPath));
        if (Target.Os == TargetOs.Windows && ComparablePath(stagedPath).Split('/').Contains(".."))
            throw new IOException("Parent path traversal is not supported.");
        lock (Host.FileLock)
        {
            RequireRegularFileOrMissing(stagedPath);
            if (!Host.Files.ContainsKey(stagedPath))
                throw new FileNotFoundException("The staged file does not exist.", stagedPath);
        }
        const string variable = "GANTRY_VALIDATION_PATH";
        var argument = Target.Os == TargetOs.Linux ? "\"$" + variable + "\"" : "$env:" + variable;
        var command = new ShellCommand(validateCommand.Replace("%s", argument, StringComparison.Ordinal),
            new Dictionary<string, string> { [variable] = stagedPath });
        return ExecuteAsync(command, cancellationToken);
    }

    private string ComparablePath(string path) => Target.Os == TargetOs.Windows ? path.Replace('\\', '/') : path;

    private string NormalizeEnsurePath(string path, bool requireLeaf)
    {
        if (path.Any(char.IsControl))
            throw new ArgumentException("A filesystem path cannot contain control characters.", nameof(path));
        var comparable = ComparablePath(path);
        var components = comparable.Split('/');
        if (requireLeaf && components[^1] is "" or "." or "..")
            throw new ArgumentException("The path must name a filesystem entry.", nameof(path));
        if (components.Contains(".."))
            throw new IOException("Parent traversal is not supported.");
        return InMemoryTarget.NormalizePath(path, Target.Os);
    }

    private string? Parent(string path)
    {
        var comparable = ComparablePath(path);
        var separator = comparable.LastIndexOf('/');
        if (separator == -1)
            return null;
        if (separator == 0 || Target.Os == TargetOs.Windows && separator == 2 && comparable[1] == ':')
            return path[..(separator + 1)];
        return path[..separator];
    }

    private bool SharedWritable(string path) =>
        Host.Modes.TryGetValue(path, out var mode) &&
        (mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0;

    private bool TrustedOwner(string path) =>
        !Host.Ownership.TryGetValue(path, out var ownership) ||
        ownership.Owner == "root" || TargetCommands.TryPosixId(ownership.Owner, out var id) && id == 0 ||
        !Target.Elevate && ownership.Owner == Target.User;

    private void RequireTrustedAncestors(string path)
    {
        if (Target.Os != TargetOs.Linux)
            return;
        foreach (var ancestor in Ancestors(path))
        {
            if (!TrustedOwner(ancestor) || SharedWritable(ancestor) &&
                (Host.Modes[ancestor] & UnixFileMode.StickyBit) == 0)
                throw new IOException("The parent directory is not trusted.");
        }
    }

    private void RequireTrustedLeaf(string path)
    {
        if (Target.Os == TargetOs.Linux && Parent(path) is { } parent && SharedWritable(parent) &&
            !TrustedOwner(path))
            throw new IOException("The entry in the shared writable directory is not trusted.");
    }

    private IEnumerable<string> Ancestors(string path)
    {
        var comparable = InMemoryTarget.NormalizePath(path, Target.Os);
        for (var separator = comparable.LastIndexOf('/'); separator > 0;
             separator = comparable.LastIndexOf('/', separator - 1))
        {
            if (Target.Os == TargetOs.Windows && separator == 2 && comparable[1] == ':')
                yield break;
            yield return comparable[..separator];
        }
    }

    private RemoteFileKind? Kind(string path)
    {
        path = InMemoryTarget.NormalizePath(path, Target.Os);
        if (Host.Files.ContainsKey(path))
            return RemoteFileKind.File;
        if (Host.Symlinks.ContainsKey(path))
            return RemoteFileKind.SymbolicLink;
        if (Host.Directories.ContainsKey(path))
            return RemoteFileKind.Directory;
        // Tests may seed files without declaring their parent directories.
        if (path == "/" || Target.Os == TargetOs.Windows && path.Length == 3 && path[1..] == ":/")
            return RemoteFileKind.Directory;
        var prefix = path.TrimEnd('/') + "/";
        var comparison = Target.Os == TargetOs.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return Host.Files.Keys.Concat(Host.Directories.Keys).Concat(Host.Symlinks.Keys)
            .Any(candidate => InMemoryTarget.NormalizePath(candidate, Target.Os).StartsWith(prefix, comparison))
            ? RemoteFileKind.Directory : null;
    }

    private void RequireDirectoryAncestors(string path)
    {
        foreach (var ancestor in Ancestors(path))
            if (Kind(ancestor) is RemoteFileKind.File or RemoteFileKind.SymbolicLink)
                throw new IOException("The parent path must name a directory.");
    }

    private void RequireRegularFileOrMissing(string path)
    {
        RequireDirectoryAncestors(path);
        if (Kind(path) is RemoteFileKind.Directory or RemoteFileKind.SymbolicLink)
            throw new IOException("The target path must name a regular file.");
    }

    public ValueTask AtomicReplaceAsync(string stagedPath, string destinationPath, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        lock (Host.FileLock)
        {
            RequireRegularFileOrMissing(stagedPath);
            RequireRegularFileOrMissing(destinationPath);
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

    public ValueTask<bool> DeleteFileAsync(string path, bool apply, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        lock (Host.FileLock)
        {
            path = NormalizeEnsurePath(path, requireLeaf: true);
            RequireDirectoryAncestors(path);
            RequireTrustedAncestors(path);
            var kind = Kind(path);
            if (kind is null)
                return ValueTask.FromResult(false);
            if (kind is not (RemoteFileKind.File or RemoteFileKind.SymbolicLink))
                throw new IOException("The path must name a file or symbolic link.");
            RequireTrustedLeaf(path);
            if (apply)
                RemoveFileEntry(path);
            return ValueTask.FromResult(true);
        }
    }

    private void RemoveFileEntry(string path)
    {
        Host.Files.TryRemove(path, out _);
        Host.Symlinks.TryRemove(path, out _);
        Host.Modes.TryRemove(path, out _);
        Host.Ownership.TryRemove(path, out _);
        Host.AccessRules.TryRemove(path, out _);
    }

    public ValueTask ChmodAsync(string path, UnixFileMode mode, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        if (Target.Os != TargetOs.Linux)
            throw new PlatformNotSupportedException("Windows targets have ACLs.");
        lock (Host.FileLock)
        {
            RequireDirectoryAncestors(path);
            var kind = Kind(path);
            if (kind is not (RemoteFileKind.File or RemoteFileKind.Directory))
                throw new FileNotFoundException("The file or directory does not exist.", path);
            if (kind == RemoteFileKind.Directory)
                path = InMemoryTarget.NormalizePath(path, Target.Os);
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
        if (Host.NextCommandResponse(command.Script) is { } scripted)
            return scripted;

        string Arg(string key) => command.Environment?.GetValueOrDefault(key) ?? "";
        var path = Arg(TargetCommands.PathKey);
        var name = Arg(TargetCommands.NameKey);
        var argument = Arg(TargetCommands.ArgumentKey);
        var destination = Arg(TargetCommands.DestinationKey);
        switch (Arg(TargetCommands.OperationKey))
        {
            case "windows-secret-temp":
                return Success(@"C:\Users\gantry\AppData\Local\Temp");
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
                    (SystemdServiceSpec { User: null, WorkingDirectory: null } expected, null)
                        => expected.Enabled is null ? "1" : "2",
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

                if (!Enum.TryParse<ServiceAction>(argument, out var action) ||
                    action is not (ServiceAction.Start or ServiceAction.Stop or ServiceAction.Restart or ServiceAction.Reload))
                    return Failed("Unsupported service action.");
                if (action == ServiceAction.Reload)
                {
                    if (Target.Os != TargetOs.Linux)
                        return Failed("Service reload is unsupported on Windows.");
                    if (prior != ServiceState.Running)
                        return Failed("Service is not running.");
                }
                else
                {
                    if (action is ServiceAction.Stop or ServiceAction.Restart)
                    {
                        Host.Services[name] = ServiceState.Stopped;
                        if (prior == ServiceState.Running && Host.ServiceStopped is { } stopped)
                            await stopped(Host, name, cancellationToken).ConfigureAwait(false);
                    }
                    if (action != ServiceAction.Stop)
                        Host.Services[name] = ServiceState.Running;
                }
                Host.RecordServiceAction(name, action);
                return Success();
            case "posix-read":
                path = InMemoryTarget.NormalizePath(path, Target.Os);
                var ownership = Host.Ownership.GetValueOrDefault(path, ("root", "root"));
                var ownerIdentity = SimulatedPosixIdentity(ownership.Item1);
                var groupIdentity = SimulatedPosixIdentity(ownership.Item2);
                return Success($"{ownerIdentity.Name}\n{groupIdentity.Name}\n{ownerIdentity.Id}\n{groupIdentity.Id}\n");
            case "posix-set":
                path = InMemoryTarget.NormalizePath(path, Target.Os);
                var oldOwner = Host.Ownership.GetValueOrDefault(path, ("root", "root"));
                var group = Arg(TargetCommands.GroupKey);
                Host.Ownership[path] = (argument.Length > 0 ? CanonicalPosixIdentity(argument) : oldOwner.Item1,
                    group.Length > 0 ? CanonicalPosixIdentity(group) : oldOwner.Item2);
                return Success();
            case "ntfs-set":
                path = InMemoryTarget.NormalizePath(path, Target.Os);
                Host.AccessRules[path] = Arg(TargetCommands.FormatKey) == "grant"
                    ? MergeNtfsGrants(Host.AccessRules.GetValueOrDefault(path), argument)
                    : argument;
                return Success();
            case "ntfs-read":
                path = InMemoryTarget.NormalizePath(path, Target.Os);
                var currentRules = Host.AccessRules.GetValueOrDefault(path);
                var ntfsMatches = Arg(TargetCommands.FormatKey) == "grant"
                    ? NtfsGrantsSatisfied(currentRules, argument)
                    : currentRules == argument;
                return Success(ntfsMatches ? "1" : "0");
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

    private static string CanonicalPosixIdentity(string identity) =>
        TargetCommands.TryPosixId(identity, out var id) ? id.ToString(CultureInfo.InvariantCulture) : identity;

    private static (string Name, string Id) SimulatedPosixIdentity(string identity)
    {
        if (identity == "root")
            return ("root", "0");
        // The simulator has no account database, other than the well-known root account.
        if (TargetCommands.TryPosixId(identity, out var id))
            return (id == 0 ? "root" : "UNKNOWN", id.ToString(CultureInfo.InvariantCulture));
        return (identity, "-");
    }

    private sealed record SimulatedNtfsRule(string Identity, string Rights, string? Type = null);

    private static List<SimulatedNtfsRule> ParseNtfsRules(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? []
            : JsonSerializer.Deserialize<List<SimulatedNtfsRule>>(json) ?? [];

    private static HashSet<string> ParseNtfsRights(string rights)
    {
        var tokens = rights.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (tokens.Contains("FullControl"))
        {
            tokens.Add("Read");
            tokens.Add("Write");
        }
        return tokens;
    }

    private static bool NtfsGrantsSatisfied(string? existingJson, string desiredJson)
    {
        var existing = ParseNtfsRules(existingJson);
        foreach (var desired in ParseNtfsRules(desiredJson))
        {
            var effective = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rule in existing.Where(rule =>
                !string.Equals(rule.Type, "Deny", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(rule.Identity, desired.Identity, StringComparison.OrdinalIgnoreCase)))
            {
                effective.UnionWith(ParseNtfsRights(rule.Rights));
            }
            if (!ParseNtfsRights(desired.Rights).IsSubsetOf(effective))
                return false;
        }
        return true;
    }

    private static string MergeNtfsGrants(string? existingJson, string desiredJson)
    {
        var existing = ParseNtfsRules(existingJson);
        var denies = existing.Where(rule => string.Equals(rule.Type, "Deny", StringComparison.OrdinalIgnoreCase)).ToList();
        var allows = new SortedDictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in existing.Where(rule => !string.Equals(rule.Type, "Deny", StringComparison.OrdinalIgnoreCase)))
        {
            if (!allows.TryGetValue(rule.Identity, out var set))
                allows[rule.Identity] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.UnionWith(ParseNtfsRights(rule.Rights));
        }
        foreach (var desired in ParseNtfsRules(desiredJson))
        {
            if (!allows.TryGetValue(desired.Identity, out var set))
                allows[desired.Identity] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.UnionWith(ParseNtfsRights(desired.Rights));
        }

        var merged = allows.Select(entry => new SimulatedNtfsRule(
            entry.Key.ToUpperInvariant(),
            entry.Value.Contains("FullControl")
                ? "FullControl"
                : string.Join(", ", entry.Value.OrderBy(right => right, StringComparer.OrdinalIgnoreCase))))
            .Concat(denies)
            .ToArray();
        return JsonSerializer.Serialize(merged);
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
