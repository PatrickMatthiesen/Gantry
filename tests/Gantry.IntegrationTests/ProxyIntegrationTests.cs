using System.Net.Sockets;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.IntegrationTests.Fixtures;
using Gantry.Transport.Ssh;
using Xunit;

namespace Gantry.IntegrationTests;

[Collection(SshCollection.Name)]
[Trait("Category", "Proxy")]
public sealed class ProxyIntegrationTests(SshFixture fixture)
{
    [Fact]
    public async Task ProxyJumpReachesUnpublishedTargetAndClosesTheLocalForward()
    {
        var network = await fixture.CreateNetworkAsync();
        var bastion = await fixture.StartAsync(network, "bastion");
        var remote = await fixture.StartAsync(network, "target", publish: false,
            allowedUser: $"gantry@{bastion.Container.IpAddress}");
        var jump = new SshProxyConfig("jump", SshProxyKind.ProxyJump, bastion.Host)
        {
            User = "gantry",
            Port = bastion.Port,
            HostKeySha256 = bastion.Pin,
            IdentityKey = fixture.KeyPath
        };
        Assert.NotEqual(bastion.Pin, remote.Pin);
        Assert.Throws<InvalidOperationException>(() => remote.Container.GetMappedPublicPort(22));
        var target = remote.Target() with { ResolvedProxy = jump };
        TargetHost? forwarded = null;
        var transport = fixture.Transport(connected: endpoint => forwarded = endpoint);

        var jumpError = await Assert.ThrowsAsync<SshTargetConnectionException>(async () => await transport.OpenSessionAsync(
            target with { ResolvedProxy = jump with { HostKeySha256 = remote.Pin } }));
        Assert.Equal(SshConnectionFailure.HostKeyMismatch, jumpError.Failure);
        Assert.Equal(SshConnectionHop.JumpHost, jumpError.Hop);

        const string identityVariable = "GANTRY_SSH_PRIVATE_KEY";
        var previousIdentity = Environment.GetEnvironmentVariable(identityVariable);
        Environment.SetEnvironmentVariable(identityVariable, fixture.KeyPath);
        try
        {
            var pinnedTransport = new SshTargetTransport();
            var targetError = await Assert.ThrowsAsync<SshTargetConnectionException>(async () =>
                await pinnedTransport.OpenSessionAsync(target with
                {
                    Variables = new Dictionary<string, object?> { ["sshHostKeySha256"] = bastion.Pin }
                }));
            Assert.Equal(SshConnectionFailure.HostKeyMismatch, targetError.Failure);
            Assert.Equal(SshConnectionHop.ForwardedTarget, targetError.Hop);
        }
        finally
        {
            Environment.SetEnvironmentVariable(identityVariable, previousIdentity);
        }

        await using (var session = await transport.OpenSessionAsync(target))
        {
            Assert.Equal("gantry", (await SshFixture.RunAsync(session, "id -un")).StandardOutput.Trim());
            await session.WriteFileAsync("/home/gantry/via-jump", "jump"u8.ToArray());
            Assert.Equal("jump", await remote.ExecAsync("cat /home/gantry/via-jump"));
        }

        Assert.NotNull(forwarded);
        Assert.Equal("127.0.0.1", forwarded.Address);
        using var client = new TcpClient();
        var error = await Assert.ThrowsAsync<SocketException>(async () =>
            await client.ConnectAsync(forwarded.Address, forwarded.Port));
        Assert.Equal(SocketError.ConnectionRefused, error.SocketErrorCode);
    }

    [Fact]
    public async Task PamProxyUsesTheRoutedLoginAndTransfersFilesOverOneConnection()
    {
        var server = fixture.Server;
        await using var relay = new TcpFaultProxy(server.Host, server.Port);
        var pam = new SshProxyConfig("pam", SshProxyKind.PamProxy, "127.0.0.1")
        {
            Port = relay.Port,
            HostKeySha256 = server.Pin,
            IdentityKey = fixture.KeyPath,
            VaultUser = "vaultuser",
            UsernameTemplate = "{vaultUser}@{targetUser}@{targetAddress}"
        };
        var target = server.Target() with { Address = "target", ResolvedProxy = pam };
        var transport = new SshTargetTransport();

        var error = await Assert.ThrowsAsync<SshTargetConnectionException>(async () => await transport.OpenSessionAsync(
            target with { ResolvedProxy = pam with { HostKeySha256 = "SHA256:incorrect" } }));
        Assert.Equal(SshConnectionFailure.HostKeyMismatch, error.Failure);
        Assert.Equal(SshConnectionHop.PamProxy, error.Hop);
        var before = relay.ConnectionCount;
        await using var session = await transport.OpenSessionAsync(target);
        Assert.Equal("vaultuser@gantry@target",
            (await SshFixture.RunAsync(session, "id -un")).StandardOutput.Trim());

        const string path = "/home/vaultuser@gantry@target/pam-transfer";
        await session.WriteFileAsync(path, "pam"u8.ToArray());
        Assert.Equal("pam"u8.ToArray(), (await session.ReadFileAsync(path))!.Value.ToArray());
        Assert.Equal(before + 1, relay.ConnectionCount);
    }
}
