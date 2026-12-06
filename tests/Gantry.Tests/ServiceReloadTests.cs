using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Secrets;
using Gantry.Testing;
using Gantry.Transport.Ssh;
using Xunit;

namespace Gantry.Tests;

public sealed class ServiceReloadTests
{
    private const string TargetId = "node";
    private const string Name = "app";
    private const string Step = "Ensure app";
    private const string Config = "/app.conf";
    private static readonly SystemdServiceSpec Service = new(Name);
    private static readonly WindowsServiceSpec WindowsService = new(Name, null, WindowsServiceStartupType.Manual);

    [Fact]
    public async Task ExplicitReloadReportsChangeWithoutRestart()
    {
        var fixture = LinuxFixture(ServiceState.Running);
        var target = fixture.Target(TargetId);
        var pipeline = PipelineBuilder.Build("reload", graph =>
            graph.ServiceAction(graph.Platform.Linux(Service), ServiceAction.Reload, Step));

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertChanged(TargetId, Step);
        Assert.Equal("Will reload.", Assert.Single(plan.Steps).Summary);
        Assert.Empty(target.ServiceActions);
        target.AssertCommandInvoked(LinuxOsCommands.ChangeService(Service, ServiceAction.Reload).Script, 0);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged(TargetId, Step);
        target.AssertService(Name, ServiceState.Running);
        target.AssertServiceAction(Name, ServiceAction.Reload);
        target.AssertServiceAction(Name, ServiceAction.Reload, 1);
        target.AssertServiceAction(Name, ServiceAction.Restart, 0);
        Assert.Throws<InvalidOperationException>(() => target.AssertServiceAction(Name, ServiceAction.Restart));
        Assert.Equal((Name, ServiceAction.Reload), Assert.Single(target.ServiceActions));
    }

