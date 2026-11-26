using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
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

        using var identity = _connectionInfo is null ? LoadDefaultIdentity() : null;
        var connection = _connectionInfo is null ? CreateDefaultConnection(target, identity!) :
            _connectionInfo(target) ?? throw new InvalidOperationException("The SSH connection factory returned no connection.");
        var ssh = new SshClient(connection);
        var sftp = new SftpClient(connection) { OperationTimeout = StartupTimeout };
        try
        {
            ssh.HostKeyReceived += (_, key) => key.CanTrust = _trustHostKey(target, key);
            sftp.HostKeyReceived += (_, key) => key.CanTrust = _trustHostKey(target, key);
            await ssh.ConnectAsync(cancellationToken).ConfigureAwait(false);
            await sftp.ConnectAsync(cancellationToken).ConfigureAwait(false);

            var shell = target.Os == TargetOs.Windows ? ShellKind.Pwsh : ShellKind.Sh;
            ValueTask<PersistentShellChannel> OpenShell(ShellKind kind, CancellationToken token) =>
                StartShellAsync(ssh, target, kind, token);

            var channel = await OpenShell(shell, cancellationToken).ConfigureAwait(false);
            return new SshTargetSession(target, channel, OpenShell, sftp, ssh);
        }
        catch
        {
            try
            {
                sftp.Dispose();
            }
            finally
            {
                ssh.Dispose();
            }
            throw;
        }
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
            await channel.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask StartInterpreterAsync(
        TargetHost target, ShellKind kind, PersistentShellChannel channel, CancellationToken cancellationToken)
    {
        if (target.Os == TargetOs.Windows)
        {
            // Start from either cmd.exe or a PowerShell default shell. A missing pwsh falls back to Windows PowerShell.
            const string start = """
                powershell.exe -NoLogo -NoProfile -NonInteractive -Command "if (Get-Command pwsh.exe -ErrorAction SilentlyContinue) { pwsh.exe -NoLogo -NoProfile -NonInteractive -Command - } else { powershell.exe -NoLogo -NoProfile -NonInteractive -Command - }"

                """;
            await channel.WriteAsync(start, cancellationToken).ConfigureAwait(false);
            return;
        }

        var interpreter = kind == ShellKind.Sh ? "sh" : "pwsh -NoLogo -NoProfile -NonInteractive -Command -";
        if (!target.Elevate)
        {
            await channel.WriteAsync($"exec {interpreter}\n", cancellationToken).ConfigureAwait(false);
            return;
        }

        var password = _sudoPassword?.Invoke(target);
        if (password is null)
        {
            await channel.WriteAsync($"if [ \"$(id -u)\" = 0 ]; then exec {interpreter}; fi; exec sudo -n -- {interpreter}\n",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        // Read the password as data and feed sudo through a pipe, separate from the shell's stdin.
        await channel.WriteAsync("IFS= read -r __gantry_password || exit 1; " +
            $"if [ \"$(id -u)\" = 0 ]; then unset __gantry_password; exec {interpreter}; fi; " +
            $"if ! sudo -n -- {interpreter} </dev/null >/dev/null 2>&1; then " +
            "printf '%s\\n' \"$__gantry_password\" | sudo -S -p '' -v || exit 1; fi; unset __gantry_password; " +
            $"sudo -n -- {interpreter}; exit $?\n",
            cancellationToken).ConfigureAwait(false);
        await channel.WritePasswordAsync(password, cancellationToken).ConfigureAwait(false);
    }

    private static ConnectionInfo CreateDefaultConnection(TargetHost target, PrivateKeyFile identity)
    {
        var user = target.User ?? Environment.UserName;
        return new ConnectionInfo(target.Address, target.Port, user, new PrivateKeyAuthenticationMethod(user, identity));
    }

    private static PrivateKeyFile LoadDefaultIdentity()
    {
        var keyPath = Environment.GetEnvironmentVariable("GANTRY_SSH_PRIVATE_KEY");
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

    private static bool TrustPinnedKey(TargetHost target, HostKeyEventArgs key)
    {
        var pin = target.Variables.TryGetValue("sshHostKeySha256", out var value)
            ? value as string
            : Environment.GetEnvironmentVariable("GANTRY_SSH_HOST_KEY_SHA256");
        if (pin?.StartsWith("SHA256:", StringComparison.Ordinal) == true)
            pin = pin[7..];
        return string.Equals(pin?.TrimEnd('='), key.FingerPrintSHA256, StringComparison.Ordinal);
    }
}
