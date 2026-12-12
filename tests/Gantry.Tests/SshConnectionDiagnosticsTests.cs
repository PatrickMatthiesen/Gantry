using System.Net.Sockets;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Secrets;
using Gantry.Transport.Ssh;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using Xunit;

namespace Gantry.Tests;

public sealed class SshConnectionDiagnosticsTests
{
    private static readonly TargetHost Target = new("web", "private-target.test", TargetOs.Linux)
    {
        User = "private-user",
        Variables = new Dictionary<string, object?> { ["sshHostKeySha256"] = "SHA256:private-target-pin" }
    };

    [Theory]
    [InlineData(null, SshConnectionHop.Target)]
    [InlineData(SshProxyKind.ProxyJump, SshConnectionHop.JumpHost)]
    [InlineData(SshProxyKind.PamProxy, SshConnectionHop.PamProxy)]
    public async Task MissingPinsFailBeforeConnecting(SshProxyKind? proxyKind, SshConnectionHop hop)
    {
        var target = Target with
        {
            Variables = new Dictionary<string, object?> { ["sshHostKeySha256"] = " " },
            ResolvedProxy = proxyKind is { } kind ? Proxy(kind) with { HostKeySha256 = null } : null
        };
        var error = await Assert.ThrowsAsync<SshTargetConnectionException>(() =>
            new SshTargetTransport().OpenSessionAsync(target).AsTask());

        Assert.Equal(SshConnectionFailure.HostKeyPinMissing, error.Failure);
        Assert.Equal(hop, error.Hop);
        Assert.Contains(hop == SshConnectionHop.Target ? "sshHostKeySha256" : "hostKeySha256", error.Message);
        AssertSafe(error);
    }

    [Fact]
    public async Task ProxyJumpStillRequiresTheTargetPin()
    {
        var target = Target with
        {
            Variables = new Dictionary<string, object?> { ["sshHostKeySha256"] = null },
            ResolvedProxy = Proxy(SshProxyKind.ProxyJump)
        };
        var error = await Assert.ThrowsAsync<SshTargetConnectionException>(() =>
            new SshTargetTransport().OpenSessionAsync(target).AsTask());

        Assert.Equal(SshConnectionFailure.HostKeyPinMissing, error.Failure);
        Assert.Equal(SshConnectionHop.ForwardedTarget, error.Hop);
    }

