using System.Diagnostics;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.Modules.Linux;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class SystemdTimerTests
{
    private const string Timer = "disk-report.timer";
    private const string ServicePath = "/etc/systemd/system/disk-report.service";
    private const string TimerPath = "/etc/systemd/system/disk-report.timer";
    private const string ServiceContent = "[Service]\nType=oneshot\nExecStart=/usr/local/bin/disk-report --summary\n";
    private const string TimerContent = "[Timer]\nOnCalendar=daily\nPersistent=true\nUnit=disk-report.service\n\n[Install]\nWantedBy=timers.target\n";
    private const string RawServiceContent = "# Résumé\r\n[Service]\r\nType=oneshot\r\nUser=reports\r\n" +
        "Environment=\"REPORT_ID=%n\"\r\nExecStart=/usr/local/bin/disk-report --summary\r\n";
    private const string RawTimerContent = "[Unit]\nDescription=Disk report timer\n\n" +
        "[Timer]\nOnBootSec=15min\nOnUnitActiveSec=1h\nRandomizedDelaySec=5min\nUnit=disk-report.service\n\n" +
        "[Install]\nWantedBy=timers.target";
    private const string Reload = "systemctl daemon-reload";
    private static string ReloadProbe => Reconcile(Present(), "Disk report: reload units").Probe.Linux.Script;
    private static string VerificationProbe => Reconcile(Present(), "Disk report: verify loaded units").Probe.Linux.Script;
    private static string StopProbe => Reconcile(Absent(), "Disk report: stop timer").Probe.Linux.Script;
    private const string Stop = "systemctl stop -- 'disk-report.timer'";
    private static string BootProbe => Reconcile(Present(), "Disk report: enable timer").Probe.Linux.Script;
    private static string Enable => Reconcile(Present(), "Disk report: enable timer").BuildApply(true, null!).Script;
    private static string FilesProbe => Reconcile(Absent(), "Disk report: remove units").Probe.Linux.Script;
    private static string EnabledProbe => Reconcile(Absent(), "Disk report: disable timer").Probe.Linux.Script;
    private static string Disable => Reconcile(Absent(), "Disk report: disable timer").BuildApply("1 0", null!).Script;
    private static string Remove => Reconcile(Absent(), "Disk report: remove units").BuildApply(true, null!).Script;
    private static readonly TargetHost Linux = new("linux", "example.invalid", TargetOs.Linux);
    private static CommandResult Success(string output = "") => new(0, output, "");
    private static Pipeline Present(string calendar = "daily", bool persistent = true) =>
        PipelineBuilder.Build("timer", builder => builder.EnsureSystemdTimer("disk-report",
            "/usr/local/bin/disk-report --summary", calendar, persistent: persistent, name: "Disk report"));
    private static Pipeline Absent() => PipelineBuilder.Build("timer", builder =>
        builder.EnsureSystemdTimer("disk-report", state: LinuxResourceState.Absent, name: "Disk report"));

    private static IEnumerable<IrNode> Flatten(IEnumerable<IrNode> nodes) => nodes.SelectMany(node =>
        node is WhenNode when ? new[] { node }.Concat(Flatten(when.ThenBody)).Concat(Flatten(when.OtherwiseBody)) : [node]);

    private static ReconcileNode Reconcile(Pipeline pipeline, string name) =>
        Flatten(pipeline.Body).OfType<ReconcileNode>().Single(node => node.Name == name);

    private static string UnitState(string fragment, bool reload = false, string loadState = "loaded", int status = 0) =>
        $"{status}\nLoadState={loadState}\nFragmentPath={fragment}\nNeedDaemonReload={(reload ? "yes" : "no")}\n";

    private static string Activity(string state, string active = "inactive") => state + $"ActiveState={active}\n";
    private static string MissingUnit => UnitState("", loadState: "not-found", status: 4);
    private static string LoadedUnits => UnitState(ServicePath) + UnitState(TimerPath);
    private static string VerifiedUnits => UnitState(TimerPath) + UnitState(ServicePath);
    private static string MissingUnits => MissingUnit + MissingUnit;

    [Fact]
    public async Task CreatesUnitsAndEnablesTimerThenConverges()
    {
        // The in-memory transport does not load unit files on daemon-reload. Seed the service state
        // that the real manager exposes after the first reload.
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithService(Timer, ServiceState.Stopped)
            .WithCommandResponses(ReloadProbe, new CommandResult(1, "", "Unit not found"), Success(LoadedUnits))
            .WithCommandResponse(VerificationProbe, Success(VerifiedUnits))
            .WithCommandResponse(BootProbe, Success("0 0"))
            .WithCommandResponse(Enable, Success())
            .WithCommandResponse(Reload, Success()));
        var pipeline = Present();
        var target = fixture.Target("linux");

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertChanged("linux", "Disk report: write service")
            .AssertChanged("linux", "Disk report: write timer");
        target.AssertFileMissing(ServicePath);
        target.AssertFileMissing(TimerPath);
        target.AssertCommandInvoked(Reload, 0);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        target.WithCommandResponse(BootProbe, Success("1 0"));
        await fixture.AssertIdempotentAsync(pipeline);
        target.AssertFile(ServicePath, ServiceContent);
        target.AssertFile(TimerPath, TimerContent);
        target.AssertService(Timer, ServiceState.Running);
        target.AssertCommandInvoked(Reload, 1);
        target.AssertCommandInvoked("systemctl start -- 'disk-report.timer'", 1);
        Assert.Single(target.Commands, command =>
            command.Script.Contains("systemctl enable -- 'disk-report.timer'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RawUnitsUseTheSameLifecycleAndPreserveLiteralContent()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithService(Timer, ServiceState.Stopped)
            .WithCommandResponse(ReloadProbe, Success(LoadedUnits))
            .WithCommandResponse(VerificationProbe, Success(VerifiedUnits))
            .WithCommandResponse(BootProbe, Success("0 0"))
            .WithCommandResponse(Enable, Success())
            .WithCommandResponse(Reload, Success())
            .WithCommandResponse("printf changed", Success()));
        var pipeline = PipelineBuilder.Build("timer", builder =>
        {
            var changed = builder.EnsureSystemdTimer("disk-report",
                units: (ServiceContent: RawServiceContent, TimerContent: RawTimerContent), name: "Disk report");
            builder.When(builder.Compute(changed, result => result.Changed), scope =>
                scope.ExecWrite(new ShellCommand("printf changed")));
        });
        var target = fixture.Target("linux");

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertChanged("linux", "Disk report: write service")
            .AssertChanged("linux", "Disk report: write timer");
        target.AssertFileMissing(ServicePath);
        target.AssertFileMissing(TimerPath);
        target.AssertCommandInvoked(Reload, 0);
        target.AssertCommandInvoked(Enable, 0);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        target.WithCommandResponse(BootProbe, Success("1 0"));
        await fixture.AssertIdempotentAsync(pipeline);
        target.AssertFile(ServicePath, RawServiceContent);
        target.AssertFile(TimerPath, RawTimerContent);
        target.AssertService(Timer, ServiceState.Running);
        target.AssertCommandInvoked(Reload, 1);
        target.AssertCommandInvoked(Enable, 1);
        target.AssertCommandInvoked("systemctl start -- 'disk-report.timer'", 1);
        target.AssertCommandInvoked("printf changed", 1);

        // Custom command responses model the manager and filesystem after removal.
        // The in-memory transport does not execute shell commands to remove the actual files.
        target.WithCommandResponse(StopProbe, Success(Activity(UnitState(TimerPath), "active")))
            .WithCommandResponse(Stop, Success())
            .WithCommandResponse(EnabledProbe, Success("1 0"))
            .WithCommandResponse(Disable, Success())
            .WithCommandResponse(FilesProbe, Success("present"))
            .WithCommandResponse(Remove, Success());
        (await fixture.ApplyAsync(Absent())).AssertSucceeded()
            .AssertChanged("linux", "Disk report: stop timer")
            .AssertChanged("linux", "Disk report: disable timer")
            .AssertChanged("linux", "Disk report: remove units");
        target.WithCommandResponse(StopProbe, Success(Activity(MissingUnit)))
            .WithCommandResponse(EnabledProbe, Success("0 0"))
            .WithCommandResponse(FilesProbe, Success(MissingUnits));
        await fixture.AssertIdempotentAsync(Absent());
        target.AssertCommandInvoked(Stop, 1);
        target.AssertCommandInvoked(Disable, 1);
        target.AssertCommandInvoked(Remove, 1);
    }

    [Fact]
    public async Task ChangingScheduleReloadsAndRestartsOnlyTimer()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithFile(ServicePath, ServiceContent)
            .WithFile(TimerPath, TimerContent)
            .WithService(Timer, ServiceState.Running)
            .WithCommandResponse(ReloadProbe, Success(LoadedUnits))
            .WithCommandResponse(VerificationProbe, Success(VerifiedUnits))
            .WithCommandResponse(BootProbe, Success("1 0"))
            .WithCommandResponse(Reload, Success()));

        // Establish the unchanged initial state.
        (await fixture.ApplyAsync(Present())).AssertSucceeded();
        var target = fixture.Target("linux");
        var result = await fixture.AssertIdempotentAsync(Present("weekly", persistent: false));
        result.AssertStep("linux", "Disk report: write service", StepOutcome.Unchanged)
            .AssertStep("linux", "Disk report: write timer", StepOutcome.Unchanged);
        target.AssertFile(ServicePath, ServiceContent);
        target.AssertFile(TimerPath, TimerContent.Replace("daily", "weekly").Replace("true", "false"));
        target.AssertCommandInvoked(Reload, 1);
        target.AssertCommandInvoked("systemctl restart -- 'disk-report.timer'", 1);
        target.AssertCommandInvoked("systemctl start -- 'disk-report.service'", 0);
    }

    [Fact]
    public async Task RemovesOnlyManagedTimerAndUnitFilesThenConverges()
    {
        // FilesProbe and StopProbe model state after the scripted removal command.
        // The fixture does not execute shell commands or mutate files for custom command responses.
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithService(Timer, ServiceState.Running)
            .WithService("disk-report.service", ServiceState.Running)
            .WithCommandResponse(StopProbe, Success(Activity(UnitState(TimerPath), "active")))
            .WithCommandResponse(Stop, Success())
            .WithCommandResponse(FilesProbe, Success("present"))
            .WithCommandResponse(EnabledProbe, Success("1 0"))
            .WithCommandResponse(Disable, Success())
            .WithCommandResponse(Remove, Success()));
        var target = fixture.Target("linux");

        (await fixture.PlanAsync(Absent())).AssertSucceeded()
            .AssertChanged("linux", "Disk report: stop timer");
        target.AssertCommandInvoked(Remove, 0);
        (await fixture.ApplyAsync(Absent())).AssertSucceeded()
            .AssertChanged("linux", "Disk report: stop timer")
            .AssertChanged("linux", "Disk report: disable timer")
            .AssertChanged("linux", "Disk report: remove units");
        target
            .WithCommandResponse(StopProbe, Success(Activity(MissingUnit)))
            .WithCommandResponse(FilesProbe, Success(MissingUnits))
            .WithCommandResponse(EnabledProbe, Success("0 0"));
        await fixture.AssertIdempotentAsync(Absent());

        target.AssertService("disk-report.service", ServiceState.Running);
        target.AssertCommandInvoked("systemctl stop -- 'disk-report.timer'", 1);
        target.AssertCommandInvoked(Disable, 1);
        target.AssertCommandInvoked(Remove, 1);
        var commands = target.Commands.Select(command => command.Script).ToList();
        Assert.True(commands.IndexOf("systemctl stop -- 'disk-report.timer'") < commands.IndexOf(Disable));
        Assert.True(commands.IndexOf(Disable) < commands.IndexOf(Remove));
    }

    [Fact]
    public async Task AbsentDoesNotStopSameNamedUnmanagedTimer()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithService(Timer, ServiceState.Running)
            .WithCommandResponse(StopProbe, Success(Activity(UnitState("/usr/lib/systemd/system/disk-report.timer"), "active")))
            .WithCommandResponse(EnabledProbe, Success("0 0"))
            .WithCommandResponse(FilesProbe, Success(UnitState("/usr/lib/systemd/system/disk-report.timer") + MissingUnit)));

        await fixture.AssertIdempotentAsync(Absent());
        var target = fixture.Target("linux");
        target.AssertService(Timer, ServiceState.Running);
        target.AssertCommandInvoked(Disable, 0);
        target.AssertCommandInvoked(Remove, 0);
    }

    [Fact]
    public async Task StopsCachedManagedTimerEvenWhenItsFileIsMissing()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithService(Timer, ServiceState.Running)
            .WithCommandResponse(StopProbe, Success(Activity(UnitState(TimerPath, reload: true), "active")))
            .WithCommandResponse(Stop, Success())
            .WithCommandResponse(EnabledProbe, Success("1 0"))
            .WithCommandResponse(Disable, Success())
            .WithCommandResponse(FilesProbe, Success(UnitState(TimerPath, reload: true) + MissingUnit))
            .WithCommandResponse(Remove, Success()));

        (await fixture.ApplyAsync(Absent())).AssertSucceeded()
            .AssertChanged("linux", "Disk report: stop timer")
            .AssertChanged("linux", "Disk report: remove units");
        var target = fixture.Target("linux");
        target.WithCommandResponse(StopProbe, Success(Activity(MissingUnit)))
            .WithCommandResponse(EnabledProbe, Success("0 0"))
            .WithCommandResponse(FilesProbe, Success(MissingUnits));
        await fixture.AssertIdempotentAsync(Absent());
        target.AssertCommandInvoked("systemctl stop -- 'disk-report.timer'", 1);
        target.AssertCommandInvoked(Disable, 1);
        target.AssertCommandInvoked(Remove, 1);
    }

    [Fact]
    public async Task StopOnlyChangeSurvivesManagerGarbageCollection()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithCommandResponse(StopProbe, Success(Activity(UnitState(TimerPath, reload: true), "active")))
            .WithCommandResponse(Stop, Success())
            .WithCommandResponse(EnabledProbe, Success("0 0"))
            .WithCommandResponse(FilesProbe, Success(MissingUnits))
            .WithCommandResponse("printf changed", Success()));
        var pipeline = PipelineBuilder.Build("timer", builder =>
        {
            var changed = builder.EnsureSystemdTimer("disk-report", state: LinuxResourceState.Absent, name: "Disk report");
            builder.When(builder.Compute(changed, value => value.Changed), scope =>
                scope.ExecWrite(new ShellCommand("printf changed")));
        });

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertChanged("linux", "Disk report: stop timer")
            .AssertStep("linux", "Disk report: disable timer", StepOutcome.Unchanged)
            .AssertStep("linux", "Disk report: remove units", StepOutcome.Unchanged);
        var target = fixture.Target("linux");
        target.WithCommandResponse(StopProbe, Success(Activity(MissingUnit)));
        await fixture.AssertIdempotentAsync(pipeline);
        target.AssertCommandInvoked(Stop, 1);
        target.AssertCommandInvoked(Remove, 0);
        target.AssertCommandInvoked("printf changed", 1);
    }

    [Fact]
    public async Task MissingPersistentBootLinkChangesEvenWhenGenericSettingsAreEnabled()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithFile(ServicePath, ServiceContent)
            .WithFile(TimerPath, TimerContent)
            .WithService(Timer, ServiceState.Running)
            .WithCommandResponse(ReloadProbe, Success(LoadedUnits))
            .WithCommandResponse(VerificationProbe, Success(VerifiedUnits))
            .WithCommandResponse(BootProbe, Success("0 1"))
            .WithCommandResponse(Enable, Success())
            .WithCommandResponse("printf changed", Success()));
        // The generic service setting reports enabled despite the missing persistent link.
        (await fixture.ApplyAsync(PipelineBuilder.Build("seed", builder =>
            builder.ServiceEnsure(builder.Platform.Linux(new SystemdServiceSpec(Timer, Enabled: true)))))).AssertSucceeded();
        var pipeline = PipelineBuilder.Build("timer", builder =>
        {
            var changed = builder.EnsureSystemdTimer("disk-report", "/usr/local/bin/disk-report --summary", "daily", name: "Disk report");
            builder.When(builder.Compute(changed, value => value.Changed), scope =>
                scope.ExecWrite(new ShellCommand("printf changed")));
        });
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertChanged("linux", "Disk report: enable timer");
        var target = fixture.Target("linux");
        target.WithCommandResponse(BootProbe, Success("1 1"));
        await fixture.AssertIdempotentAsync(pipeline);
        target.AssertCommandInvoked(Enable, 1);
        target.AssertCommandInvoked(Reload, 0);
        target.AssertCommandInvoked("systemctl restart -- 'disk-report.timer'", 0);
        target.AssertCommandInvoked("printf changed", 1);
    }

    [Theory]
    [InlineData(0, 45, 1)] // Enable returned success, but post-enable verification failed.
    [InlineData(45, 0, 0)] // A conflicting persistent link blocks the enable attempt.
    public async Task BootLinkFailurePreventsActivation(int probeStatus, int applyStatus, int enableCalls)
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithFile(ServicePath, ServiceContent)
            .WithFile(TimerPath, TimerContent)
            .WithService(Timer, ServiceState.Stopped)
            .WithCommandResponse(ReloadProbe, Success(LoadedUnits))
            .WithCommandResponse(VerificationProbe, Success(VerifiedUnits))
            .WithCommandResponse(BootProbe, new CommandResult(probeStatus, "0 0", ""))
            .WithCommandResponse(Enable, new CommandResult(applyStatus, "", "")));

        Assert.False((await fixture.ApplyAsync(Present())).Succeeded);
        var target = fixture.Target("linux");
        target.AssertCommandInvoked(Enable, enableCalls);
        target.AssertCommandInvoked("systemctl start -- 'disk-report.timer'", 0);
        target.AssertCommandInvoked("systemctl restart -- 'disk-report.timer'", 0);
    }

    [Fact]
    public async Task RemovesPartialInstallationEvenWhenTimerIsMissing()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithCommandResponse(StopProbe, Success(Activity(MissingUnit)))
            .WithCommandResponse(EnabledProbe, Success("0 0"))
            .WithCommandResponse(FilesProbe, Success("present"))
            .WithCommandResponse(Remove, Success()));

        (await fixture.ApplyAsync(Absent())).AssertSucceeded()
            .AssertChanged("linux", "Disk report: remove units");
        fixture.Target("linux").AssertCommandInvoked(Remove, 1);
        fixture.Target("linux").AssertCommandInvoked(Disable, 0);
    }

    [Fact]
    public async Task RemovalProbeFailureDoesNotRemoveFiles()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithCommandResponse(StopProbe, new CommandResult(2, "", "probe failed")));
        Assert.False((await fixture.ApplyAsync(Absent())).Succeeded);
        fixture.Target("linux").AssertCommandInvoked(Remove, 0);
    }

    [Fact]
    public async Task ReloadFailurePreventsServiceAction()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithService(Timer, ServiceState.Stopped)
            .WithCommandResponse(ReloadProbe, Success(LoadedUnits))
            .WithCommandResponse(VerificationProbe, Success(VerifiedUnits))
            .WithCommandResponse(BootProbe, Success("1 0"))
            .WithCommandResponse(Reload, new CommandResult(1, "", "reload failed")));

        var result = await fixture.ApplyAsync(Present());
        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "RECONCILE_APPLY_FAILED");
        fixture.Target("linux").AssertCommandInvoked("systemctl start -- 'disk-report.timer'", 0);
    }

    [Theory]
    [InlineData(true, true, "loaded", "/usr/lib/systemd/system/disk-report.timer")]
    [InlineData(true, false, "loaded", "/usr/lib/systemd/system/disk-report.service")]
    [InlineData(true, true, "error", TimerPath)]
    [InlineData(true, false, "error", ServicePath)]
    [InlineData(false, true, "loaded", TimerPath + " ")]
    public async Task VerificationMismatchPreventsActivation(bool reload, bool timer, string loadState, string fragment)
    {
        var mismatch = UnitState(fragment, loadState: loadState);
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithFile(ServicePath, ServiceContent)
            .WithFile(TimerPath, TimerContent)
            .WithService(Timer, ServiceState.Stopped)
            .WithCommandResponse(ReloadProbe, Success(UnitState(ServicePath, reload: reload) + UnitState(TimerPath)))
            .WithCommandResponse(VerificationProbe, Success(timer ? mismatch + UnitState(ServicePath) : UnitState(TimerPath) + mismatch))
            .WithCommandResponse(Reload, Success()));

        var result = await fixture.ApplyAsync(Present());
        Assert.False(result.Succeeded);
        var target = fixture.Target("linux");
        target.AssertCommandInvoked(Reload, reload ? 1 : 0);
        target.AssertCommandInvoked(VerificationProbe, 1);
        target.AssertService(Timer, ServiceState.Stopped);
        target.AssertCommandInvoked("systemctl start -- 'disk-report.timer'", 0);
        target.AssertCommandInvoked("systemctl restart -- 'disk-report.timer'", 0);
        Assert.DoesNotContain(target.Commands, command =>
            command.Script.Contains("systemctl enable -- 'disk-report.timer'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StaleManagerStateTriggersReloadWithoutFileChanges()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithFile(ServicePath, ServiceContent)
            .WithFile(TimerPath, TimerContent)
            .WithService(Timer, ServiceState.Running)
            .WithCommandResponse(ReloadProbe, Success(LoadedUnits))
            .WithCommandResponse(VerificationProbe, Success(VerifiedUnits))
            .WithCommandResponse(BootProbe, Success("1 0"))
            .WithCommandResponse(Reload, Success()));

        (await fixture.ApplyAsync(Present())).AssertSucceeded();
        fixture.Target("linux").WithCommandResponses(ReloadProbe, Success(UnitState(ServicePath, reload: true) + UnitState(TimerPath)), Success(LoadedUnits))
            .WithCommandResponse(VerificationProbe, Success(VerifiedUnits))
            .WithCommandResponse(BootProbe, Success("1 0"));
        // The first response is used by apply, since reload dependencies are deferred during plan.
        await fixture.AssertIdempotentAsync(Present());
        fixture.Target("linux").AssertCommandInvoked(Reload, 1);
        fixture.Target("linux").AssertCommandInvoked("systemctl restart -- 'disk-report.timer'", 1);
    }

    [Fact]
    public async Task DisableFailurePreventsUnitRemoval()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithService(Timer, ServiceState.Stopped)
            .WithCommandResponse(StopProbe, Success(Activity(UnitState(TimerPath))))
            .WithCommandResponse(FilesProbe, Success("present"))
            .WithCommandResponse(EnabledProbe, Success("1 0"))
            .WithCommandResponse(Disable, new CommandResult(1, "", "disable failed")));

        var result = await fixture.ApplyAsync(Absent());
        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "RECONCILE_APPLY_FAILED");
        fixture.Target("linux").AssertCommandInvoked(Remove, 0);
    }

    [Fact]
    public async Task FailedRemovalReloadIsRetriedAfterTheFilesAreGone()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithCommandResponse(StopProbe, Success(Activity(MissingUnit)))
            .WithCommandResponse(EnabledProbe, Success("0 0"))
            .WithCommandResponse(FilesProbe, Success("present"))
            .WithCommandResponses(Remove, new CommandResult(1, "", "reload failed"), Success()));
        var target = fixture.Target("linux");

        Assert.False((await fixture.ApplyAsync(Absent())).Succeeded);
        target
            .WithCommandResponse(FilesProbe, Success(MissingUnit + UnitState(ServicePath, reload: true)));
        (await fixture.ApplyAsync(Absent())).AssertSucceeded().AssertChanged("linux", "Disk report: remove units");
        target.WithCommandResponse(FilesProbe, Success(MissingUnits));
        (await fixture.ApplyAsync(Absent())).AssertSucceeded()
            .AssertStep("linux", "Disk report: remove units", StepOutcome.Unchanged);
        target.AssertCommandInvoked(Remove, 2);
        target.AssertCommandInvoked("systemctl stop -- 'disk-report.timer'", 0);
        target.AssertCommandInvoked(Disable, 0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public async Task CachedNotFoundStateTriggersPresentReloadWithoutFileChanges(int status)
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithFile(ServicePath, ServiceContent)
            .WithFile(TimerPath, TimerContent)
            .WithService(Timer, ServiceState.Running)
            .WithCommandResponse(ReloadProbe, Success(LoadedUnits))
            .WithCommandResponse(VerificationProbe, Success(VerifiedUnits))
            .WithCommandResponse(BootProbe, Success("1 0"))
            .WithCommandResponse(Reload, Success()));

        (await fixture.ApplyAsync(Present())).AssertSucceeded();
        fixture.Target("linux").WithCommandResponse(ReloadProbe,
            Success(UnitState("", loadState: "not-found", status: status) + UnitState(TimerPath)));
        (await fixture.ApplyAsync(Present())).AssertSucceeded();
        fixture.Target("linux").WithCommandResponse(ReloadProbe, Success(LoadedUnits))
            .WithCommandResponse(VerificationProbe, Success(VerifiedUnits))
            .WithCommandResponse(BootProbe, Success("1 0"));
        await fixture.AssertIdempotentAsync(Present());
        fixture.Target("linux").AssertCommandInvoked(Reload, 1);
        fixture.Target("linux").AssertCommandInvoked("systemctl restart -- 'disk-report.timer'", 1);
    }

    [Fact]
    public async Task ManagerFailureWhenFilesAreAbsentDoesNotSilentlyConverge()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithCommandResponse(StopProbe, Success(Activity(UnitState("", loadState: "not-found", status: 1))))
            .WithCommandResponse(EnabledProbe, Success("0 0"))
            .WithCommandResponse(FilesProbe, Success(UnitState("", loadState: "not-found", status: 1) + MissingUnit)));

        Assert.False((await fixture.ApplyAsync(Absent())).Succeeded);
        fixture.Target("linux").AssertCommandInvoked(Remove, 0);
    }

    [Theory]
    [InlineData("0 0", 0, true)]
    [InlineData("0 0", 45, false)]
    [InlineData("bad", 0, false)]
    [InlineData("", 1, false)]
    public async Task InstallationProbeFailsClosedOnUnexpectedResults(string state, int exitCode, bool succeeds)
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithCommandResponse(StopProbe, Success(Activity(MissingUnit)))
            .WithCommandResponse(EnabledProbe, new CommandResult(exitCode, state, ""))
            .WithCommandResponse(FilesProbe, Success("present"))
            .WithCommandResponse(Remove, Success()));

        Assert.Equal(succeeds, (await fixture.ApplyAsync(Absent())).Succeeded);
        fixture.Target("linux").AssertCommandInvoked(Remove, succeeds ? 1 : 0);
        fixture.Target("linux").AssertCommandInvoked(Disable, 0);
    }

    [Fact]
    public async Task AbsentWithLocalFileDoesNotStopOrDisableCachedVendorTimer()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithService(Timer, ServiceState.Running)
            .WithCommandResponse(StopProbe, Success(Activity(UnitState("/usr/lib/systemd/system/disk-report.timer"), "active")))
            .WithCommandResponse(EnabledProbe, Success("0 0"))
            .WithCommandResponse(FilesProbe, Success("present"))
            .WithCommandResponse(Remove, Success()));

        (await fixture.ApplyAsync(Absent())).AssertSucceeded();
        fixture.Target("linux").AssertService(Timer, ServiceState.Running);
        fixture.Target("linux").AssertCommandInvoked("systemctl stop -- 'disk-report.timer'", 0);
        fixture.Target("linux").AssertCommandInvoked(Disable, 0);
    }

    [Theory]
    [InlineData(LinuxResourceState.Present)]
    [InlineData(LinuxResourceState.Absent)]
    public async Task ReturnedReferenceRepresentsChanges(LinuxResourceState state)
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithService(Timer, ServiceState.Stopped)
            .WithCommandResponse(ReloadProbe, Success(LoadedUnits))
            .WithCommandResponse(VerificationProbe, Success(VerifiedUnits))
            .WithCommandResponse(BootProbe, Success("1 0"))
            .WithCommandResponse(Reload, Success())
            .WithCommandResponse(StopProbe, Success(Activity(MissingUnit)))
            .WithCommandResponse(EnabledProbe, Success("0 0"))
            .WithCommandResponse(FilesProbe, Success("present"))
            .WithCommandResponse(Remove, Success())
            .WithCommandResponse("printf changed", Success("changed")));
        var pipeline = PipelineBuilder.Build("timer", builder =>
        {
            ValueRef<ChangeResult> changed = builder.EnsureSystemdTimer("disk-report",
                state == LinuxResourceState.Present ? "/usr/local/bin/disk-report --summary" : null,
                state == LinuxResourceState.Present ? "daily" : null, state, name: "Disk report");
            builder.When(builder.Compute(changed, result => result.Changed), scope =>
                scope.ExecWrite(new ShellCommand("printf changed")));
        });
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        fixture.Target("linux")
            .WithCommandResponse(FilesProbe, Success(MissingUnits));
        await fixture.AssertIdempotentAsync(pipeline);
        fixture.Target("linux").AssertCommandInvoked("printf changed", 1);
    }

    [Fact]
    public async Task ActualFilesystemProbesRejectUnsafePathsAndRecheckBeforeRemoval()
    {
        if (!OperatingSystem.IsLinux())
            return;
        // The shared check intentionally rejects world-writable ancestors, including /tmp.
        var directory = Directory.CreateDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $".gantry-timer-test-{Guid.NewGuid():N}"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var timer = Path.Combine(directory.FullName, "disk-report.timer");
        var service = Path.Combine(directory.FullName, "disk-report.service");
        var preflight = """
            systemctl() {
                printf 'LoadState=not-found\nFragmentPath=\nNeedDaemonReload=no\nActiveState=inactive\n'
                return 4
            }
            """ + "\n" + SubstitutePaths(StopProbe);
        var removalProbe = SubstitutePaths(FilesProbe);
        var apply = SubstitutePaths(Remove);
        try
        {
            Assert.Equal(Success(Activity(MissingUnit)), await RunShell(preflight, stubSystemctl: false));
            File.WriteAllText(timer, "local timer");
            Assert.Equal(Success(Activity(MissingUnit)), await RunShell(preflight, stubSystemctl: false));
            File.WriteAllText(service, "local service");
            Assert.Equal(Success(Activity(MissingUnit)), await RunShell(preflight, stubSystemctl: false));
            Assert.Equal(Success("present\n"), await RunShell(removalProbe));
            File.Delete(service);
            File.CreateSymbolicLink(service, timer);
            foreach (var script in new[] { preflight, removalProbe, apply })
                Assert.Equal(45, (await RunShell(script)).ExitCode);
            Assert.Equal("local timer", File.ReadAllText(timer));
            Assert.NotNull(new FileInfo(service).LinkTarget);

            File.Delete(service);
            Directory.CreateDirectory(service);
            Assert.Equal(45, (await RunShell(preflight)).ExitCode);
            Directory.Delete(service);
            File.Delete(timer);
            File.CreateSymbolicLink(timer, service); // A dangling symlink is unsafe too.
            Assert.Equal(45, (await RunShell(preflight)).ExitCode);
            File.Delete(timer);
            var ancestor = Directory.CreateDirectory(Path.Combine(directory.FullName, "ancestor"));
            var link = Path.Combine(directory.FullName, "linked");
            Directory.CreateSymbolicLink(link, ancestor.FullName);
            Assert.Equal(45, (await RunShell(preflight.Replace(directory.FullName, link, StringComparison.Ordinal))).ExitCode);
            Directory.Delete(link);
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            File.SetUnixFileMode(ancestor.FullName, mode & ~UnixFileMode.UserExecute);
            if ((await RunShell("id -u")).StandardOutput.Trim() != "0")
                Assert.Equal(45, (await RunShell(preflight.Replace(directory.FullName, ancestor.FullName, StringComparison.Ordinal))).ExitCode);
            File.SetUnixFileMode(ancestor.FullName, mode);
            File.SetUnixFileMode(directory.FullName, mode | UnixFileMode.OtherWrite);
            Assert.Equal(45, (await RunShell(preflight)).ExitCode);
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        string SubstitutePaths(string script) => script.Replace(TimerPath, timer, StringComparison.Ordinal)
            .Replace(ServicePath, service, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ActualInstallationChecksPreserveVendorLinksAndRecheckBeforeUnlinking()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var directory = Directory.CreateDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $".gantry-timer-links-{Guid.NewGuid():N}"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        const string persistentPath = "/etc/systemd/system/timers.target.wants/disk-report.timer";
        const string runtimePath = "/run/systemd/system/timers.target.wants/disk-report.timer";
        var timer = directory.FullName + TimerPath;
        var persistent = directory.FullName + persistentPath;
        var runtime = directory.FullName + runtimePath;
        const string vendor = "/usr/lib/systemd/system/disk-report.timer";

        string Substitute(string script) => script
            .Replace("'" + persistentPath + "'", "'" + persistent + "'", StringComparison.Ordinal)
            .Replace("'" + runtimePath + "'", "'" + runtime + "'", StringComparison.Ordinal)
            .Replace("'" + TimerPath + "'", "'" + timer + "'", StringComparison.Ordinal)
            .Replace("'" + TimerPath + ".'", "'" + timer + ".'", StringComparison.Ordinal)
            .Replace("'" + ServicePath + "'", "'" + directory.FullName + ServicePath + "'", StringComparison.Ordinal);

        var probe = Substitute(EnabledProbe);
        var bootProbe = Substitute(BootProbe);
        var enable = Substitute(Enable);
        var removeBoth = Substitute(Reconcile(Absent(), "Disk report: disable timer").BuildApply("1 1", null!).Script);
        var removePersistent = Substitute(Disable);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(persistent)!);
            Directory.CreateDirectory(Path.GetDirectoryName(runtime)!);
            File.WriteAllText(timer, TimerContent);
            File.WriteAllText(directory.FullName + ServicePath, ServiceContent);

            File.CreateSymbolicLink(persistent, vendor);
            Assert.Equal(Success("0 0\n"), await RunShell(probe));
            Assert.Equal(45, (await RunShell(bootProbe)).ExitCode);
            Assert.Equal(45, (await RunShell(enable)).ExitCode); // Rejected before stub systemctl (99).
            Assert.Equal(vendor, new FileInfo(persistent).LinkTarget);
            Assert.Equal(45, (await RunShell(removePersistent)).ExitCode);
            Assert.Equal(vendor, new FileInfo(persistent).LinkTarget);

            File.Delete(persistent);
            File.CreateSymbolicLink(persistent, "../disk-report.timer");
            File.CreateSymbolicLink(runtime, timer);
            Assert.Equal(Success("1 1\n"), await RunShell(probe));
            Assert.Equal(Success(), await RunShell(removeBoth));
            Assert.Null(new FileInfo(persistent).LinkTarget);
            Assert.Null(new FileInfo(runtime).LinkTarget);
            File.CreateSymbolicLink(persistent, timer);
            File.CreateSymbolicLink(runtime, "../../../../etc/systemd/system/disk-report.timer");
            Assert.Equal(Success("1 1\n"), await RunShell(probe));

            File.Delete(runtime);
            File.CreateSymbolicLink(runtime, vendor);
            Assert.Equal(45, (await RunShell(removeBoth)).ExitCode);
            Assert.Equal(timer, new FileInfo(persistent).LinkTarget);
            Assert.Equal(vendor, new FileInfo(runtime).LinkTarget);
            Assert.Equal(Success("1 0\n"), await RunShell(probe));
            Assert.Equal(Success(), await RunShell(removePersistent));
            Assert.Null(new FileInfo(persistent).LinkTarget);
            Assert.Equal(vendor, new FileInfo(runtime).LinkTarget);

            // Model systemctl returning success without creating the declared boot link.
            Assert.Equal(Success("0 0\n"), await RunShell(bootProbe));
            Assert.Equal(45, (await RunShell("systemctl() { return 0; }\n" + enable, stubSystemctl: false)).ExitCode);
            Assert.Null(new FileInfo(persistent).LinkTarget);

            // A success that creates the wrong link must also fail verification, without unlinking it.
            Assert.Equal(45, (await RunShell(EnableStub(vendor) + enable, stubSystemctl: false)).ExitCode);
            Assert.Equal(vendor, new FileInfo(persistent).LinkTarget);
            File.Delete(persistent);
            Assert.Equal(Success(), await RunShell(EnableStub(timer) + enable, stubSystemctl: false));
            Assert.Equal(Success("1 0\n"), await RunShell(bootProbe));
            Assert.Equal(timer, new FileInfo(persistent).LinkTarget);
            Assert.Equal(vendor, new FileInfo(runtime).LinkTarget);
            File.Delete(persistent);

            File.CreateSymbolicLink(persistent, timer + "\n");
            Assert.Equal(Success("0 0\n"), await RunShell(probe));
            File.Delete(persistent);
            File.WriteAllText(persistent, "unrelated regular file");
            Assert.Equal(45, (await RunShell(probe)).ExitCode);
            Assert.Equal(45, (await RunShell(bootProbe)).ExitCode);
            Assert.Equal(45, (await RunShell(removePersistent)).ExitCode);
            Assert.Equal("unrelated regular file", File.ReadAllText(persistent));

            File.Delete(persistent);
            var wants = Path.GetDirectoryName(persistent)!;
            Directory.Delete(wants);
            Directory.CreateSymbolicLink(wants, Path.GetDirectoryName(runtime)!);
            Assert.Equal(45, (await RunShell(probe)).ExitCode);
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        string EnableStub(string target) => $$"""
            systemctl() {
                [ "$*" = 'enable -- disk-report.timer' ] || return 99
                ln -s -- '{{target}}' '{{persistent}}'
            }
            """ + "\n";
    }

    [Fact]
    public async Task ActualManagerProbeReadsBothUnitsDespiteNotFoundAndKeepsShellState()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var script = """
            systemctl() {
                case "$*" in
                    *disk-report.service)
                        printf 'LoadState=not-found\nFragmentPath=\nNeedDaemonReload=no\n'
                        return 4 ;;
                    *disk-report.timer)
                        printf 'LoadState=loaded\nFragmentPath=/etc/systemd/system/disk-report.timer\nNeedDaemonReload=yes\n' ;;
                    *) return 99 ;;
                esac
            }
            status=outer
            unit=outer
            state=outer
            """ + "\n" + ReloadProbe + """

            [ "$status" = outer ] && [ "$unit" = outer ] && [ "$state" = outer ]
            """;
        Assert.Equal(Success(MissingUnit + UnitState(TimerPath, reload: true)), await RunShell(script, stubSystemctl: false));
    }

    private static async Task<CommandResult> RunShell(string script, bool stubSystemctl = true)
    {
        // The generated scripts under test must never contact the live systemd manager.
        if (stubSystemctl)
            script = "systemctl() { return 99; }\n" + script;
        var startInfo = new ProcessStartInfo("/bin/sh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("-eu");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(script);
        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new CommandResult(process.ExitCode, await output, await errors);
    }

    [Theory]
    [InlineData("../disk-report")]
    [InlineData("disk/report")]
    [InlineData("-disk-report")]
    [InlineData("disk-report.timer")]
    [InlineData("disk-report.service")]
    [InlineData("disk-report@")]
    [InlineData("disk*")]
    [InlineData("disk report")]
    [InlineData("")]
    public void RejectsInvalidNames(string id)
    {
        var builder = new PipelineBuilder("timer");
        Assert.Throws<ArgumentException>(() => builder.EnsureSystemdTimer(id, "/bin/true", "daily"));
        Assert.Throws<ArgumentException>(() => builder.EnsureSystemdTimer(id, (RawServiceContent, RawTimerContent)));
        Assert.Throws<ArgumentException>(() => builder.EnsureSystemdTimer(id, state: LinuxResourceState.Absent));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" daily")]
    [InlineData("daily\nUnit=unexpected.service")]
    [InlineData("daily\r")]
    [InlineData("daily\0")]
    [InlineData("daily\\")]
    [InlineData("daily\u2028Unit=unexpected.service")]
    public void RejectsInvalidFields(string? field)
    {
        var builder = new PipelineBuilder("timer");
        Assert.Throws<ArgumentException>(() => builder.EnsureSystemdTimer("disk-report", field, "daily"));
        Assert.Throws<ArgumentException>(() => builder.EnsureSystemdTimer("disk-report", "/bin/true", field));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \r\n\t")]
    public void RejectsEmptyRawUnitTexts(string? text)
    {
        var builder = new PipelineBuilder("timer");
        Assert.ThrowsAny<ArgumentException>(() => builder.EnsureSystemdTimer("disk-report", (text!, RawTimerContent)));
        Assert.ThrowsAny<ArgumentException>(() => builder.EnsureSystemdTimer("disk-report", (RawServiceContent, text!)));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void RejectsInvalidRawUnitStepName(string name)
    {
        var builder = new PipelineBuilder("timer");
        Assert.Throws<ArgumentException>(() => builder.EnsureSystemdTimer("disk-report", (RawServiceContent, RawTimerContent), name));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("/bin/true", null)]
    [InlineData(null, "daily")]
    public void AbsentRejectsPresentOnlyFields(string? execStart, string? onCalendar)
    {
        var builder = new PipelineBuilder("timer");
        Assert.Throws<ArgumentException>(() =>
            builder.EnsureSystemdTimer("disk-report", execStart, onCalendar, state: LinuxResourceState.Absent));
        Assert.Empty(builder.Build().Body);
    }

    [Fact]
    public void RejectsUndefinedState()
    {
        var builder = new PipelineBuilder("timer");
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.EnsureSystemdTimer("disk-report", state: (LinuxResourceState)42));
        Assert.Empty(builder.Build().Body);
    }

    [Fact]
    public async Task BothStatesAreLinuxOnly()
    {
        var fixture = new PipelineFixture().WithTarget(new TargetHost("windows", "example.invalid", TargetOs.Windows));
        var raw = PipelineBuilder.Build("timer", builder => builder.EnsureSystemdTimer("disk-report",
            (RawServiceContent, RawTimerContent)));
        foreach (var pipeline in new[] { Present(), raw, Absent() })
        {
            var result = await fixture.PlanAsync(pipeline);
            Assert.False(result.Succeeded);
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "PLATFORM_MISSING");
        }
        Assert.Empty(fixture.Target("windows").Commands);
    }
}
