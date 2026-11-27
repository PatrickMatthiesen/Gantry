using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;
using Gantry.IntegrationTests.Fixtures;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using Xunit;

namespace Gantry.IntegrationTests;

[Collection(SshCollection.Name)]
[Trait("Category", "Chaos")]
public sealed class ChaosIntegrationTests(SshFixture fixture)
{
    [Fact]
    public async Task LostStopReplyRestoresTheServiceOverANewSshConnection()
    {
        const string state = "/run/gantry-test";
        var server = fixture.Server;
        await server.ExecAsync($"touch {state}/running {state}/pause-stop; rm -f {state}/service-actions");
        await using var proxy = new TcpFaultProxy(server.Host, server.Port);
        var target = server.Target(elevate: true) with { Address = "127.0.0.1", Port = proxy.Port };
        var request = SshFixture.Request(target, "Recover interrupted stop", graph =>
        {
            var service = graph.Platform.Linux(new SystemdServiceSpec("gantry-fixture.service"));
            graph.Scope(new AllTargets(), scope =>
                scope.ServiceAction(service, ServiceAction.Stop, "Stop with lost reply"),
                onFailure: StepBuilder.Rescue(rescue =>
                    rescue.ServiceAction(service, ServiceAction.RestoreIfStoppedByRun, "Restore"),
                    RescueReport.Recovered));
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var apply = SshFixture.Engine(fixture.Transport()).ApplyAsync(request, cancellationToken: timeout.Token);
        try
        {
            await WaitForAsync($"grep -qx stop {state}/service-actions && test ! -e {state}/running", timeout.Token);
            // Apply first opens and closes a separate planning connection.
            Assert.Equal(2, proxy.ConnectionCount);
            proxy.DropCurrentConnection();

            var result = await apply;
            SshFixture.AssertSuccess(result);
            Assert.Contains(result.Steps, step => step.Path[^1] == "Stop with lost reply" && step.Outcome == StepOutcome.Failed);
            Assert.Contains(result.Steps, step => step.Path[^1] == "Restore" && step.Outcome == StepOutcome.Changed);
            Assert.Equal(3, proxy.ConnectionCount);
            Assert.Equal(new[] { "stop", "start" }, (await server.ExecAsync($"cat {state}/service-actions")).Split('\n'));
            await server.ExecAsync($"test -f {state}/running");
        }
        finally
        {
            await server.ExecAsync($"rm -f {state}/pause-stop");
        }
    }

    [Fact]
    public async Task LostWriteReplyCleansTheStagedFileAndPreservesTheDisconnectError()
    {
        const string path = "/etc/gantry-test/interrupted";
        const string state = "/run/gantry-test";
        var server = fixture.Server;
        await server.ExecAsync($"printf original > {path}; rm -f {state}/publish-entered; touch {state}/pause-publish");
        await using var proxy = new TcpFaultProxy(server.Host, server.Port);
        var target = server.Target(elevate: true) with { Address = "127.0.0.1", Port = proxy.Port };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var session = await fixture.Transport().OpenSessionAsync(target, timeout.Token);
        var write = session.WriteFileAsync(path, "replacement"u8.ToArray(), timeout.Token).AsTask();
        try
        {
            await WaitForAsync($"test -s {state}/publish-entered", timeout.Token);
            await server.ExecAsync($"test -f \"$(cat {state}/publish-entered)\"");
            proxy.DropCurrentConnection();

            var error = await Assert.ThrowsAsync<SshConnectionException>(() => write);
            Assert.Equal(DisconnectReason.ConnectionLost, error.DisconnectReason);
            Assert.Equal(2, proxy.ConnectionCount);
            Assert.Equal("original", await server.ExecAsync($"cat {path}"));
            Assert.Equal("", await server.ExecAsync("find /etc/gantry-test -maxdepth 1 -name '.gantry-*'"));
        }
        finally
        {
            await server.ExecAsync($"rm -f {state}/pause-publish");
        }
    }

    private async Task WaitForAsync(string condition, CancellationToken token)
    {
        while (true)
        {
            var result = await fixture.Server.Container.ExecAsync(["sh", "-c", condition], token);
            if (result.ExitCode == 0)
                return;
            await Task.Delay(50, token);
        }
    }
}
