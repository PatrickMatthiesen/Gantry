using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Platform;
using Gantry.IntegrationTests.Fixtures;
using Gantry.Transport.Ssh;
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

            var error = await Assert.ThrowsAsync<SshTargetConnectionException>(async () =>
                await transport.OpenSessionAsync(target with
                {
                    Variables = new Dictionary<string, object?> { ["sshHostKeySha256"] = "SHA256:incorrect" }
                }));
            Assert.Equal(SshConnectionFailure.HostKeyMismatch, error.Failure);
            Assert.Equal(SshConnectionHop.Target, error.Hop);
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

    [Theory]
    [InlineData("gantry", false)]
    [InlineData("gantrypw", true)]
    public async Task RunAsUsesTheNamedAccountForShellsAndManagedFiles(string login, bool requiresPassword)
    {
        var server = fixture.Server;
        var directory = await server.ExecAsync("path=$(mktemp -d); chown gantryapp:gantryapp \"$path\"; printf '%s' \"$path\"");
        try
        {
            var path = directory + "/managed";
            var transport = fixture.Transport(requiresPassword ? _ => fixture.SudoPassword : null);
            var target = server.Target(login, elevate: requiresPassword);
            var parentUser = requiresPassword ? "root" : login;
            var request = SshFixture.Request(target, "Named SSH account", graph =>
            {
                var before = graph.ReadExec(new ShellCommand("id -un"));
                graph.Assert(graph.Compute(before, result => result.StandardOutput.Trim() == parentUser));
                graph.RunAsSession("app scope", "gantryapp", app =>
                {
                    app.Session("child shell", _ => { }, child =>
                    {
                        var identity = child.ReadExec(new ShellCommand("id -un"));
                        child.Assert(child.Compute(identity, result => result.StandardOutput.Trim() == "gantryapp"));
                    });
                    app.ReadService(app.Platform.Linux(new SystemdServiceSpec("gantry-fixture.service")));
                    app.WriteFile(app.Platform.Linux(path), "managed by app"u8.ToArray());
                });
                var after = graph.ReadExec(new ShellCommand("id -un"));
                graph.Assert(graph.Compute(after, result => result.StandardOutput.Trim() == parentUser));
            });

            var engine = SshFixture.Engine(transport);
            var first = await engine.ApplyAsync(request);
            SshFixture.AssertSuccess(first);
            Assert.Equal("gantryapp", await server.ExecAsync($"stat -c %U {path}"));
            Assert.Equal("managed by app", await server.ExecAsync($"cat {path}"));

            var second = await engine.ApplyAsync(request);
            SshFixture.AssertSuccess(second);
            Assert.DoesNotContain(second.Steps, step => step.Outcome == StepOutcome.Changed);
        }
        finally
        {
            await server.ExecAsync($"rm -r {directory}");
        }
    }

    [Theory]
    [InlineData("gantry", "gantry-missing-account", false)]
    [InlineData("gantrypw", "gantryapp", false)]
    [InlineData("gantrypw", "gantryapp", true)]
    public async Task RunAsRejectsMissingAccountsAndUnavailableSudoCredentials(string login, string user, bool badPassword)
    {
        const string invalidPassword = "invalid-password";
        var path = $"/tmp/gantry-runas-{Guid.NewGuid():N}";
        var transport = fixture.Transport(badPassword ? _ => invalidPassword : null);
        var request = SshFixture.Request(fixture.Server.Target(login), "Reject named SSH account", graph =>
            graph.RunAsSession("app scope", user, app =>
                app.WriteFile(app.Platform.Linux(path), "unexpected write"u8.ToArray())));

        var apply = await SshFixture.Engine(transport).ApplyAsync(request).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(apply.Succeeded);
        var diagnostic = Assert.Single(apply.Diagnostics, diagnostic => diagnostic.Code == "SSH_RUN_AS_FAILED");
        Assert.DoesNotContain(invalidPassword, diagnostic.Message);
        Assert.Empty(apply.Steps);
        await fixture.Server.ExecAsync($"test ! -e {path}");
    }

    [Fact]
    public async Task RunAsCancellationInterruptsAnIdleSudoShell()
    {
        var server = await fixture.StartAsync();
        await server.ExecAsync("""
            printf '%s\n' '#!/bin/sh' 'touch /tmp/gantry-sudo-waiting' 'read -r line' > /usr/local/bin/sudo
            chmod 755 /usr/local/bin/sudo
            """);
        var transport = fixture.Transport(_ => fixture.SudoPassword);
        using var cancellation = new CancellationTokenSource();
        var startup = transport.OpenRunAsSessionAsync(server.Target("gantrypw"), "gantryapp", cancellation.Token).AsTask();
        await server.ExecAsync("timeout 5 sh -c 'until [ -e /tmp/gantry-sudo-waiting ]; do sleep 0.05; done'");

        await cancellation.CancelAsync().WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startup.WaitAsync(TimeSpan.FromSeconds(5)));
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