    [Theory]
    [InlineData(SshProxyKind.ProxyJump, false, SshConnectionHop.JumpHost)]
    [InlineData(SshProxyKind.PamProxy, false, SshConnectionHop.PamProxy)]
    [InlineData(SshProxyKind.PamProxy, true, SshConnectionHop.PamProxy)]
    public async Task IdentityErrorsHideThePathAndKeyContents(SshProxyKind kind, bool makeInvalidKey, SshConnectionHop hop)
    {
        var directory = Directory.CreateTempSubdirectory("gantry-ssh-diagnostics-");
        try
        {
            var path = Path.Combine(directory.FullName, "private-key-path");
            if (makeInvalidKey)
                await File.WriteAllTextAsync(path, "private-key-contents");
            var target = Target with { ResolvedProxy = Proxy(kind) with { IdentityKey = path } };
            var error = await Assert.ThrowsAsync<SshTargetConnectionException>(() =>
                new SshTargetTransport().OpenSessionAsync(target).AsTask());

            Assert.Equal(makeInvalidKey ? SshConnectionFailure.IdentityUnreadable : SshConnectionFailure.IdentityMissing,
                error.Failure);
            Assert.Equal(hop, error.Hop);
            Assert.Contains("identityKey", error.Message);
            AssertSafe(error);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CustomCredentialsAndTrustDoNotRequireTheBuiltInTargetPin()
    {
        var target = Target with { Variables = new Dictionary<string, object?> { ["sshHostKeySha256"] = null } };
        var stop = new InvalidOperationException("Stop before connecting.");
        var transport = new SshTargetTransport(actual =>
        {
            Assert.Same(target, actual);
            throw stop;
        }, (_, _) => throw new InvalidOperationException("Unexpected network access."));

        Assert.Same(stop, await Assert.ThrowsAsync<InvalidOperationException>(() => transport.OpenSessionAsync(target).AsTask()));
    }

    [Fact]
    public void ConnectionClassificationUsesRejectionAndExceptionTypes()
    {
        var keyExchange = new SshConnectionException("private-packet-content", DisconnectReason.KeyExchangeFailed);
        var authentication = new SshAuthenticationException("private-user");
        var refused = new SocketException((int)SocketError.ConnectionRefused);

        Assert.Equal(SshConnectionFailure.HostKeyMismatch, SshTargetTransport.ClassifyConnectionFailure(keyExchange, true, true));
        Assert.Equal(SshConnectionFailure.HostKeyRejected, SshTargetTransport.ClassifyConnectionFailure(keyExchange, true, false));
        Assert.Null(SshTargetTransport.ClassifyConnectionFailure(keyExchange, false, true));
        Assert.Equal(SshConnectionFailure.AuthenticationFailed, SshTargetTransport.ClassifyConnectionFailure(authentication, false, true));
        Assert.Equal(SshConnectionFailure.Unreachable, SshTargetTransport.ClassifyConnectionFailure(refused, false, true));
        Assert.Equal(SshConnectionFailure.Unreachable,
            SshTargetTransport.ClassifyConnectionFailure(new SshOperationTimeoutException(), false, true));
        Assert.Null(SshTargetTransport.ClassifyConnectionFailure(new OperationCanceledException(), true, true));
    }

    [Theory]
    [InlineData(SshConnectionFailure.IdentityMissing, "SSH_IDENTITY_MISSING", "GANTRY_SSH_PRIVATE_KEY")]
    [InlineData(SshConnectionFailure.IdentityUnreadable, "SSH_IDENTITY_UNREADABLE", "file permissions")]
    [InlineData(SshConnectionFailure.HostKeyPinMissing, "SSH_HOST_KEY_PIN_MISSING", "trusted source")]
    [InlineData(SshConnectionFailure.HostKeyMismatch, "SSH_HOST_KEY_MISMATCH", "trusted channel")]
    [InlineData(SshConnectionFailure.HostKeyRejected, "SSH_HOST_KEY_REJECTED", "trust callback")]
    [InlineData(SshConnectionFailure.AuthenticationFailed, "SSH_AUTHENTICATION_FAILED", "configured login")]
    [InlineData(SshConnectionFailure.Unreachable, "SSH_UNREACHABLE", "SSH listener")]
    [InlineData(SshConnectionFailure.ElevationFailed, "SSH_ELEVATION_FAILED", "sudo")]
    [InlineData(SshConnectionFailure.RunAsFailed, "SSH_RUN_AS_FAILED", "sudo")]
    [InlineData(null, "TARGET_CONNECTION", "Could not connect")]
    public async Task EngineReportsOnlySafeConnectionDiagnostics(SshConnectionFailure? failure, string code, string action)
    {
        Exception error = failure is { } reason
            ? new SshTargetConnectionException(reason, SshConnectionHop.Target)
            : new IOException("private-packet-content");
        var engine = new GantryEngine(new FailingTransport(error), new CompositeSecretResolver([]));
        var pipeline = PipelineBuilder.Build("probe", graph => graph.Scope(new AllTargets(), scope =>
            scope.ReadExec(new ShellCommand("id -u"))));
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [Target] });
        var events = new RecordingProgress();

        var result = await engine.PlanAsync(request, events);

        Assert.False(result.Succeeded);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(code, diagnostic.Code);
        Assert.Contains("'web'", diagnostic.Message);
        Assert.Contains(action, diagnostic.Message);
        AssertSafeText(diagnostic.Message);
        Assert.Equal(diagnostic, Assert.Single(events.Events, item => item.Kind == ExecutionEventKind.Diagnostic).Diagnostic);
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 0)]
    [InlineData(true, false, 1)]
    [InlineData(true, true, 1)]
    [InlineData(true, false, 2)]
    public async Task StartupSendsTheSudoPasswordOnlyOnTheFirstPrompt(bool withPassword, bool allow, int prompts)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var directory = Directory.CreateTempSubdirectory("gantry-sudo-diagnostics-");
        try
        {
            WriteTool("id", "echo 123");
            var outcome = allow ? "exec \"$@\"" : "echo private-sudo-output; exit 1";
            var readPassword = $$"""
                if [ "$1" = -S ]; then
                    for attempt in $(seq {{prompts}}); do
                        printf '%s' "$3" >&2
                        IFS= read -r password
                        [ "$password" = private-password ] || exit 2
                    done
                    shift 3
                else
                    shift
                fi
                shift
                """;
            WriteTool("sudo", readPassword + "\n" + outcome);
            var transport = withPassword
                ? new SshTargetTransport(_ => throw new InvalidOperationException(), (_, _) => false, _ => "private-password")
                : new SshTargetTransport();
            var credentialWrites = 0;
            await using var channel = TransportFileRegressionTests.StartShell(ShellKind.Sh, bytes =>
            {
                if (bytes.Span.SequenceEqual("private-password\n"u8))
                    credentialWrites++;
                else
                    Assert.True(bytes.Span.IndexOf("private-password"u8) < 0);
            });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await channel.WriteAsync($"set -e; export PATH='{directory.FullName}':\"$PATH\"\n", timeout.Token);
            var target = Target with { Elevate = true };
            var startup = () => transport.StartInterpreterAsync(target, SshConnectionHop.Target, ShellKind.Sh, channel, timeout.Token).AsTask();

            if (allow)
            {
                await startup();
                var result = await channel.ExecuteAsync(new ShellCommand("printf started"), cancellationToken: timeout.Token);
                Assert.Equal("started", result.StandardOutput);
            }
            else
            {
                var error = await Assert.ThrowsAsync<SshTargetConnectionException>(startup);
                Assert.Equal(SshConnectionFailure.ElevationFailed, error.Failure);
                AssertSafe(error);
            }
            Assert.Equal(prompts == 0 ? 0 : 1, credentialWrites);

            void WriteTool(string name, string body)
            {
                var path = Path.Combine(directory.FullName, name);
                File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(0, "1001\nappuser\n", "appuser", true)]
    [InlineData(0, "1001\nother\n", "appuser", false)]
    [InlineData(0, "0\nroot\n", "appuser", false)]
    [InlineData(0, "0\nappuser\n", "appuser", false)]
    [InlineData(0, "0\nroot\n", "root", true)]
    [InlineData(0, "1001\nroot\n", "root", false)]
    [InlineData(0, "bad uid\nappuser\n", "appuser", false)]
    [InlineData(1, "1001\nappuser\n", "appuser", false)]
    public void NamedAccountCheckRequiresTheEffectiveNameAndTheExpectedRootStatus(
        int exitCode, string output, string user, bool verified)
    {
        Assert.Equal(verified, SshTargetSession.MatchesRunAsAccount(new CommandResult(exitCode, output, ""), user));
    }

    private static SshProxyConfig Proxy(SshProxyKind kind) => new("private-proxy-id", kind, "private-proxy.test")
    {
        HostKeySha256 = "SHA256:private-proxy-pin",
        Preset = PamProxyPreset.Safeguard
    };

    private static void AssertSafe(SshTargetConnectionException error)
    {
        Assert.Null(error.InnerException);
        AssertSafeText(error.ToString());
    }

    private static void AssertSafeText(string text) => Assert.DoesNotContain("private-", text, StringComparison.Ordinal);

    private sealed class FailingTransport(Exception error) : ITargetTransport
    {
        public ValueTask<ITargetSession> OpenSessionAsync(TargetHost target, CancellationToken cancellationToken) =>
            ValueTask.FromException<ITargetSession>(error);
    }

    private sealed class RecordingProgress : IProgress<ExecutionEvent>
    {
        public List<ExecutionEvent> Events { get; } = [];
        public void Report(ExecutionEvent value) => Events.Add(value);
    }
}
