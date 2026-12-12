using System.Collections.Concurrent;
using System.Reflection;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Secrets;
using Xunit;

namespace Gantry.Tests;

public sealed class ElevatedSessionTests
{
    [Fact]
    public async Task ApplyVerifiesBothSessionsAndReturnsToTheSameParentShell()
    {
        var fixture = new Fixture();
        fixture.Host.Services["demo"] = ServiceState.Running;
        var request = fixture.Request(graph => graph.Session("parent", _ => { }, parent =>
        {
            parent.ReadExec(new ShellCommand("parent before"));
            parent.ElevatedSession("elevated", elevated =>
            {
                elevated.ReadExec(new ShellCommand("elevated read"));
                elevated.ReadService(elevated.Platform.Linux(new SystemdServiceSpec("demo")));
                elevated.Session("nested", _ => { }, nested =>
                    nested.Scope(new AllTargets(), scope => scope.ReadFile(scope.Platform.Linux("/etc/managed"))));
                elevated.WriteFile(elevated.Platform.Linux("/etc/managed"), "contents"u8.ToArray());
                elevated.Exec("elevated write");
            }, init: elevated => elevated.ReadExec(new ShellCommand("elevated init")));
            parent.ReadExec(new ShellCommand("parent after"));
            parent.ReadFile(parent.Platform.Linux("/ordinary"));
        }, shell: ShellKind.Pwsh));

        var result = await fixture.Engine.ApplyAsync(request);

        Assert.True(result.Succeeded, string.Join("\n", result.Diagnostics));
        var inspection = Assert.Single(PipelineInspector.Inspect(request).Tree);
        Assert.Equal("session", inspection.Kind);
        Assert.Contains(inspection.Body!, node => node.Kind == "elevatedSession" && node.Name == "elevated");
        Assert.Equal(new[] { false, true, false, true }, fixture.ConnectionRequests.Select(target => target.Elevate));
        Assert.Equal("contents"u8.ToArray(), fixture.Host.Files["/etc/managed"]);
        Assert.Equal(1, fixture.Calls.Count(call => call.Argument == "elevated write"));
        var parentCalls = fixture.Calls.Where(call => call.Argument == "parent before").ToArray();
        Assert.Equal(2, parentCalls.Length);
        foreach (var before in parentCalls)
        {
            var after = Assert.Single(fixture.Calls, call => call.Session == before.Session && call.Argument == "parent after");
            Assert.False(after.Session.Target.Elevate);
        }
        foreach (var command in fixture.Calls.Where(call => call.Argument?.StartsWith("elevated ", StringComparison.Ordinal) == true))
        {
            Assert.True(command.Session.Target.Elevate);
            Assert.Equal("elevated", command.Session.Name);
            Assert.Equal(ShellKind.Pwsh, command.Session.Shell);
        }
        var serviceCalls = fixture.Calls.Where(call => call.Argument?.Contains("systemctl show", StringComparison.Ordinal) == true);
        Assert.Equal(2, serviceCalls.Count());
        var controlCalls = fixture.Calls.Where(call => call.Argument == "/etc/managed" ||
            call.Method is nameof(ITargetSession.StageFileAsync) or nameof(ITargetSession.PublishStagedFileAsync)).Concat(serviceCalls);
        Assert.All(controlCalls, call =>
        {
            Assert.True(call.Session.Target.Elevate);
            Assert.Null(call.Session.Name);
            Assert.Equal(ShellKind.Sh, call.Session.Shell);
        });
        Assert.All(fixture.Calls.Where(call => call.Argument == "/ordinary"), call => Assert.False(call.Session.Target.Elevate));

        foreach (var session in fixture.Host.Sessions.Where(session => session.Target.Elevate))
        {
            var first = fixture.Calls.First(call => call.Session == session);
            Assert.Equal(nameof(ITargetSession.CheckElevationAsync), first.Method);
        }
        Assert.All(fixture.Host.Sessions, session => Assert.True(session.IsDisposed));
    }

