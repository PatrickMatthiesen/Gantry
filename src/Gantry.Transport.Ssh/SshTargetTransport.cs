using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Gantry.Transport.Ssh;

public sealed class SshTargetTransport : ITargetTransport
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(30);
    private readonly Func<TargetHost, ConnectionInfo>? _connectionInfo;
    private readonly Func<TargetHost, HostKeyEventArgs, bool> _trustHostKey;
    private readonly Func<TargetHost, string?>? _sudoPassword;

    /// <summary>
    /// Uses the SSH identity at GANTRY_SSH_PRIVATE_KEY or a default .ssh identity.
    /// Pins the host using the target's sshHostKeySha256 variable or GANTRY_SSH_HOST_KEY_SHA256.
    /// </summary>
    public SshTargetTransport() => _trustHostKey = TrustPinnedKey;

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

    public async ValueTask<ITargetSession> OpenSessionAsync(TargetHost target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        cancellationToken.ThrowIfCancellationRequested();
        if (target.Os is not (TargetOs.Linux or TargetOs.Windows))
            throw new NotSupportedException("The SSH transport supports Linux and Windows targets.");

        var plan = BuildConnectionPlan(target);
        var pam = target.ResolvedProxy?.Kind == SshProxyKind.PamProxy;
        var endpoint = plan.Target;
        SshClient? bastion = null;
        ForwardedPortLocal? forward = null;
        SshClient? ssh = null;
        SftpClient? sftp = null;
        try
        {
            if (plan.Bastion is { } jump)
            {
                using var jumpIdentity = LoadIdentity(jump.IdentityKey);
                bastion = new SshClient(CreateConnection(jump, jumpIdentity));
                bastion.HostKeyReceived += (_, key) => key.CanTrust = MatchesPin(jump.HostKeySha256, key);
                await bastion.ConnectAsync(cancellationToken).ConfigureAwait(false);

                forward = new ForwardedPortLocal("127.0.0.1", 0, endpoint.Host, (uint)endpoint.Port);
                bastion.AddForwardedPort(forward);
                forward.Start();
                endpoint = endpoint with { Host = forward.BoundHost, Port = (int)forward.BoundPort };
            }

            using var identity = pam || _connectionInfo is null ? LoadIdentity(endpoint.IdentityKey) : null;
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

            bool TrustTarget(HostKeyEventArgs key) => pam
                ? MatchesPin(plan.Target.HostKeySha256, key)
                : _trustHostKey(target, key);

            var connection = TargetConnection();
            var shellClient = new SshClient(connection);
            ssh = shellClient;
            ssh.HostKeyReceived += (_, key) => key.CanTrust = TrustTarget(key);
            await ssh.ConnectAsync(cancellationToken).ConfigureAwait(false);
            if (plan.FileTransfer == FileTransferMode.Sftp)
            {
                sftp = new SftpClient(connection) { OperationTimeout = StartupTimeout };
                sftp.HostKeyReceived += (_, key) => key.CanTrust = TrustTarget(key);
                await sftp.ConnectAsync(cancellationToken).ConfigureAwait(false);
            }

            var shell = target.Os == TargetOs.Windows ? ShellKind.Pwsh : ShellKind.Sh;
            ValueTask<PersistentShellChannel> OpenShell(ShellKind kind, CancellationToken token) =>
                StartShellAsync(shellClient, target, kind, token);

            var channel = await OpenShell(shell, cancellationToken).ConfigureAwait(false);
            return new SshTargetSession(target, channel, OpenShell, sftp, ssh, bastion: bastion, forward: forward,
                reopenSession: token => OpenSessionAsync(target, token));
        }
        catch
        {
            try { SshTargetSession.DisposeConnections(sftp, ssh, bastion, forward); }
            catch (Exception error) when (SshTargetSession.IsExpectedCleanupFailure(error))
            {
                // Keep the original connection failure, including authentication and host-key errors.
            }
            throw;
        }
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
        SshClient ssh, TargetHost target, ShellKind kind, CancellationToken cancellationToken)
    {
        if (kind is not (ShellKind.Sh or ShellKind.Pwsh))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (target.Os == TargetOs.Windows && kind != ShellKind.Pwsh)
            throw new NotSupportedException("The Windows SSH transport requires PowerShell.");

        var stream = await Task.Run(() => ssh.CreateShellStreamNoTerminal(16 * 1024), cancellationToken)
            .ConfigureAwait(false);
        var channel = new PersistentShellChannel(stream, kind);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(StartupTimeout);
            var token = timeout.Token;
            using (token.UnsafeRegister(static state => ((ShellStream)state!).Dispose(), stream))
            {
                await StartInterpreterAsync(target, kind, channel, token).ConfigureAwait(false);
                var check = kind == ShellKind.Sh ? "id -u" : ShellProtocol.WindowsInitialization +
                    (target.Os == TargetOs.Linux ? "id -u" : "'ready'");
                var probe = await channel.ExecuteAsync(new ShellCommand(check), cancellationToken: token).ConfigureAwait(false);
                if (probe.ExitCode != 0)
                    throw new InvalidOperationException("The SSH shell could not be initialized.");
                if (target.Os == TargetOs.Linux && target.Elevate && probe.StandardOutput.Trim() != "0")
                    throw new UnauthorizedAccessException("The SSH shell could not start with sudo.");
            }

            return channel;
        }
        catch
        {
            try { await channel.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) when (SshTargetSession.IsExpectedCleanupFailure(error))
            {
                // Keep the original initialization failure.
            }
            throw;
        }
    }

    private async ValueTask StartInterpreterAsync(
        TargetHost target, ShellKind kind, PersistentShellChannel channel, CancellationToken cancellationToken)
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
            var command = $"sh -c {ShellProtocol.QuoteSh($"{StartupMarker(ready)}; exec {interpreter}")}";
            var password = target.Elevate ? _sudoPassword?.Invoke(target) : null;
            if (!target.Elevate)
            {
                await channel.WriteAsync($"exec {command}\n", cancellationToken).ConfigureAwait(false);
            }
            else if (password is null)
            {
                await channel.WriteAsync($"if [ \"$(id -u)\" = 0 ]; then exec {command}; fi; exec sudo -n -- {command}\n",
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var input = Guid.NewGuid().ToString("N");
                var marker = "gantry-" + Guid.NewGuid().ToString("N");
                await channel.WriteAsync($"{StartupMarker(input)}; {PasswordSudoCommand(command, marker)}",
                    cancellationToken).ConfigureAwait(false);
                await channel.WaitForStartupAsync(input, cancellationToken).ConfigureAwait(false);
                await channel.WritePasswordAsync(password, cancellationToken).ConfigureAwait(false);
                await channel.WriteAsync(marker + "\n", cancellationToken).ConfigureAwait(false);
            }
        }

        await channel.WaitForStartupAsync(ready, cancellationToken).ConfigureAwait(false);
    }

    private static string StartupMarker(string marker) => $"printf '\\036%s\\037' '{marker}'";

    internal static string PasswordSudoCommand(string interpreter, string marker)
    {
        // If sudo skips the password read, the elevated wrapper consumes the unused line.
        var wrapper = "while IFS= read -r line; do " +
            "[ \"$line\" = \"$1\" ] && { unset line; shift; exec \"$@\"; }; done; exit 1";
        var command = $"sh -c {ShellProtocol.QuoteSh(wrapper)} sh {ShellProtocol.QuoteSh(marker)} {interpreter}";
        return $"if [ \"$(id -u)\" = 0 ]; then exec {command}; fi; exec sudo -S -p '' -- {command}\n";
    }

    private static ConnectionInfo CreateConnection(SshEndpoint endpoint, PrivateKeyFile identity)
    {
        var connection = new ConnectionInfo(endpoint.Host, endpoint.Port, endpoint.User,
            new PrivateKeyAuthenticationMethod(endpoint.User, identity));
        if (endpoint.Timeout is { } timeout)
            connection.Timeout = timeout;
        return connection;
    }

    private static PrivateKeyFile LoadIdentity(string? keyPath)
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
            throw new InvalidOperationException("Configure an SSH identity with GANTRY_SSH_PRIVATE_KEY.");

        return new PrivateKeyFile(keyPath);
    }

    private static string? TargetPin(TargetHost target) =>
        target.Variables.TryGetValue("sshHostKeySha256", out var value)
            ? value as string
            : Environment.GetEnvironmentVariable("GANTRY_SSH_HOST_KEY_SHA256");

    private static bool TrustPinnedKey(TargetHost target, HostKeyEventArgs key) => MatchesPin(TargetPin(target), key);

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