    [Fact]
    public async Task ExplicitReloadFailsForStoppedService()
    {
        var fixture = LinuxFixture(ServiceState.Stopped);
        var target = fixture.Target(TargetId);
        var pipeline = PipelineBuilder.Build("reload stopped", graph =>
            graph.ServiceAction(graph.Platform.Linux(Service), ServiceAction.Reload, Step));

        var plan = await fixture.PlanAsync(pipeline);
        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Code == "SERVICE_STATE");
        var result = await fixture.ApplyAsync(pipeline);
        Assert.False(result.Succeeded);
        Assert.Empty(target.ServiceActions);
        target.AssertCommandInvoked(LinuxOsCommands.ChangeService(Service, ServiceAction.Reload).Script, 0);
        target.AssertService(Name, ServiceState.Stopped);
    }

    [Theory]
    [InlineData(Name, Name + ".service")]
    [InlineData(Name + ".service", Name)]
    public async Task PlannedStartDefersReloadOfSameUnitWithDifferentName(string startName, string reloadName)
    {
        var fixture = LinuxFixture(ServiceState.Stopped);
        var target = fixture.Target(TargetId).WithService(Name + ".service", ServiceState.Stopped);
        var pipeline = PipelineBuilder.Build("start then reload", graph =>
        {
            graph.ServiceAction(graph.Platform.Linux(new SystemdServiceSpec(startName)), ServiceAction.Start, "Start");
            graph.ServiceAction(graph.Platform.Linux(new SystemdServiceSpec(reloadName)), ServiceAction.Reload, "Reload");
        });

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertChanged(TargetId, "Start")
            .AssertStep(TargetId, "Reload", PlanDisposition.Deferred);
        Assert.Empty(target.ServiceActions);
    }

    [Fact]
    public async Task ChangedConfigReloadsOnceAndSecondApplyDoesNothing()
    {
        var fixture = LinuxFixture(ServiceState.Running);
        var target = fixture.Target(TargetId).WithFile(Config, "old");
        var pipeline = PipelineBuilder.Build("reload on change", graph =>
        {
            var changed = graph.WriteFile(graph.Platform.Linux(Config), "new"u8.ToArray(), name: "Config");
            graph.ServiceEnsure(graph.Platform.Linux(Service), name: Step, reloadOnChange: [changed]);
        });

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertChanged(TargetId, "Config").AssertChanged(TargetId, Step);
        Assert.Equal("Will reload.", Assert.Single(plan.Steps, step => step.Path[^1] == Step).Summary);
        target.AssertFile(Config, "old");
        target.AssertService(Name, ServiceState.Running);
        Assert.Empty(target.ServiceActions);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged(TargetId, Step);
        target.AssertFile(Config, "new");
        Assert.Equal((Name, ServiceAction.Reload), Assert.Single(target.ServiceActions));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertStep(TargetId, "Config", PlanDisposition.NoChange)
            .AssertStep(TargetId, Step, PlanDisposition.NoChange);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertStep(TargetId, "Config", StepOutcome.Unchanged)
            .AssertStep(TargetId, Step, StepOutcome.Unchanged);
        target.AssertServiceAction(Name, ServiceAction.Reload, 1);
        Assert.Single(target.ServiceActions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlannedUnitFileDefersMissingServiceEnsure(bool serviceAppears)
    {
        const string unitPath = "/etc/systemd/system/app.service";
        var unit = "[Service]\nExecStart=/usr/bin/app\n"u8.ToArray();
        var target = Host(TargetId, TargetOs.Linux);
        var transport = new InMemoryTargetTransport();
        var host = transport.AddHost(target);
        if (serviceAppears)
        {
            host.BeforeFilePublication = (path, _) =>
            {
                if (path == unitPath)
                    host.Services[Name] = ServiceState.Stopped;
                return ValueTask.CompletedTask;
            };
        }
        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));
        var pipeline = PipelineBuilder.Build("install unit then ensure", graph =>
        {
            var reload = graph.WriteFile(graph.Platform.Linux(unitPath), unit, name: "Unit");
            graph.ServiceEnsure(graph.Platform.Linux(Service), name: Step, reloadOnChange: [reload]);
        });
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [target] });

        (await engine.PlanAsync(request)).AssertSucceeded()
            .AssertChanged(TargetId, "Unit")
            .AssertStep(TargetId, Step, PlanDisposition.Deferred);
        Assert.False(host.Files.ContainsKey(unitPath));
        Assert.False(host.Services.ContainsKey(Name));
        Assert.Empty(host.ServiceActions);

        var apply = await engine.ApplyAsync(request);
        apply.AssertChanged(TargetId, "Unit");
        Assert.Equal(unit, host.Files[unitPath]);
        if (serviceAppears)
        {
            apply.AssertSucceeded().AssertChanged(TargetId, Step);
            Assert.Equal(ServiceState.Running, host.Services[Name]);
            Assert.Equal((Name, ServiceAction.Start), Assert.Single(host.ServiceActions));
        }
        else
        {
            Assert.False(apply.Succeeded);
            apply.AssertStep(TargetId, Step, StepOutcome.Failed);
            Assert.Contains(apply.Diagnostics, diagnostic => diagnostic.Code == "SERVICE_STATE");
            Assert.False(host.Services.ContainsKey(Name));
            Assert.Empty(host.ServiceActions);
        }
    }

    [Theory]
    [InlineData(ServiceState.Running, ServiceState.Running, true, ServiceAction.Restart)]
    [InlineData(ServiceState.Running, ServiceState.Running, false, ServiceAction.Reload)]
    [InlineData(ServiceState.Stopped, ServiceState.Running, true, ServiceAction.Start)]
    [InlineData(ServiceState.Stopped, ServiceState.Running, false, ServiceAction.Start)]
    [InlineData(ServiceState.Running, ServiceState.Stopped, true, ServiceAction.Stop)]
    [InlineData(ServiceState.Stopped, ServiceState.Stopped, true, null)]
    public async Task EnsurePrioritizesStateAndRestartOverReload(ServiceState initial, ServiceState desired,
        bool restartChanged, ServiceAction? expected)
    {
        var fixture = LinuxFixture(initial);
        var target = fixture.Target(TargetId).WithFile("/unit.conf", restartChanged ? "old" : "new");
        var pipeline = PipelineBuilder.Build("restart and reload triggers", graph =>
        {
            var restart = graph.WriteFile(graph.Platform.Linux("/unit.conf"), "new"u8.ToArray());
            var reload = graph.WriteFile(graph.Platform.Linux(Config), "new"u8.ToArray());
            graph.ServiceEnsure(graph.Platform.Linux(Service), desired, restartOnChange: [restart],
                name: Step, reloadOnChange: [reload]);
        });

        var plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertStep(TargetId, Step,
            expected is null ? PlanDisposition.NoChange : PlanDisposition.Change);
        Assert.Equal(expected == ServiceAction.Reload,
            Assert.Single(plan.Steps, step => step.Path[^1] == Step).Summary == "Will reload.");
        Assert.Empty(target.ServiceActions);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep(TargetId, Step,
            expected is null ? StepOutcome.Unchanged : StepOutcome.Changed);
        target.AssertService(Name, desired);
        if (expected is { } action)
            Assert.Equal((Name, action), Assert.Single(target.ServiceActions));
        else
            Assert.Empty(target.ServiceActions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnsureReconcilesSettingsBeforeReload(bool restartRequired)
    {
        var target = Host(TargetId, TargetOs.Linux);
        var transport = new InMemoryTargetTransport();
        var host = transport.AddHost(target);
        var service = new SystemdServiceSpec(Name, User: "app", WorkingDirectory: "/app", Enabled: true);
        host.Services[Name] = ServiceState.Running;
        host.ServiceSettings[Name] = restartRequired
            ? service with { User = "old", WorkingDirectory = "/old" }
            : service with { Enabled = false };
        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));
        var pipeline = PipelineBuilder.Build("settings and reload", graph =>
        {
            var reload = graph.WriteFile(graph.Platform.Linux(Config), "new"u8.ToArray());
            graph.ServiceEnsure(graph.Platform.Linux(service), name: Step, reloadOnChange: [reload]);
        });
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [target] });

        var plan = (await engine.PlanAsync(request)).AssertSucceeded().AssertChanged(TargetId, Step);
        Assert.Equal(restartRequired ? "Service settings need updating." : "Service settings need updating. Will reload.",
            Assert.Single(plan.Steps, step => step.Path[^1] == Step).Summary);
        Assert.Empty(host.ServiceActions);

        (await engine.ApplyAsync(request)).AssertSucceeded().AssertChanged(TargetId, Step);
        Assert.Equal(service, host.ServiceSettings[Name]);
        Assert.Equal(ServiceState.Running, host.Services[Name]);
        if (restartRequired)
            Assert.Equal([(Name, ServiceAction.Stop), (Name, ServiceAction.Start)], host.ServiceActions);
        else
            Assert.Equal((Name, ServiceAction.Reload), Assert.Single(host.ServiceActions));
    }

    [Fact]
    public async Task EnsureUpdatesUnseededEnablementBeforeReloadWithoutStoppingService()
    {
        var fixture = LinuxFixture(ServiceState.Running);
        var target = fixture.Target(TargetId);
        var service = Service with { Enabled = true };
        var pipeline = PipelineBuilder.Build("enable and reload", graph =>
        {
            var reload = graph.WriteFile(graph.Platform.Linux(Config), "new"u8.ToArray());
            graph.ServiceEnsure(graph.Platform.Linux(service), name: Step, reloadOnChange: [reload]);
        });

        var plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertChanged(TargetId, Step);
        Assert.Equal("Service settings need updating. Will reload.",
            Assert.Single(plan.Steps, step => step.Path[^1] == Step).Summary);
        Assert.Empty(target.ServiceActions);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged(TargetId, Step);
        target.AssertService(Name, ServiceState.Running);
        Assert.Equal((Name, ServiceAction.Reload), Assert.Single(target.ServiceActions));
    }

    [Fact]
    public async Task DeferredReloadWithRestartableSettingsMakesLaterTransformProvisional()
    {
        var target = Host(TargetId, TargetOs.Linux);
        var transport = new InMemoryTargetTransport();
        var host = transport.AddHost(target);
        var service = Service with { WorkingDirectory = "/app" };
        host.Services[Name] = ServiceState.Running;
        host.ServiceSettings[Name] = service with { WorkingDirectory = "/old" };
        host.Files[Config] = "old"u8.ToArray();
        host.ServiceStopped = (stoppedHost, _, _) =>
        {
            stoppedHost.Files[Config] = "flushed"u8.ToArray();
            return ValueTask.CompletedTask;
        };
        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));
        var pipeline = PipelineBuilder.Build("deferred reload with settings", graph =>
        {
            var reload = graph.LocalAction(_ => ValueTask.FromResult(new ChangeResult(true)), name: "Configure");
            graph.Scope(new AllTargets(), scope =>
            {
                scope.ServiceEnsure(scope.Platform.Linux(service), name: Step, reloadOnChange: [reload]);
                scope.TransformFile(scope.Platform.Linux(Config),
                    value => value.GetValueOrDefault().ToArray().Concat(" edited"u8.ToArray()).ToArray(), name: "Transform");
            });
        });
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [target] });

        (await engine.PlanAsync(request)).AssertSucceeded()
            .AssertStep(TargetId, Step, PlanDisposition.Deferred)
            .AssertStep(TargetId, "Transform", PlanDisposition.Deferred);
        Assert.Equal("old"u8.ToArray(), host.Files[Config]);
        Assert.Empty(host.ServiceActions);

        (await engine.ApplyAsync(request)).AssertSucceeded().AssertChanged(TargetId, Step)
            .AssertChanged(TargetId, "Transform");
        Assert.Equal("flushed edited"u8.ToArray(), host.Files[Config]);
        Assert.Equal([(Name, ServiceAction.Stop), (Name, ServiceAction.Start)], host.ServiceActions);
    }

    [Fact]
    public async Task EnsureWithoutTriggersLeavesRunningServiceUntouched()
    {
        var fixture = LinuxFixture(ServiceState.Running);
        var pipeline = PipelineBuilder.Build("ensure", graph =>
            graph.ServiceEnsure(graph.Platform.Linux(Service), name: Step));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertStep(TargetId, Step, PlanDisposition.NoChange);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep(TargetId, Step, StepOutcome.Unchanged);
        Assert.Empty(fixture.Target(TargetId).ServiceActions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlannedReloadDoesNotMakeUnrelatedFileTransformsProvisional(bool ensure)
    {
        var fixture = LinuxFixture(ServiceState.Running);
        var target = fixture.Target(TargetId).WithFile("/other.conf", "old");
        var pipeline = PipelineBuilder.Build("reload without stop", graph =>
        {
            var service = graph.Platform.Linux(Service);
            if (ensure)
            {
                var restart = graph.WriteFile(graph.Platform.Linux("/unit.conf"), "new"u8.ToArray());
                var reload = graph.WriteFile(graph.Platform.Linux(Config), "new"u8.ToArray());
                graph.ServiceEnsure(service, restartOnChange: [restart], name: Step, reloadOnChange: [reload]);
            }
            else
                graph.ServiceAction(service, ServiceAction.Reload, Step);
            graph.TransformFile(graph.Platform.Linux("/other.conf"), _ => "new"u8.ToArray(), name: "Transform");
        });
        target.WithFile("/unit.conf", "new");

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertChanged(TargetId, Step)
            .AssertChanged(TargetId, "Transform");
        target.AssertFile("/other.conf", "old");
        target.AssertFileMissing(Config);
        Assert.Empty(target.ServiceActions);
    }

    [Fact]
    public async Task UnknownReloadTriggerDefersBeforeServiceProbes()
    {
        var fixture = LinuxFixture(ServiceState.Running);
        var target = fixture.Target(TargetId);
        var produced = false;
        var pipeline = PipelineBuilder.Build("deferred reload", graph =>
        {
            var changed = graph.LocalAction(_ =>
            {
                produced = true;
                return ValueTask.FromResult(new ChangeResult(true));
            }, name: "Configure");
            graph.Scope(new AllTargets(), scope => scope.ServiceEnsure(scope.Platform.Linux(Service),
                name: Step, reloadOnChange: [changed]));
        });

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertStep("controller", "Configure", PlanDisposition.Deferred)
            .AssertStep(TargetId, Step, PlanDisposition.Deferred);
        Assert.False(produced);
        Assert.Empty(target.Commands);
        Assert.Empty(target.ServiceActions);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged(TargetId, Step);
        Assert.True(produced);
        target.AssertServiceAction(Name, ServiceAction.Reload, 1);
        Assert.Single(target.ServiceActions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnresolvedControllerTriggerDefersBeforeServiceProbesEvenWithKnownChange(bool deferredRestart)
    {
        var fixture = LinuxFixture(ServiceState.Running);
        var target = fixture.Target(TargetId);
        var pipeline = PipelineBuilder.Build("deferred controller trigger", graph =>
        {
            var pending = graph.LocalAction(_ => ValueTask.FromResult(new ChangeResult(true)), name: "Configure");
            graph.Scope(new AllTargets(), scope =>
            {
                var changed = scope.WriteFile(scope.Platform.Linux(Config), "new"u8.ToArray(), name: "Config");
                scope.ServiceEnsure(scope.Platform.Linux(Service),
                    restartOnChange: [deferredRestart ? pending : changed],
                    reloadOnChange: [deferredRestart ? changed : pending], name: Step);
            });
        });

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertStep("controller", "Configure", PlanDisposition.Deferred)
            .AssertChanged(TargetId, "Config")
            .AssertStep(TargetId, Step, PlanDisposition.Deferred);
        Assert.Empty(target.Commands);
        Assert.Empty(target.ServiceActions);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged(TargetId, Step);
        Assert.Equal((Name, ServiceAction.Restart), Assert.Single(target.ServiceActions));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostLocalTriggerDeferralRespectsRestartPrecedence(bool deferredRestart)
    {
        var secret = new SecretRef("test", "config");
        var fixture = LinuxFixture(ServiceState.Running).WithSecret(secret, "secret");
        var target = fixture.Target(TargetId);
        var pipeline = PipelineBuilder.Build("known change with provisional secret", graph =>
        {
            var changed = graph.WriteFile(graph.Platform.Linux("/unit.conf"), "new"u8.ToArray(), name: "Unit");
            var path = graph.Platform.Linux(Config);
            graph.WriteFile(path, "initial"u8.ToArray());
            var pending = graph.WriteSecretFile(path, secret,
                graph.Platform.Linux(new PosixFileAccess(null, null, UnixFileMode.UserRead)), name: "Secret");
            graph.ServiceEnsure(graph.Platform.Linux(Service),
                restartOnChange: [deferredRestart ? pending : changed],
                reloadOnChange: [deferredRestart ? changed : pending], name: Step);
        });

        var plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertChanged(TargetId, "Unit")
            .AssertStep(TargetId, "Secret", PlanDisposition.Deferred)
            .AssertStep(TargetId, Step, deferredRestart ? PlanDisposition.Deferred : PlanDisposition.Change);
        Assert.NotEqual("Will reload.", Assert.Single(plan.Steps, step => step.Path[^1] == Step).Summary);
        target.AssertCommandInvoked(LinuxOsCommands.ReadServiceState(Service).Script, deferredRestart ? 0 : 1);
        Assert.Empty(target.ServiceActions);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged(TargetId, Step);
        Assert.Equal((Name, ServiceAction.Restart), Assert.Single(target.ServiceActions));
    }

    [Fact]
    public void UndefinedReloadDependencyIsRejectedByChecker()
    {
        var pipeline = PipelineBuilder.Build("invalid reload dependency", graph =>
            graph.ServiceEnsure(graph.Platform.Linux(Service), reloadOnChange: [new ValueRef<ChangeResult>("undefined")]));
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [Host(TargetId, TargetOs.Linux)] });

        var check = new PipelineChecker().Check(request);

        Assert.False(check.Succeeded);
        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "VALUE_UNDEFINED");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void WindowsOnlyReloadDeclarationFailsStaticCheck(bool ensure, bool windowsOnlyProfile)
    {
        var pipeline = ReloadDeclaration(ensure, windowsOnlyProfile: windowsOnlyProfile);
        var environment = new EnvironmentConfig("test")
        {
            Targets = windowsOnlyProfile
                ? [Host("windows", TargetOs.Windows), Host("linux", TargetOs.Linux)]
                : [Host("windows", TargetOs.Windows)]
        };
        var request = new EngineRequest(pipeline, environment);

        var check = new PipelineChecker().Check(request);

        Assert.False(check.Succeeded);
        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "SERVICE_RELOAD_UNSUPPORTED");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixedPlatformReloadDeclarationFailsOnWindowsDuringPlanAndApply(bool ensure)
    {
        var environment = new EnvironmentConfig("test")
        {
            Targets = [Host("linux", TargetOs.Linux), Host("windows", TargetOs.Windows)]
        };
        var fixture = new PipelineFixture(environment);
        var linux = fixture.Target("linux").WithService(Name, ServiceState.Running).WithFile(Config, "new");
        var windows = fixture.Target("windows").WithService(Name, ServiceState.Running).WithFile(@"C:\app.conf", "new");
        var pipeline = ReloadDeclaration(ensure);
        Assert.True(new PipelineChecker().Check(new EngineRequest(pipeline, environment)).Succeeded);

        var plan = await fixture.PlanAsync(pipeline);
        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Code == "SERVICE_RELOAD_UNSUPPORTED");

        var apply = await fixture.ApplyAsync(pipeline);
        Assert.False(apply.Succeeded);
        Assert.Contains(apply.Diagnostics, diagnostic => diagnostic.Code == "SERVICE_RELOAD_UNSUPPORTED");
        Assert.Empty(apply.Steps);
        Assert.Empty(windows.Commands);
        Assert.Empty(windows.ServiceActions);
        Assert.Empty(linux.ServiceActions);
        windows.AssertService(Name, ServiceState.Running);
        linux.AssertService(Name, ServiceState.Running);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeferredConditionalReloadFailsOnWindowsDuringApply(bool ensure)
    {
        var environment = new EnvironmentConfig("test")
        {
            Targets = [Host("linux", TargetOs.Linux), Host("windows", TargetOs.Windows)]
        };
        var fixture = new PipelineFixture(environment);
        fixture.Target("linux").WithService(Name, ServiceState.Running).WithFile(Config, "new");
        var windows = fixture.Target("windows").WithService(Name, ServiceState.Running).WithFile(@"C:\app.conf", "new");
        var pipeline = ReloadDeclaration(ensure, conditional: true);

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertStep("windows", Step, PlanDisposition.Deferred);
        Assert.Empty(windows.Commands);

        var apply = await fixture.ApplyAsync(pipeline);
        Assert.False(apply.Succeeded);
        Assert.NotEmpty(apply.Steps);
        apply.AssertStep("controller", "Enable reload", StepOutcome.Changed)
            .AssertStep("windows", Step, StepOutcome.Failed);
        Assert.Contains(apply.Diagnostics, diagnostic => diagnostic.Code == "SERVICE_RELOAD_UNSUPPORTED" &&
            diagnostic.Message.Contains("'windows'", StringComparison.Ordinal));
        Assert.Empty(windows.Commands);
        Assert.Empty(windows.ServiceActions);
        windows.AssertService(Name, ServiceState.Running);
    }

    [Fact]
    public async Task SimulatorRejectsStoppedReloadAndOnlyRestartInvokesStopCallback()
    {
        var transport = new InMemoryTargetTransport();
        var host = transport.AddHost(Host(TargetId, TargetOs.Linux));
        host.Services[Name] = ServiceState.Stopped;
        var stops = 0;
        host.ServiceStopped = (target, name, _) =>
        {
            Assert.Equal(Name, name);
            Assert.Equal(ServiceState.Stopped, target.Services[name]);
            stops++;
            return ValueTask.CompletedTask;
        };
        await using var session = await transport.OpenSessionAsync(host.Target);

        ShellCommand Command(ServiceAction action) => LinuxOsCommands.ChangeService(Service, action) with
        {
            Environment = new Dictionary<string, string>
            {
                ["GANTRY_ENGINE_OPERATION"] = "service-change",
                ["GANTRY_ENGINE_SERVICE"] = Name,
                ["GANTRY_ENGINE_ARGUMENT"] = action.ToString()
            }
        };

        Assert.NotEqual(0, (await session.ExecuteAsync(Command(ServiceAction.Reload))).ExitCode);
        Assert.Equal(ServiceState.Stopped, host.Services[Name]);
        Assert.Empty(host.ServiceActions);
        Assert.Equal(0, stops);
        host.Services[Name] = ServiceState.Running;

        Assert.Equal(0, (await session.ExecuteAsync(Command(ServiceAction.Reload))).ExitCode);
        Assert.Equal(ServiceState.Running, host.Services[Name]);
        Assert.Equal(0, stops);
        Assert.Equal(0, (await session.ExecuteAsync(Command(ServiceAction.Restart))).ExitCode);
        Assert.Equal(ServiceState.Running, host.Services[Name]);
        Assert.Equal(1, stops);
        Assert.Equal([(Name, ServiceAction.Reload), (Name, ServiceAction.Restart)], host.ServiceActions);
    }

    private static Pipeline ReloadDeclaration(bool ensure, bool conditional = false, bool windowsOnlyProfile = false) =>
        PipelineBuilder.Build("mixed reload", graph =>
        {
            var condition = conditional
                ? graph.LocalAction(_ => ValueTask.FromResult(true), name: "Enable reload")
                : null;
            graph.Scope(new AllTargets(), scope =>
            {
                if (condition is null)
                    Declare(scope);
                else
                    scope.When(condition, Declare);
            });

            void Declare(ScopeBuilder scope)
            {
                var service = windowsOnlyProfile
                    ? scope.Platform.Windows(WindowsService)
                    : scope.Platform.Select(Service, WindowsService);
                if (ensure)
                {
                    var changed = scope.WriteFile(scope.Platform.Select(Config, @"C:\app.conf"), "new"u8.ToArray());
                    scope.ServiceEnsure(service, name: Step, reloadOnChange: [changed]);
                }
                else
                    scope.ServiceAction(service, ServiceAction.Reload, Step);
            }
        });

    private static PipelineFixture LinuxFixture(ServiceState state) => new PipelineFixture()
        .WithTarget(Host(TargetId, TargetOs.Linux), target => target.WithService(Name, state));

    private static TargetHost Host(string id, TargetOs os) => new(id, "example.invalid", os);
}