    [Theory]
    [InlineData(2, 3, 2)]
    [InlineData(3, 2, 2)]
    [InlineData(0, 4, 4)]
    public async Task ElevatedOpensRespectConnectionAndScopeLimits(int connectionLimit, int scopeLimit, int elevatedPeak)
    {
        var ordinary = new DelayedOpens(scopeLimit);
        var elevated = new DelayedOpens(elevatedPeak);
        var fixture = new Fixture(targetCount: 4)
        {
            BeforeOpen = (target, name, token) => (target.Elevate, name) switch
            {
                (false, "ordinary") => ordinary.WaitAsync(token),
                (true, null) => elevated.WaitAsync(token),
                _ => Task.CompletedTask
            }
        };
        var request = fixture.Request(graph => graph.Scope(new AllTargets(), scope =>
        {
            scope.Session("ordinary", _ => { }, _ => { });
            scope.ElevatedSession("protected", session => session.Assert(true));
        }, maxInFlight: scopeLimit)) with { MaxConnections = connectionLimit };

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var plan = fixture.Engine.PlanAsync(request, cancellationToken: cancellation.Token);
        try
        {
            await ordinary.ReleaseAtPeakAsync(cancellation.Token);
            await elevated.ReleaseAtPeakAsync(cancellation.Token);
        }
        finally
        {
            ordinary.Release();
            elevated.Release();
        }

        var result = await plan;

        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.Equal(scopeLimit, ordinary.Peak);
        Assert.Equal(elevatedPeak, elevated.Peak);
        Assert.Equal(fixture.Hosts.Length, result.Steps.Count);
        Assert.Equal(fixture.Hosts.Length, fixture.ConnectionRequests.Count(target => target.Elevate));
        Assert.All(fixture.Hosts.SelectMany(host => host.Sessions), session => Assert.True(session.IsDisposed));
    }

    [Fact]
    public async Task FailedElevatedOpensReleaseCapacityAndCloseOpenedSessions()
    {
        var fixture = new Fixture(targetCount: 4)
        {
            BeforeOpen = async (target, name, _) =>
            {
                if (!target.Elevate || name is not null)
                    return;

                await Task.Yield();
                if (target.Id == "demo")
                    throw new IOException("Simulated elevated connection failure.");
            },
            VerifyElevation = session => session.Target.Id != "demo-1"
        };
        var request = fixture.Request(graph => graph.ElevatedSession("protected", session => session.Assert(true),
            onFailure: new FailurePolicy.Continue())) with { MaxConnections = 1 };

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var result = await fixture.Engine.PlanAsync(request, cancellationToken: cancellation.Token);

        Assert.False(result.Succeeded);
        Assert.Equal(["ELEVATION_REQUIRED", "SESSION_OPEN"], result.Diagnostics.Select(diagnostic => diagnostic.Code).Order());
        Assert.Equal(["demo-2", "demo-3"], result.Steps.Select(step => step.TargetId).Order());
        Assert.Equal([1, 2, 3, 3], fixture.Hosts.Select(host => host.Sessions.Count));
        Assert.Equal(fixture.Hosts.Length, fixture.ConnectionRequests.Count(target => target.Elevate));
        Assert.All(fixture.Hosts.SelectMany(host => host.Sessions), session => Assert.True(session.IsDisposed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedVerificationPreventsBodyReadsAndClosesOpenedSessions(bool failNamedShell)
    {
        var fixture = new Fixture { VerifyElevation = session => failNamedShell && session.Name is null };
        var request = fixture.Request(graph => graph.ElevatedSession("protected", elevated =>
        {
            elevated.ReadExec(new ShellCommand("probe"));
            elevated.ReadFile(elevated.Platform.Linux("/etc/managed"));
            elevated.Exec("write");
        }));

        var result = await fixture.Engine.ApplyAsync(request);

        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "ELEVATION_REQUIRED");
        Assert.Empty(result.Steps);
        Assert.DoesNotContain(fixture.Calls, call => call.Method is nameof(ITargetSession.ExecuteAsync) or nameof(ITargetSession.ReadFileAsync));
        Assert.Equal(failNamedShell, fixture.Host.Sessions.Any(session => session.Name == "protected"));
        Assert.All(fixture.Host.Sessions, session => Assert.True(session.IsDisposed));
    }

    [Fact]
    public async Task PermissionFailureOutsideAnElevatedSessionDoesNotRequestElevation()
    {
        var fixture = new Fixture();
        fixture.Host.FileRead = (_, _) => throw new UnauthorizedAccessException();
        var request = fixture.Request(graph => graph.ReadFile(graph.Platform.Linux("/etc/managed")));

        var plan = await fixture.Engine.PlanAsync(request);

        Assert.False(plan.Succeeded);
        Assert.False(Assert.Single(fixture.ConnectionRequests).Elevate);
        Assert.True(Assert.Single(fixture.Host.Sessions).IsDisposed);
    }

    [Fact]
    public async Task RescueUsesElevatedControlSessionAndStageRecoveryVerifiesElevatedReconnect()
    {
        var fixture = new Fixture { FailFirstStageCleanup = true };
        fixture.Host.CommandHandler = (_, command, _) => ValueTask.FromResult<CommandResult?>(
            command.Script == "fail" ? new CommandResult(1, "", "") : null);
        var request = fixture.Request(graph =>
        {
            graph.ElevatedSession("protected", elevated => elevated.Exec("fail"),
                onFailure: StepBuilder.Rescue(rescue =>
                    rescue.WriteFile(rescue.Platform.Linux("/etc/recovered"), "rescued"u8.ToArray()), RescueReport.Recovered));
            graph.ReadFile(graph.Platform.Linux("/ordinary"));
        });

        var result = await fixture.Engine.ApplyAsync(request);

        Assert.True(result.Succeeded, string.Join("\n", result.Diagnostics));
        Assert.Equal(new[] { false, true, false, true, true }, fixture.ConnectionRequests.Select(target => target.Elevate));
        var cleanup = fixture.Calls.Where(call => call.Method == nameof(ITargetSession.DeleteStagedFileAsync)).ToArray();
        Assert.Equal(2, cleanup.Length);
        Assert.All(cleanup, call => Assert.True(call.Session.Target.Elevate));
        Assert.NotSame(cleanup[0].Session, cleanup[1].Session);
        Assert.Equal(nameof(ITargetSession.CheckElevationAsync),
            fixture.Calls.First(call => call.Session == cleanup[1].Session).Method);
        Assert.Equal("rescued"u8.ToArray(), fixture.Host.Files["/etc/recovered"]);
        Assert.All(fixture.Calls.Where(call => call.Argument == "/ordinary"), call => Assert.False(call.Session.Target.Elevate));
        Assert.All(fixture.Host.Sessions, session => Assert.True(session.IsDisposed));
    }

    [Fact]
    public async Task CancellationClosesNamedShellAndBothConnections()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = new Fixture();
        fixture.Host.CommandHandler = (_, _, token) =>
        {
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult<CommandResult?>(null);
        };
        var request = fixture.Request(graph => graph.ElevatedSession("protected", elevated =>
            elevated.ReadExec(new ShellCommand("probe"))));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Engine.PlanAsync(request,
            cancellationToken: cancellation.Token));

        Assert.Equal(3, fixture.Host.Sessions.Count);
        Assert.All(fixture.Host.Sessions, session => Assert.True(session.IsDisposed));
    }

