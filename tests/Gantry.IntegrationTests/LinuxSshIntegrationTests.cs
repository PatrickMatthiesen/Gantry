using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Platform;
using Gantry.IntegrationTests.Fixtures;
using Gantry.Transport.Ssh;
using Renci.SshNet.Common;
using Xunit;

namespace Gantry.IntegrationTests;

[Collection(SshCollection.Name)]
[Trait("Category", "LinuxSsh")]
public sealed class LinuxSshIntegrationTests(SshFixture fixture)
{
    [Fact]
    public async Task DefaultTransportAcceptsTheRealHostKeyAndRejectsAnIncorrectPin()
    {
        const string identityVariable = "GANTRY_SSH_PRIVATE_KEY";
        var previous = Environment.GetEnvironmentVariable(identityVariable);
        Environment.SetEnvironmentVariable(identityVariable, fixture.KeyPath);
        try
        {
            var target = fixture.Server.Target();
            var transport = new SshTargetTransport();
            await using (var session = await transport.OpenSessionAsync(target))
                Assert.Equal("gantry", (await SshFixture.RunAsync(session, "id -un")).StandardOutput.Trim());

            await Assert.ThrowsAsync<SshConnectionException>(async () => await transport.OpenSessionAsync(target with
            {
                Variables = new Dictionary<string, object?> { ["sshHostKeySha256"] = "SHA256:incorrect" }
            }));
        }
        finally
        {
            Environment.SetEnvironmentVariable(identityVariable, previous);
        }
    }

    [Theory]
    [InlineData("gantry", false)]
    [InlineData("gantrypw", true)]
    public async Task SudoElevatesThePersistentShell(string user, bool requiresPassword)
    {
        var target = fixture.Server.Target(user);
        await using (var session = await fixture.Transport().OpenSessionAsync(target))
        {
            Assert.False(await session.CheckElevationAsync());
            var probe = await session.ExecuteAsync(new ShellCommand("sudo -n -- id -u"));
            if (requiresPassword)
            {
                Assert.NotEqual(0, probe.ExitCode);
                Assert.Contains("password is required", probe.StandardError);
            }
            else
            {
                Assert.Equal(0, probe.ExitCode);
                Assert.Equal("0", probe.StandardOutput.Trim());
            }
        }

        var transport = fixture.Transport(requiresPassword ? _ => fixture.SudoPassword : null);
        await using var elevated = await transport.OpenSessionAsync(target with { Elevate = true });
        Assert.True(await elevated.CheckElevationAsync());
        Assert.Equal("0", (await SshFixture.RunAsync(elevated, "id -u")).StandardOutput.Trim());

        if (requiresPassword)
        {
            // A second shell on the same SSH connection must authenticate again.
            await using var child = await elevated.OpenChildSessionAsync("second sudo");
            Assert.True(await child.CheckElevationAsync());
        }
    }

    [Fact]
    public async Task ElevatedApplyStripsPrivilegeBitsAndReconcilesFilesAndServiceIdempotently()
    {
        const string writePath = "/etc/gantry-test/managed";
        const string transformPath = "/etc/gantry-test/transform";
        var server = fixture.Server;
        await server.ExecAsync($"""
            printf old > {writePath}
            chmod 6750 {writePath}
            printf base > {transformPath}
            rm -f /run/gantry-test/running
            """);
        var target = server.Target(elevate: true);
        var transport = fixture.Transport();
        await using (var unprivileged = await transport.OpenSessionAsync(server.Target()))
            await Assert.ThrowsAsync<IOException>(async () => await unprivileged.WriteFileAsync(writePath, "denied"u8.ToArray()));

        var request = SshFixture.Request(target, "Reconcile Linux", graph =>
        {
            graph.WriteFile(graph.Platform.Linux(writePath), "managed"u8.ToArray(), name: "Write");
            graph.TransformFile(graph.Platform.Linux(transformPath), bytes =>
                Encoding.UTF8.GetString(bytes!.Value.Span) == "base-ready" ? bytes.Value : "base-ready"u8.ToArray(),
                name: "Transform");
            var service = graph.Platform.Linux(new SystemdServiceSpec("gantry-fixture.service"));
            graph.ServiceEnsure(service, name: "Ensure running");
            graph.Assert(graph.Compute(graph.ReadService(service), state => state == ServiceState.Running));
        });
        var engine = SshFixture.Engine(transport);

        var first = await engine.ApplyAsync(request);
        SshFixture.AssertSuccess(first);
        Assert.Equal(3, first.Steps.Count(step => step.Outcome == StepOutcome.Changed));
        Assert.Equal("0 750", await server.ExecAsync($"stat -c '%u %a' {writePath}"));
        Assert.Equal("managed", await server.ExecAsync($"cat {writePath}"));
        Assert.Equal("base-ready", await server.ExecAsync($"cat {transformPath}"));
        Assert.Contains("util-linux", await server.ExecAsync("flock --version"));

        var second = await engine.ApplyAsync(request);
        SshFixture.AssertSuccess(second);
        Assert.DoesNotContain(second.Steps, step => step.Outcome == StepOutcome.Changed);
    }

    [Fact]
    public async Task WriteRejectsSymlinkDestinationWithoutChangingItsReferent()
    {
        var server = fixture.Server;
        await server.ExecAsync("""
            printf 'original' > /etc/gantry-test/referent
            ln -s referent /etc/gantry-test/link
            """);
        await using var session = await fixture.Transport().OpenSessionAsync(server.Target(elevate: true));

        await Assert.ThrowsAsync<IOException>(async () =>
            await session.WriteFileAsync("/etc/gantry-test/link", "replacement"u8.ToArray()));

        Assert.Equal("referent", await server.ExecAsync("readlink /etc/gantry-test/link"));
        Assert.Equal("original", await server.ExecAsync("cat /etc/gantry-test/referent"));
    }

    [Fact]
    public async Task ErrexitStopsTheScriptAndKeepsTheSshSessionUsable()
    {
        await using var session = await fixture.Transport().OpenSessionAsync(fixture.Server.Target());

        var result = await session.ExecuteAsync(new ShellCommand("set -e\nfalse\necho should-not-run"));
        Assert.Equal(1, result.ExitCode);
        Assert.DoesNotContain("should-not-run", result.StandardOutput);

        var next = await SshFixture.RunAsync(session, "false; echo still-connected");
        Assert.Equal("still-connected", next.StandardOutput.Trim());
    }

    [Fact]
    public async Task SessionInitRunsOnceAndPersistentChildStateIsIsolated()
    {
        var request = SshFixture.Request(fixture.Server.Target(), "Persistent sessions", graph =>
        {
            graph.ExecWrite(new ShellCommand("export state=parent") { PreserveShellState = true });
            graph.Session("first", init => init.Exec("export state=${state:-}child"), body =>
            {
                body.Exec("sh -c 'test \"$state\" = child'", name: "Read initialized state");
                body.Exec("state=modified", name: "Change child state");
                body.Exec("test \"$state\" = modified", name: "Read retained state");
            });
            graph.Session("sibling", init => init.Exec("test -z \"${state+x}\""),
                body => body.Exec("state=sibling"));
            graph.ExecWrite(new ShellCommand("test \"$state\" = parent"));
        });

        SshFixture.AssertSuccess(await SshFixture.Engine(fixture.Transport()).ApplyAsync(request));
    }
}
