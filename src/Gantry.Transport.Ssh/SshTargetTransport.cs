using System.Net.Sockets;
using System.Security.Cryptography;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace Gantry.Transport.Ssh;

public sealed partial class SshTargetTransport : IPreflightTargetTransport
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(30);
    private readonly Func<TargetHost, ConnectionInfo>? _connectionInfo;
    private readonly Func<TargetHost, HostKeyEventArgs, bool>? _trustHostKey;
    private readonly Func<TargetHost, string?>? _sudoPassword;

    /// <summary>
    /// Uses the SSH identity at GANTRY_SSH_PRIVATE_KEY or a default .ssh identity.
    /// Pins the host using the target's sshHostKeySha256 variable or GANTRY_SSH_HOST_KEY_SHA256.
    /// </summary>
    public SshTargetTransport() { }

    public SshTargetTransport(
        Func<TargetHost, ConnectionInfo> connectionInfo,
        Func<TargetHost, HostKeyEventArgs, bool> trustHostKey,
        Func<TargetHost, string?>? sudoPassword = null)
    {
        ArgumentNullException.ThrowIfNull(connectionInfo);
        ArgumentNullException.ThrowIfNull(trustHostKey);
        _connectionInfo = connectionInfo;
        _trustHostKey = trustHostKey;
        _sudoPassword = sudoPassword;
    }

    public async ValueTask<ITargetSession> OpenSessionAsync(TargetHost target, CancellationToken cancellationToken = default) =>
        (await OpenSessionCoreAsync(target, cancellationToken).ConfigureAwait(false)).Session;

    public async ValueTask<ITargetSession> OpenRunAsSessionAsync(TargetHost target, string user,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        RunAsAccount.Validate(user);
        if (target.Os != TargetOs.Linux)
            throw new NotSupportedException("Named SSH sessions require Linux.");
        return (await OpenSessionCoreAsync(target with { Elevate = false }, cancellationToken, runAsUser: user)
            .ConfigureAwait(false)).Session;
    }

    private async ValueTask<PreflightTargetSession> OpenSessionCoreAsync(TargetHost target, CancellationToken cancellationToken,
        bool retainConnection = false, SshPreflightConnection? previous = null, string? runAsUser = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        cancellationToken.ThrowIfCancellationRequested();
        if (target.Os is not (TargetOs.Linux or TargetOs.Windows))
            throw new NotSupportedException("The SSH transport supports Linux and Windows targets.");

        var plan = BuildConnectionPlan(target);
        var pam = target.ResolvedProxy?.Kind == SshProxyKind.PamProxy;
        var targetHop = pam ? SshConnectionHop.PamProxy :
            plan.Bastion is null ? SshConnectionHop.Target : SshConnectionHop.ForwardedTarget;
        var useTargetPin = pam || _trustHostKey is null;
        if (plan.Bastion is { } bastionEndpoint)
            RequirePin(bastionEndpoint.HostKeySha256, SshConnectionHop.JumpHost);
        if (useTargetPin)
            RequirePin(plan.Target.HostKeySha256, targetHop);

        using var jumpIdentity = plan.Bastion is { } jumpEndpoint
            ? LoadIdentity(jumpEndpoint.IdentityKey, SshConnectionHop.JumpHost)
            : null;
        using var identity = pam || _connectionInfo is null ? LoadIdentity(plan.Target.IdentityKey, targetHop) : null;
        var binding = retainConnection || previous is not null
            ? ConnectionBinding.From(target, plan, identity!, jumpIdentity)
            : null;

        if (previous is not null)
        {
            if (previous.Take(this, binding!) is { } connected)
                return await OpenApplyWithFallbackAsync(() => OpenAttemptAsync(connected), () => OpenAttemptAsync(null),
                    cancellationToken).ConfigureAwait(false);
            await previous.DisposeAsync().ConfigureAwait(false);
        }
        return await OpenAttemptAsync(null).ConfigureAwait(false);

        async ValueTask<PreflightTargetSession> OpenAttemptAsync(ConnectedClients? connected)
        {
            var endpoint = plan.Target;
            var bastion = connected?.Bastion;
            var forward = connected?.Forward;
            var ssh = connected?.Target;
            SftpClient? sftp = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (connected is null && plan.Bastion is { } jump)
                {
                    bastion = new SshClient(CreateConnection(jump, jumpIdentity!));
                    await ConnectAsync(bastion, key => MatchesPin(jump.HostKeySha256, key), SshConnectionHop.JumpHost,
                        usesPin: true, cancellationToken).ConfigureAwait(false);

                    forward = new ForwardedPortLocal("127.0.0.1", 0, endpoint.Host, (uint)endpoint.Port);
                    bastion.AddForwardedPort(forward);
                    forward.Start();
                }
                if (forward is not null)
                    endpoint = endpoint with { Host = forward.BoundHost, Port = (int)forward.BoundPort };

                ConnectionInfo TargetConnection()
                {
                    if (identity is not null)
                        return CreateConnection(endpoint, identity);

                    var routedTarget = forward is null ? target : target with { Address = endpoint.Host, Port = endpoint.Port };
                    var connection = _connectionInfo!(routedTarget)
                        ?? throw new InvalidOperationException("The SSH connection factory returned no connection.");
                    if (forward is not null && (connection.Host != endpoint.Host || connection.Port != endpoint.Port))
                        throw new InvalidOperationException("The SSH connection factory must use the forwarded endpoint.");
                    return connection;
                }

                bool TrustTarget(HostKeyEventArgs key) => useTargetPin
                    ? MatchesPin(plan.Target.HostKeySha256, key)
                    : _trustHostKey!(target, key);

                var connection = ssh is null || plan.FileTransfer == FileTransferMode.Sftp ? TargetConnection() : null;
                if (ssh is null)
                {
                    ssh = new SshClient(connection!);
                    await ConnectAsync(ssh, TrustTarget, targetHop, useTargetPin, cancellationToken).ConfigureAwait(false);
                }
                if (plan.FileTransfer == FileTransferMode.Sftp)
                {
                    sftp = new SftpClient(connection!) { OperationTimeout = StartupTimeout };
                    await ConnectAsync(sftp, TrustTarget, targetHop, useTargetPin, cancellationToken).ConfigureAwait(false);
                }

                var shellClient = ssh;
                var shell = target.Os == TargetOs.Windows ? ShellKind.Pwsh : ShellKind.Sh;
                ValueTask<PersistentShellChannel> OpenShell(ShellKind kind, CancellationToken token) =>
                    StartShellAsync(shellClient, target, targetHop, kind, token, runAsUser);

                var channel = await OpenShell(shell, cancellationToken).ConfigureAwait(false);
                var handoff = retainConnection
                    ? new SshPreflightConnection(this, binding!, new ConnectedClients(ssh, bastion, forward))
                    : null;
                var session = new SshTargetSession(target, channel, OpenShell, sftp,
                    ownedSsh: handoff is null ? ssh : null, bastion: handoff is null ? bastion : null,
                    forward: handoff is null ? forward : null,
                    reopenSession: token => runAsUser is null
                        ? OpenSessionAsync(target, token)
                        : OpenRunAsSessionAsync(target, runAsUser, token),
                    finishPreflight: handoff is null ? null : handoff.FinishPreflight, runAsUser: runAsUser);
                return new(session, handoff);
            }
            catch
            {
                try { SshTargetSession.DisposeConnections(sftp, ssh, bastion, forward); }
                catch (Exception error) when (SshTargetSession.IsExpectedCleanupFailure(error))
                {
                    // Keep the original connection failure, including authentication and host-key errors.
                }
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
        }
    }

    private static async Task ConnectAsync(BaseClient client, Func<HostKeyEventArgs, bool> trustHostKey,
        SshConnectionHop hop, bool usesPin, CancellationToken cancellationToken)
    {
        var rejected = 0;
        client.HostKeyReceived += (_, key) =>
        {
            key.CanTrust = trustHostKey(key);
            if (!key.CanTrust)
                Volatile.Write(ref rejected, 1);
        };
        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ClassifyConnectionFailure(error, Volatile.Read(ref rejected) != 0, usesPin) is { } failure)
                throw new SshTargetConnectionException(failure, hop);
            throw;
        }
    }

    internal static SshConnectionFailure? ClassifyConnectionFailure(Exception error, bool hostKeyRejected, bool usesPin)
    {
        if (error is OperationCanceledException)
            return null;
        if (hostKeyRejected)
            return usesPin ? SshConnectionFailure.HostKeyMismatch : SshConnectionFailure.HostKeyRejected;

        return error switch
        {
            SshAuthenticationException => SshConnectionFailure.AuthenticationFailed,
            SocketException or EndOfStreamException or TimeoutException or SshOperationTimeoutException or ProxyException
                => SshConnectionFailure.Unreachable,
            SshConnectionException
            {
                DisconnectReason: DisconnectReason.None or DisconnectReason.ConnectionLost or
                    DisconnectReason.ServiceNotAvailable or DisconnectReason.TooManyConnections
            } => SshConnectionFailure.Unreachable,
            _ => null
        };
    }

    internal static SshConnectionPlan BuildConnectionPlan(TargetHost target)
    {
        var proxy = target.ResolvedProxy;
        var user = target.User ?? Environment.UserName;
        var endpoint = new SshEndpoint(target.Address, target.Port, user, TargetPin(target));
        SshEndpoint? bastion = null;
        if (proxy is not null)
        {
            var proxyEndpoint = new SshEndpoint(proxy.Host, proxy.Port, proxy.User ?? user, proxy.HostKeySha256,
                proxy.ResolveIdentityKeyPath(), TimeSpan.FromSeconds(proxy.ConnectTimeoutSeconds));
            switch (proxy.Kind)
            {
                case SshProxyKind.PamProxy:
                    endpoint = proxyEndpoint with
                    {
                        User = PamUsernameFormatter.Format(proxy, user, target.Address, target.Port)
                    };
                    break;
                case SshProxyKind.ProxyJump:
                    bastion = proxyEndpoint;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(target), proxy.Kind, "Unknown SSH proxy kind.");
            }
        }

        var fileTransfer = target.Os == TargetOs.Linux ? FileTransferMode.Shell : proxy?.FileTransfer switch
        {
            FileTransferMode.Shell => FileTransferMode.Shell,
            FileTransferMode.Sftp => FileTransferMode.Sftp,
            _ => proxy?.Kind == SshProxyKind.PamProxy ? FileTransferMode.Shell : FileTransferMode.Sftp
        };
        return new SshConnectionPlan(endpoint, bastion, fileTransfer);
    }

    private async ValueTask<PersistentShellChannel> StartShellAsync(
        SshClient ssh, TargetHost target, SshConnectionHop hop, ShellKind kind, CancellationToken cancellationToken,
        string? runAsUser)
    {
        if (kind is not (ShellKind.Sh or ShellKind.Pwsh))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (target.Os == TargetOs.Windows && kind != ShellKind.Pwsh)
            throw new NotSupportedException("The Windows SSH transport requires PowerShell.");

        var stream = await Task.Run(() => ssh.CreateShellStreamNoTerminal(16 * 1024), cancellationToken)
            .ConfigureAwait(false);
        var channel = new PersistentShellChannel(stream, kind);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(StartupTimeout);
        var token = timeout.Token;
        try
        {
            using (token.Register(() => AbortShellStartup(ssh, stream)))
            {
                await StartInterpreterAsync(target, hop, kind, channel, token, runAsUser).ConfigureAwait(false);
                var check = runAsUser is not null ? SshTargetSession.RunAsProbe :
                    target.Os == TargetOs.Linux ? "id -u" : "'ready'";
                if (kind == ShellKind.Pwsh)
                    check = ShellProtocol.WindowsInitialization + check;
                var probe = await channel.ExecuteStartupProbeAsync(new ShellCommand(check), token).ConfigureAwait(false);
                if (runAsUser is not null && !SshTargetSession.MatchesRunAsAccount(probe, runAsUser))
                    throw new SshTargetConnectionException(SshConnectionFailure.RunAsFailed, hop);
                if (probe.ExitCode != 0)
                    throw new InvalidOperationException("The SSH shell could not be initialized.");
                if (target.Os == TargetOs.Linux && target.Elevate && probe.StandardOutput.Trim() != "0")
                    throw new SshTargetConnectionException(SshConnectionFailure.ElevationFailed, hop);
            }

            token.ThrowIfCancellationRequested();
            return channel;
        }
        catch
        {
            AbortShellStartup(ssh, stream);
            try { await channel.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) when (SshTargetSession.IsExpectedCleanupFailure(error))
            {
                // Keep the original initialization failure.
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (token.IsCancellationRequested && target.Os == TargetOs.Linux && (target.Elevate || runAsUser is not null))
                throw new SshTargetConnectionException(PrivilegeStartupFailure(runAsUser), hop);
            throw;
        }
    }

    private static void AbortShellStartup(SshClient ssh, ShellStream stream)
    {
        try
        {
            // Stop the SSH receive thread before closing an active stream. SSH.NET takes the stream
            // and channel locks in opposite orders during local disposal and server-initiated close.
            if (stream.CanWrite)
                ssh.Disconnect();
            stream.Dispose();
        }
        catch (Exception error) when (SshTargetSession.IsExpectedCleanupFailure(error)) { }
    }

    internal async ValueTask StartInterpreterAsync(
        TargetHost target, SshConnectionHop hop, ShellKind kind, PersistentShellChannel channel,
        CancellationToken cancellationToken, string? runAsUser = null)
    {
        // Wait until the default shell has consumed the launch command before sending more stdin.
        var ready = Guid.NewGuid().ToString("N");
        if (target.Os == TargetOs.Windows)
        {
            // Start from either cmd.exe or a PowerShell default shell. A missing pwsh falls back to Windows PowerShell.
            var start = $$"""
                powershell.exe -NoLogo -NoProfile -NonInteractive -Command "[Console]::Write([char]30 + '{{ready}}' + [char]31); if (Get-Command pwsh.exe -ErrorAction SilentlyContinue) { pwsh.exe -NoLogo -NoProfile -NonInteractive -Command - } else { powershell.exe -NoLogo -NoProfile -NonInteractive -Command - }"

                """;
            await channel.WriteAsync(start, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var interpreter = kind == ShellKind.Sh ? "sh" : "pwsh -NoLogo -NoProfile -NonInteractive -Command -";
            var useSudo = target.Elevate || runAsUser is not null;
            var readyMarker = useSudo ? ready + ":ready" : ready;
            var command = $"sh -c {ShellProtocol.QuoteSh($"{StartupMarker(readyMarker)}; exec {interpreter}")}";
            if (!useSudo)
            {
                await channel.WriteAsync($"exec {command}\n", cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await StartPrivilegedInterpreterAsync(target, hop, channel, command, ready, runAsUser, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
        }

        await channel.WaitForStartupAsync(ready, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask StartPrivilegedInterpreterAsync(TargetHost target, SshConnectionHop hop,
        PersistentShellChannel channel, string command, string marker, string? runAsUser, CancellationToken token)
    {
        var password = _sudoPassword?.Invoke(target);
        var failure = PrivilegeStartupFailure(runAsUser);
        var options = password is null ? "-n" : $"-S -p \"$({StartupMarker(marker + ":password")})\"";
        var launch = SudoCommand(command, options, runAsUser);
        await channel.WriteAsync(ElevationLaunch(launch, marker), token).ConfigureAwait(false);

        while (true)
        {
            switch (await channel.ReadPrivilegeStartupStatusAsync(marker, token).ConfigureAwait(false))
            {
                case "ready":
                    return;
                case "failed":
                    // The launcher exits after this frame. Let SSH.NET finish the remote close.
                    await channel.WaitForStartupExitAsync(token).ConfigureAwait(false);
                    throw new SshTargetConnectionException(failure, hop);
                case "password" when password is not null:
                    try { await channel.WritePasswordAsync(password, token).ConfigureAwait(false); }
                    catch (ArgumentException error) when (error.ParamName == nameof(password))
                    {
                        throw new SshTargetConnectionException(failure, hop);
                    }
                    catch (ObjectDisposedException) when (!token.IsCancellationRequested)
                    {
                        // Sudo can exit after the prompt. Read its buffered failure frame.
                    }
                    password = null;
                    break;
                case "password":
                    throw new SshTargetConnectionException(failure, hop);
                default:
                    throw new InvalidDataException("The SSH shell returned an invalid startup frame.");
            }
        }
    }

    private static string StartupMarker(string marker) => $"printf '\\036%s\\037' '{marker}'";

    // Report sudo's exit in the outer shell and put its stderr prompt on the SSH data channel.
    private static string ElevationLaunch(string command, string marker) =>
        $"( {command} ) 2>&1 || :; {StartupMarker(marker + ":failed")}; exit\n";

    private static SshConnectionFailure PrivilegeStartupFailure(string? runAsUser) =>
        runAsUser is null ? SshConnectionFailure.ElevationFailed : SshConnectionFailure.RunAsFailed;

    private static string SudoCommand(string command, string options, string? runAsUser) => runAsUser is null
        ? $"if [ \"$(id -u)\" = 0 ]; then exec {command}; fi; exec sudo {options} -- {command}"
        : $"exec sudo {options} -u {ShellProtocol.QuoteSh(runAsUser)} -- {command}";

    private static ConnectionInfo CreateConnection(SshEndpoint endpoint, PrivateKeyFile identity)
    {
        var connection = new ConnectionInfo(endpoint.Host, endpoint.Port, endpoint.User,
            new PrivateKeyAuthenticationMethod(endpoint.User, identity));
        if (endpoint.Timeout is { } timeout)
            connection.Timeout = timeout;
        return connection;
    }

    private static PrivateKeyFile LoadIdentity(string? keyPath, SshConnectionHop hop)
    {
        keyPath ??= Environment.GetEnvironmentVariable("GANTRY_SSH_PRIVATE_KEY");
        if (string.IsNullOrWhiteSpace(keyPath))
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
            keyPath = new[] { "id_ed25519", "id_ecdsa", "id_rsa" }
                .Select(file => Path.Combine(directory, file))
                .FirstOrDefault(File.Exists);
        }
        if (keyPath is null)
            throw new SshTargetConnectionException(SshConnectionFailure.IdentityMissing, hop);

        try
        {
            return new PrivateKeyFile(keyPath);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new SshTargetConnectionException(SshConnectionFailure.IdentityMissing, hop);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or FormatException or CryptographicException or SshException)
        {
            throw new SshTargetConnectionException(SshConnectionFailure.IdentityUnreadable, hop);
        }
    }

    private static string? TargetPin(TargetHost target) =>
        target.Variables.TryGetValue("sshHostKeySha256", out var value)
            ? value as string
            : Environment.GetEnvironmentVariable("GANTRY_SSH_HOST_KEY_SHA256");

    private static void RequirePin(string? pin, SshConnectionHop hop)
    {
        if (string.IsNullOrWhiteSpace(pin))
            throw new SshTargetConnectionException(SshConnectionFailure.HostKeyPinMissing, hop);
    }

    private static bool MatchesPin(string? pin, HostKeyEventArgs key)
    {
        if (pin?.StartsWith("SHA256:", StringComparison.Ordinal) == true)
            pin = pin[7..];
        return string.Equals(pin?.TrimEnd('='), key.FingerPrintSHA256, StringComparison.Ordinal);
    }
}

internal sealed record SshEndpoint(string Host, int Port, string User, string? HostKeySha256,
    string? IdentityKey = null, TimeSpan? Timeout = null);

internal sealed record SshConnectionPlan(SshEndpoint Target, SshEndpoint? Bastion, FileTransferMode FileTransfer);