    [Fact]
    public async Task CheckRejectsWindows()
    {
        var fixture = new Fixture(TargetOs.Windows);
        var request = fixture.Request(graph => graph.ElevatedSession("protected", _ => { }));

        var check = await fixture.Engine.CheckAsync(request);

        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "ELEVATED_SESSION_PLATFORM");
        Assert.Empty(fixture.ConnectionRequests);
    }

    [Fact]
    public async Task CheckRejectsRebootAndServiceStopsInNestedBlocksAndRescue()
    {
        var fixture = new Fixture();
        var request = fixture.Request(graph => graph.ElevatedSession("protected", elevated =>
        {
            elevated.Session("nested", _ => { }, nested => nested.Reboot());
            elevated.When(true, conditional =>
                conditional.ServiceAction(conditional.Platform.Linux(new SystemdServiceSpec("demo")), ServiceAction.Stop));
            elevated.ServiceEnsure(elevated.Platform.Linux(new SystemdServiceSpec("demo")), ServiceState.Stopped);
            elevated.ServiceEnsure(elevated.Platform.Linux(new SystemdServiceSpec("demo", User: "app")));
        }, onFailure: StepBuilder.Rescue(rescue => rescue.ServiceAction(
            rescue.Platform.Linux(new SystemdServiceSpec("demo")), ServiceAction.RestoreIfStoppedByRun))));

        var check = await fixture.Engine.CheckAsync(request);

        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "REBOOT_IN_SESSION");
        Assert.Equal(4, check.Diagnostics.Count(diagnostic => diagnostic.Code == "ELEVATED_SESSION_SERVICE"));
        Assert.Empty(fixture.ConnectionRequests);
    }

    [Fact]
    public async Task CheckRejectsScopesThatSelectAnotherTarget()
    {
        var fixture = new Fixture();
        var request = fixture.Request(graph => graph.Scope(new HostSelector(fixture.Host.Target.Id), scope =>
            scope.ElevatedSession("protected", elevated => elevated.Scope(new AllTargets(), _ => { }))));
        var environment = request.Environment with
        {
            Targets = [fixture.Host.Target, new TargetHost("outside", "outside", TargetOs.Linux)]
        };

        var check = await fixture.Engine.CheckAsync(request with { Environment = environment });

        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "ELEVATED_SESSION_SCOPE");
        Assert.Empty(fixture.ConnectionRequests);
    }

    private sealed record Call(InMemoryTargetSession Session, string Method, string? Argument);

    private sealed class DelayedOpens(int expectedPeak)
    {
        private readonly object _gate = new();
        private readonly TaskCompletionSource _reachedPeak = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _active;

        public int Peak { get; private set; }

        public async Task WaitAsync(CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                Peak = Math.Max(Peak, ++_active);
                if (_active == expectedPeak)
                    _reachedPeak.TrySetResult();
            }
            try
            {
                await _release.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                lock (_gate)
                    _active--;
            }
        }

        public async Task ReleaseAtPeakAsync(CancellationToken cancellationToken)
        {
            await _reachedPeak.Task.WaitAsync(cancellationToken);
            // Give any excess workers time to enter while the expected workers are still blocked.
            await Task.Delay(50, cancellationToken);
            Release();
        }

        public void Release() => _release.TrySetResult();
    }

    private sealed class Fixture : ITargetTransport
    {
        private readonly InMemoryTargetTransport _transport = new();
        private bool _failedCleanup;

        public Fixture(TargetOs os = TargetOs.Linux, int targetCount = 1)
        {
            Hosts = Enumerable.Range(0, targetCount).Select(index =>
            {
                var name = index == 0 ? "demo" : $"demo-{index}";
                return _transport.AddHost(new TargetHost(name, name, os) { User = "app" });
            }).ToArray();
            Engine = new GantryEngine(this, new CompositeSecretResolver([]));
        }

        public InMemoryTarget[] Hosts { get; }
        public InMemoryTarget Host => Hosts[0];
        public GantryEngine Engine { get; }
        public ConcurrentQueue<Call> Calls { get; } = new();
        public ConcurrentQueue<TargetHost> ConnectionRequests { get; } = new();
        public Func<TargetHost, string?, CancellationToken, Task> BeforeOpen { get; init; } = (_, _, _) => Task.CompletedTask;
        public Func<InMemoryTargetSession, bool> VerifyElevation { get; init; } = session => session.Target.Elevate;
        public bool FailFirstStageCleanup { get; init; }

        public EngineRequest Request(Action<PipelineBuilder> body) =>
            new(PipelineBuilder.Build("test elevation", body), new EnvironmentConfig("test")
            {
                Targets = Hosts.Select(host => host.Target).ToArray()
            });

        public async ValueTask<ITargetSession> OpenSessionAsync(TargetHost target, CancellationToken cancellationToken)
        {
            ConnectionRequests.Enqueue(target);
            await BeforeOpen(target, null, cancellationToken);
            return Wrap(await _transport.OpenSessionAsync(target, cancellationToken));
        }

        private ITargetSession Wrap(ITargetSession inner)
        {
            var session = (InMemoryTargetSession)inner;
            var proxy = DispatchProxy.Create<ITargetSession, SessionProxy>();
            ((SessionProxy)(object)proxy).Dispatch = (method, args) =>
            {
                var argument = args?.FirstOrDefault();
                if (!method.IsSpecialName)
                    Calls.Enqueue(new Call(session, method.Name, argument is ShellCommand command ? command.Script : argument as string));
                if (method.Name == nameof(ITargetSession.CheckElevationAsync))
                    return ValueTask.FromResult(VerifyElevation(session));
                if (method.Name == nameof(ITargetSession.OpenChildSessionAsync))
                    return WrapChild(inner, (string)args![0]!, (ShellKind?)args[1], (CancellationToken)args[2]!);
                if (method.Name == nameof(ITargetSession.DeleteStagedFileAsync) && FailFirstStageCleanup && !_failedCleanup)
                {
                    _failedCleanup = true;
                    throw new IOException("Simulated loss of the staging session.");
                }
                return Invoke();

                object? Invoke() => method.Invoke(inner, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
            };
            return proxy;
        }

        private async ValueTask<ITargetSession> WrapChild(ITargetSession parent, string name, ShellKind? shell,
            CancellationToken cancellationToken)
        {
            await BeforeOpen(parent.Target, name, cancellationToken);
            return Wrap(await parent.OpenChildSessionAsync(name, shell, cancellationToken));
        }
    }

    public class SessionProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Dispatch { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Dispatch(targetMethod!, args);
    }
}
