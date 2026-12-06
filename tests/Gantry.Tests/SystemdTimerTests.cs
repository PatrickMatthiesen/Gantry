using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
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
    private const string Reload = "systemctl daemon-reload";
    private const string ReloadProbe = "systemctl show --property=NeedDaemonReload --value -- 'disk-report.service' 'disk-report.timer'";
    private const string TimerProbe = "if [ -e '/etc/systemd/system/disk-report.timer' ] || [ -L '/etc/systemd/system/disk-report.timer' ]; then printf 'present\\n'; else printf 'absent\\n'; fi";
    private const string FilesProbe = "if [ -e '/etc/systemd/system/disk-report.timer' ] || [ -L '/etc/systemd/system/disk-report.timer' ] || [ -e '/etc/systemd/system/disk-report.service' ] || [ -L '/etc/systemd/system/disk-report.service' ]; then printf 'present\\n'; else printf 'absent\\n'; fi";
    private const string EnabledProbe = "systemctl is-enabled -- 'disk-report.timer'";
    private const string Disable = "systemctl disable -- 'disk-report.timer'";
    private const string Remove = "rm -f -- '/etc/systemd/system/disk-report.timer' '/etc/systemd/system/disk-report.service' && systemctl daemon-reload";
    private static readonly TargetHost Linux = new("linux", "example.invalid", TargetOs.Linux);
    private static CommandResult Success(string output = "") => new(0, output, "");
    private static Pipeline Present(string calendar = "daily", bool persistent = true) =>
        PipelineBuilder.Build("timer", builder => builder.EnsureSystemdTimer("disk-report",
            "/usr/local/bin/disk-report --summary", calendar, persistent: persistent, name: "Disk report"));
    private static Pipeline Absent() => PipelineBuilder.Build("timer", builder =>
        builder.EnsureSystemdTimer("disk-report", state: LinuxResourceState.Absent, name: "Disk report"));

    [Fact]
    public async Task CreatesUnitsAndEnablesTimerThenConverges()
    {
        // The in-memory transport does not load unit files on daemon-reload. Seed the service state
        // that the real manager exposes after the first reload.
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithService(Timer, ServiceState.Stopped)
            .WithCommandResponses(ReloadProbe, new CommandResult(1, "", "Unit not found"), Success("no\n\nno\n"))
            .WithCommandResponse(Reload, Success()));
        var pipeline = Present();
        var target = fixture.Target("linux");

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertChanged("linux", "Disk report: write service")
            .AssertChanged("linux", "Disk report: write timer");
        target.AssertFileMissing(ServicePath);
        target.AssertFileMissing(TimerPath);
        target.AssertCommandInvoked(Reload, 0);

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
    public async Task ChangingScheduleReloadsAndRestartsOnlyTimer()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithFile(ServicePath, ServiceContent)
            .WithFile(TimerPath, TimerContent)
            .WithService(Timer, ServiceState.Running)
            .WithCommandResponse(ReloadProbe, Success("no\n\nno\n"))
            .WithCommandResponse(Reload, Success()));

        // Seed the timer's enabled setting through the present resource.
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
        // FilesProbe and TimerProbe model filesystem state after the scripted removal command.
        // The fixture does not execute shell commands or mutate files for custom command responses.
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithService(Timer, ServiceState.Running)
            .WithService("disk-report.service", ServiceState.Running)
            .WithCommandResponses(TimerProbe, Success("present"), Success("present"), Success("present"), Success("absent"))
            .WithCommandResponses(FilesProbe, Success("present"), Success("absent"))
            .WithCommandResponse(EnabledProbe, Success("enabled"))
            .WithCommandResponse(Disable, Success())
            .WithCommandResponse(Remove, Success()));
        var target = fixture.Target("linux");

        (await fixture.PlanAsync(Absent())).AssertSucceeded()
            .AssertChanged("linux", "Disk report: stop timer");
        target.AssertCommandInvoked(Remove, 0);
        await fixture.AssertIdempotentAsync(Absent());

        target.AssertService(Timer, ServiceState.Stopped);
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
            .WithCommandResponse(TimerProbe, Success("absent"))
            .WithCommandResponse(FilesProbe, Success("absent")));

        await fixture.AssertIdempotentAsync(Absent());
        var target = fixture.Target("linux");
        target.AssertService(Timer, ServiceState.Running);
        target.AssertCommandInvoked(EnabledProbe, 0);
        target.AssertCommandInvoked(Remove, 0);
    }

    [Fact]
    public async Task RemovesPartialInstallationEvenWhenTimerIsMissing()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithCommandResponse(TimerProbe, Success("absent"))
            .WithCommandResponse(FilesProbe, Success("present"))
            .WithCommandResponse(Remove, Success()));

        (await fixture.ApplyAsync(Absent())).AssertSucceeded()
            .AssertChanged("linux", "Disk report: remove units");
        fixture.Target("linux").AssertCommandInvoked(Remove, 1);
        fixture.Target("linux").AssertCommandInvoked(EnabledProbe, 0);
    }

    [Fact]
    public async Task RemovalProbeFailureDoesNotRemoveFiles()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithCommandResponse(TimerProbe, new CommandResult(2, "", "probe failed")));
        Assert.False((await fixture.ApplyAsync(Absent())).Succeeded);
        fixture.Target("linux").AssertCommandInvoked(Remove, 0);
    }

    [Fact]
    public async Task ReloadFailurePreventsServiceAction()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithService(Timer, ServiceState.Stopped)
            .WithCommandResponse(ReloadProbe, Success("no\nno\n"))
            .WithCommandResponse(Reload, new CommandResult(1, "", "reload failed")));

        var result = await fixture.ApplyAsync(Present());
        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "RECONCILE_APPLY_FAILED");
        fixture.Target("linux").AssertCommandInvoked("systemctl start -- 'disk-report.timer'", 0);
    }

    [Fact]
    public async Task StaleManagerStateTriggersReloadWithoutFileChanges()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithFile(ServicePath, ServiceContent)
            .WithFile(TimerPath, TimerContent)
            .WithService(Timer, ServiceState.Running)
            .WithCommandResponse(ReloadProbe, Success("no\nno\n"))
            .WithCommandResponse(Reload, Success()));

        (await fixture.ApplyAsync(Present())).AssertSucceeded();
        fixture.Target("linux").WithCommandResponses(ReloadProbe, Success("yes\nno\n"), Success("no\nno\n"));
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
            .WithCommandResponse(TimerProbe, Success("present"))
            .WithCommandResponse(FilesProbe, Success("present"))
            .WithCommandResponse(EnabledProbe, Success("enabled"))
            .WithCommandResponse(Disable, new CommandResult(1, "", "disable failed")));

        var result = await fixture.ApplyAsync(Absent());
        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "RECONCILE_APPLY_FAILED");
        fixture.Target("linux").AssertCommandInvoked(Remove, 0);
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
        foreach (var pipeline in new[] { Present(), Absent() })
        {
            var result = await fixture.PlanAsync(pipeline);
            Assert.False(result.Succeeded);
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "PLATFORM_MISSING");
        }
        Assert.Empty(fixture.Target("windows").Commands);
    }
}
