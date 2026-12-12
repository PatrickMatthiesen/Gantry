using System.Security.Cryptography;
using System.Text;
using Gantry.Cli;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Secrets;
using Gantry.Transport.Ssh;
using Renci.SshNet;
using Xunit;

namespace Gantry.Tests;

public sealed class ConnectionReuseTests
{
    private static readonly TargetHost Target = new("host", "host.example.test", TargetOs.Linux) { User = "deploy" };
    private static readonly EngineRequest Request = new(PipelineBuilder.Build("deploy", pipeline =>
    {
        pipeline.ReadExec(new ShellCommand("probe"));
        pipeline.ReadFile(pipeline.Platform.Linux("/etc/config"));
        pipeline.ExecWrite(new ShellCommand("write"));
    }), new EnvironmentConfig("dev") { Targets = [Target] });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReusesOnlyTheConnectionAndOnlyWithinOneApply(bool useSelector)
    {
        var fallback = new Transport();
        ITargetTransport transport = useSelector ? new SelectingTargetTransport([_ => null], fallback) : fallback;
        var engine = CreateEngine(transport);
        var probes = 0;
        var writes = 0;
        var fileReads = 0;
        fallback.Host.CommandHandler = (session, command, _) =>
        {
            switch (command.Script)
            {
                case "probe":
                    probes++;
                    Assert.Empty(session.State);
                    session.State.Add("probe", true);
                    break;
                case "write":
                    writes++;
                    Assert.Equal(2 * writes, probes);
                    Assert.Equal(2 * writes, fileReads);
                    break;
            }
            return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""));
        };
        fallback.Host.FileRead = (_, _) => fileReads++;

        for (var run = 1; run <= 2; run++)
        {
            var result = await engine.ApplyAsync(Request);
            Assert.True(result.Succeeded, string.Join('\n', result.Diagnostics));
            Assert.Equal(run, fallback.Authentications);
            Assert.Equal(run, fallback.Reused);
            Assert.Equal(run, writes);
            Assert.Equal(2 * run, fallback.Host.Sessions.Count);
            Assert.All(fallback.Host.Sessions, session => Assert.True(session.IsDisposed));
            Assert.All(fallback.Connections, connection => Assert.True(connection.IsDisposed));
        }
    }

    [Fact]
    public async Task StandalonePlanAndApplyWithApprovalCloseTheirPreflightConnections()
    {
        var transport = new Transport();
        var engine = CreateEngine(transport);

        Assert.True((await engine.PlanAsync(Request)).Succeeded);
        var request = Request with { ApproveApplyAsync = (_, _) =>
        {
            Assert.Equal(2, transport.Authentications);
            Assert.Empty(transport.Connections);
            Assert.All(transport.Host.Sessions, session => Assert.True(session.IsDisposed));
            return ValueTask.FromResult(true);
        } };
        Assert.True((await engine.ApplyAsync(request)).Succeeded);

        Assert.Equal(3, transport.Authentications);
        Assert.Empty(transport.Connections);
        Assert.Equal(0, transport.Reused);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosesAllConnectionsWhenPreflightFailsOrIsCancelled(bool cancel)
    {
        var transport = new Transport();
        var engine = CreateEngine(transport);
        using var cancellation = new CancellationTokenSource();
        transport.Host.CommandHandler = (_, _, _) => cancel
            ? ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""))
            : throw new IOException("Probe failed.");
        var events = new Progress(item =>
        {
            if (cancel && item is { Phase: ExecutionPhase.Plan, Kind: ExecutionEventKind.RunCompleted })
                cancellation.Cancel();
        });

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.ApplyAsync(Request, events, cancellation.Token));
        else
            Assert.False((await engine.ApplyAsync(Request, events, cancellation.Token)).Succeeded);

        Assert.True(Assert.Single(transport.Connections).IsDisposed);
        Assert.True(Assert.Single(transport.Host.Sessions).IsDisposed);
        Assert.Equal(0, transport.Reused);
    }

    [Fact]
    public async Task ApplyFailureDoesNotReconnectOrReplayWrites()
    {
        var transport = new Transport();
        var writes = 0;
        transport.Host.CommandHandler = (_, command, _) =>
        {
            if (command.Script == "write")
            {
                writes++;
                throw new EndOfStreamException();
            }
            return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""));
        };

        Assert.False((await CreateEngine(transport).ApplyAsync(Request)).Succeeded);

        Assert.Equal(1, writes);
        Assert.Equal(1, transport.Authentications);
        Assert.Equal(1, transport.Reused);
        Assert.True(Assert.Single(transport.Connections).IsDisposed);
        Assert.All(transport.Host.Sessions, session => Assert.True(session.IsDisposed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CustomSelectorAlwaysUsesOrdinaryOpenEvenWhenItOffersReuse(bool matchInPreflight)
    {
        var fallback = new Transport();
        var selected = new Transport();
        var selections = 0;
        var transport = new SelectingTargetTransport([_ => ++selections == 1 && !matchInPreflight ? null : selected], fallback);
        selected.Host.CommandHandler = (_, _, _) =>
        {
            Assert.All(fallback.Connections, connection => Assert.True(connection.IsDisposed));
            return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""));
        };

        Assert.True((await CreateEngine(transport).ApplyAsync(Request)).Succeeded);

        Assert.Equal(2, selections);
        Assert.Equal(matchInPreflight ? 2 : 1, selected.Authentications);
        Assert.Empty(selected.Connections);
        Assert.Equal(0, fallback.Reused);
        Assert.Equal(matchInPreflight ? 0 : 1, fallback.Connections.Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SshRetriesStaleChannelStartupOnlyBeforeApply(bool cancelled, bool authenticationFailed)
    {
        var transport = new Transport();
        using var cancellation = new CancellationTokenSource();
        var retries = 0;
        var failure = authenticationFailed
            ? (Exception)new SshTargetConnectionException(SshConnectionFailure.AuthenticationFailed, SshConnectionHop.Target)
            : new EndOfStreamException();
        var attempt = SshTargetTransport.OpenApplyWithFallbackAsync(() =>
        {
            if (cancelled)
                cancellation.Cancel();
            return ValueTask.FromException<PreflightTargetSession>(failure);
        }, async () =>
        {
            retries++;
            return new(await transport.OpenSessionAsync(Target));
        }, cancellation.Token);

        if (cancelled || authenticationFailed)
        {
            Assert.Same(failure, await Record.ExceptionAsync(() => attempt.AsTask()));
            Assert.Equal(0, retries);
        }
        else
        {
            await using var opened = (await attempt).Session;
            Assert.Equal(1, retries);
        }
    }

    [Fact]
    public void SshRequiresTheDefaultTransportAndUnchangedAuthenticationAndPrivilege()
    {
        var standard = new SshTargetTransport();
        var custom = new SshTargetTransport(_ => throw new InvalidOperationException(), (_, _) => true);
        var elevated = Target with { Elevate = true };
        Assert.True(standard.CanReuseConnection(Target));
        Assert.False(standard.CanReuseConnection(elevated));
        Assert.False(custom.CanReuseConnection(Target));

        using var originalKey = NewIdentity();
        using var rotatedKey = NewIdentity();
        var original = Binding(Target, originalKey);
        Assert.Equal(original, Binding(Target, originalKey));
        Assert.NotEqual(original, Binding(Target, rotatedKey));
        Assert.NotEqual(original, Binding(Target with { User = "another" }, originalKey));
        Assert.NotEqual(original, Binding(elevated, originalKey));
        Assert.NotEqual(original, Binding(Target with
        {
            Variables = new Dictionary<string, object?> { ["sshHostKeySha256"] = "different-pin" }
        }, originalKey));

        static SshTargetTransport.ConnectionBinding Binding(TargetHost target, PrivateKeyFile key) =>
            SshTargetTransport.ConnectionBinding.From(target, SshTargetTransport.BuildConnectionPlan(target), key, null);

        static PrivateKeyFile NewIdentity()
        {
            using var rsa = RSA.Create(2048);
            using var pem = new MemoryStream(Encoding.ASCII.GetBytes(rsa.ExportRSAPrivateKeyPem()));
            return new PrivateKeyFile(pem);
        }
    }

    private static GantryEngine CreateEngine(ITargetTransport transport) => new(transport, new CompositeSecretResolver([]));

    private sealed class Progress(Action<ExecutionEvent> report) : IProgress<ExecutionEvent>
    {
        public void Report(ExecutionEvent value) => report(value);
    }

    private sealed class Transport : IPreflightTargetTransport
    {
        private readonly InMemoryTargetTransport _transport = new();

        public Transport() => Host = _transport.AddHost(Target).WithCommandResponses("probe", new CommandResult(0, "", ""))
            .WithCommandResponses("write", new CommandResult(0, "", ""));

        public InMemoryTarget Host { get; }
        public List<Connection> Connections { get; } = [];
        public int Authentications { get; private set; }
        public int Reused { get; private set; }

        public ValueTask<ITargetSession> OpenSessionAsync(TargetHost target, CancellationToken cancellationToken = default)
        {
            Authentications++;
            return _transport.OpenSessionAsync(target, cancellationToken);
        }

        public async ValueTask<PreflightTargetSession> OpenPreflightSessionAsync(TargetHost target, CancellationToken cancellationToken)
        {
            var session = await OpenSessionAsync(target, cancellationToken);
            var connection = new Connection();
            Connections.Add(connection);
            return new(session, connection);
        }

        public ValueTask<ITargetSession> OpenApplySessionAsync(TargetHost target, IAsyncDisposable connection,
            CancellationToken cancellationToken)
        {
            Assert.False(Assert.IsType<Connection>(connection).IsDisposed);
            Assert.All(Host.Sessions, session => Assert.True(session.IsDisposed));
            Reused++;
            return _transport.OpenSessionAsync(target, cancellationToken);
        }
    }

    private sealed class Connection : IAsyncDisposable
    {
        public bool IsDisposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
