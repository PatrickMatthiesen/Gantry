namespace Gantry.Core.Abstractions;

public enum SshConnectionFailure
{
    IdentityMissing,
    IdentityUnreadable,
    HostKeyPinMissing,
    HostKeyMismatch,
    HostKeyRejected,
    AuthenticationFailed,
    Unreachable,
    ElevationFailed,
    RunAsFailed
}

public enum SshConnectionHop
{
    Target,
    JumpHost,
    ForwardedTarget,
    PamProxy
}

/// <summary>An SSH connection failure with fixed diagnostic text safe to report to the user.</summary>
public sealed class SshTargetConnectionException(SshConnectionFailure failure, SshConnectionHop hop)
    : InvalidOperationException(Describe(failure, hop))
{
    public SshConnectionFailure Failure { get; } = failure;
    public SshConnectionHop Hop { get; } = hop;

    private static string Describe(SshConnectionFailure failure, SshConnectionHop hop)
    {
        var endpoint = hop switch
        {
            SshConnectionHop.JumpHost => "SSH jump host",
            SshConnectionHop.ForwardedTarget => "SSH target through the jump host",
            SshConnectionHop.PamProxy => "SSH PAM proxy",
            _ => "SSH target"
        };
        var identity = hop is SshConnectionHop.JumpHost or SshConnectionHop.PamProxy
            ? "Check the proxy's identityKey or GANTRY_SSH_PRIVATE_KEY."
            : "Check GANTRY_SSH_PRIVATE_KEY or the default identities in ~/.ssh.";
        var pin = hop is SshConnectionHop.JumpHost or SshConnectionHop.PamProxy
            ? "Set the proxy's hostKeySha256 from a trusted source."
            : "Set sshHostKeySha256 or GANTRY_SSH_HOST_KEY_SHA256 from a trusted source.";

        return failure switch
        {
            SshConnectionFailure.IdentityMissing => $"The {endpoint} identity file is missing. {identity}",
            SshConnectionFailure.IdentityUnreadable =>
                $"Could not load the {endpoint} identity. Check file permissions and key format. " +
                $"For a passphrase-protected key, configure a transport with a credential provider. {identity}",
            SshConnectionFailure.HostKeyPinMissing => $"The {endpoint} has no host key pin. {pin}",
            SshConnectionFailure.HostKeyMismatch =>
                $"The {endpoint} presented a host key that differs from its pin. Verify the fingerprint through a trusted channel before updating the pin.",
            SshConnectionFailure.HostKeyRejected =>
                $"The host key trust callback rejected the {endpoint}. Verify the fingerprint and review the callback.",
            SshConnectionFailure.AuthenticationFailed =>
                $"Authentication failed for the {endpoint}. Check the configured login and confirm that it authorizes the configured credential.",
            SshConnectionFailure.Unreachable when hop == SshConnectionHop.ForwardedTarget =>
                "Could not reach the SSH target through the jump host. Check that the jump host allows forwarding and can reach the target's SSH port.",
            SshConnectionFailure.Unreachable =>
                $"Could not reach the {endpoint}. Check DNS, routing, firewall rules and the SSH listener.",
            SshConnectionFailure.ElevationFailed =>
                "Could not start an elevated Linux SSH shell. Check that the login can run the session shell with sudo without a TTY, " +
                "and check the sudo credential if the transport supplies one. Set elevate: false for targets that run without elevation.",
            SshConnectionFailure.RunAsFailed =>
                "Could not verify the requested Linux account for the SSH shell. Check that the account exists and that sudo allows the SSH login " +
                "to start the session shell as that account without a TTY. Check the sudo credential if the transport supplies one.",
            _ => "Could not connect to the SSH target."
        };
    }
}
