using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.Engine.Testing;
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
    [InlineData(ServiceState.Running, ServiceState.Running, true, ServiceAction.Restart)]
    [InlineData(ServiceState.Running, ServiceState.Running, false, ServiceAction.Reload)]
    [InlineData(ServiceState.Stopped, ServiceState.Running, true, ServiceAction.Start)]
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

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep(TargetId, Step,
            expected is null ? StepOutcome.Unchanged : StepOutcome.Changed);
        target.AssertService(Name, desired);
        if (expected is { } action)
            Assert.Equal((Name, action), Assert.Single(target.ServiceActions));
        else
            Assert.Empty(target.ServiceActions);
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
    [InlineData(false)]
    [InlineData(true)]
    public void WindowsOnlyReloadDeclarationFailsStaticCheck(bool ensure)
    {
        var pipeline = ReloadDeclaration(ensure);
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [Host("windows", TargetOs.Windows)] });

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
        Assert.Empty(windows.Commands);
        Assert.Empty(windows.ServiceActions);
        if (ensure)
            Assert.Empty(linux.ServiceActions);
        else
            Assert.All(linux.ServiceActions, action => Assert.Equal((Name, ServiceAction.Reload), action));
        windows.AssertService(Name, ServiceState.Running);
        linux.AssertService(Name, ServiceState.Running);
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

    private static Pipeline ReloadDeclaration(bool ensure) => PipelineBuilder.Build("mixed reload", graph =>
        graph.Scope(new AllTargets(), scope =>
        {
            var service = scope.Platform.Select(Service, WindowsService);
            if (ensure)
            {
                var changed = scope.WriteFile(scope.Platform.Select(Config, @"C:\app.conf"), "new"u8.ToArray());
                scope.ServiceEnsure(service, name: Step, reloadOnChange: [changed]);
            }
            else
                scope.ServiceAction(service, ServiceAction.Reload, Step);
        }));

    private static PipelineFixture LinuxFixture(ServiceState state) => new PipelineFixture()
        .WithTarget(Host(TargetId, TargetOs.Linux), target => target.WithService(Name, state));

    private static TargetHost Host(string id, TargetOs os) => new(id, "example.invalid", os);
}
