using System.Diagnostics;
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
    private static string ReloadProbe => Reconcile(Present(), "Disk report: reload units").Probe.Linux.Script;
    private static string TimerProbe => ReadExec(Absent(), "Disk report: check timer file").Command.Linux.Script;
    private static string LoadedTimerProbe => ReadExec(Absent(), "Disk report: check loaded timer").Command.Linux.Script;
    private static string FilesProbe => Reconcile(Absent(), "Disk report: remove units").Probe.Linux.Script;
    private const string EnabledProbe = "systemctl --root=/ is-enabled -- 'disk-report.timer'";
    private const string Disable = "systemctl disable -- 'disk-report.timer'";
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

    private static ReadExecNode ReadExec(Pipeline pipeline, string name) =>
        Flatten(pipeline.Body).OfType<ReadExecNode>().Single(node => node.Name == name);

    private static string UnitState(string fragment, bool reload = false, string loadState = "loaded", int status = 0) =>
        $"{status}\nLoadState={loadState}\nFragmentPath={fragment}\nNeedDaemonReload={(reload ? "yes" : "no")}\n";

    private static string MissingUnit => UnitState("", loadState: "not-found", status: 4);
    private static string LoadedUnits => UnitState(ServicePath) + UnitState(TimerPath);
    private static string MissingUnits => MissingUnit + MissingUnit;

    [Fact]
    public async Task CreatesUnitsAndEnablesTimerThenConverges()
    {
        // The in-memory transport does not load unit files on daemon-reload. Seed the service state
        // that the real manager exposes after the first reload.
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithService(Timer, ServiceState.Stopped)
            .WithCommandResponses(ReloadProbe, new CommandResult(1, "", "Unit not found"), Success(LoadedUnits))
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
            .WithCommandResponse(ReloadProbe, Success(LoadedUnits))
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
            .WithCommandResponses(TimerProbe, Success("0 0"), Success("0 0"), Success("0 0"), Success("44 44"))
            .WithCommandResponse(LoadedTimerProbe, Success(UnitState(TimerPath)))
            .WithCommandResponses(FilesProbe, Success("present"), Success(MissingUnits))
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
            .WithCommandResponse(TimerProbe, Success("44 44"))
            .WithCommandResponse(FilesProbe, Success(UnitState("/usr/lib/systemd/system/disk-report.timer") + MissingUnit)));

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
            .WithCommandResponse(TimerProbe, Success("44 0"))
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
            .WithCommandResponse(ReloadProbe, Success(LoadedUnits))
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
            .WithCommandResponse(ReloadProbe, Success(LoadedUnits))
            .WithCommandResponse(Reload, Success()));

        (await fixture.ApplyAsync(Present())).AssertSucceeded();
        fixture.Target("linux").WithCommandResponses(ReloadProbe, Success(UnitState(ServicePath, reload: true) + UnitState(TimerPath)), Success(LoadedUnits));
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
            .WithCommandResponse(TimerProbe, Success("0 0"))
            .WithCommandResponse(LoadedTimerProbe, Success(UnitState(TimerPath)))
            .WithCommandResponse(FilesProbe, Success("present"))
            .WithCommandResponse(EnabledProbe, Success("enabled"))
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
            .WithCommandResponse(TimerProbe, Success("44 0"))
            .WithCommandResponse(FilesProbe, Success("present"))
            .WithCommandResponses(Remove, new CommandResult(1, "", "reload failed"), Success()));
        var target = fixture.Target("linux");

        Assert.False((await fixture.ApplyAsync(Absent())).Succeeded);
        target.WithCommandResponse(TimerProbe, Success("44 44"))
            .WithCommandResponse(FilesProbe, Success(MissingUnit + UnitState(ServicePath, reload: true)));
        (await fixture.ApplyAsync(Absent())).AssertSucceeded().AssertChanged("linux", "Disk report: remove units");
        target.WithCommandResponse(FilesProbe, Success(MissingUnits));
        (await fixture.ApplyAsync(Absent())).AssertSucceeded()
            .AssertStep("linux", "Disk report: remove units", StepOutcome.Unchanged);
        target.AssertCommandInvoked(Remove, 2);
        target.AssertCommandInvoked("systemctl stop -- 'disk-report.timer'", 0);
        target.AssertCommandInvoked(EnabledProbe, 0);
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
            .WithCommandResponse(Reload, Success()));

        (await fixture.ApplyAsync(Present())).AssertSucceeded();
        fixture.Target("linux").WithCommandResponse(ReloadProbe,
            Success(UnitState("", loadState: "not-found", status: status) + UnitState(TimerPath)));
        (await fixture.ApplyAsync(Present())).AssertSucceeded();
        fixture.Target("linux").WithCommandResponse(ReloadProbe, Success(LoadedUnits));
        await fixture.AssertIdempotentAsync(Present());
        fixture.Target("linux").AssertCommandInvoked(Reload, 1);
        fixture.Target("linux").AssertCommandInvoked("systemctl restart -- 'disk-report.timer'", 1);
    }

    [Fact]
    public async Task ManagerFailureWhenFilesAreAbsentDoesNotSilentlyConverge()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithCommandResponse(TimerProbe, Success("44 44"))
            .WithCommandResponse(FilesProbe, Success(UnitState("", loadState: "not-found", status: 1) + MissingUnit)));

        Assert.False((await fixture.ApplyAsync(Absent())).Succeeded);
        fixture.Target("linux").AssertCommandInvoked(Remove, 0);
    }

    [Theory]
    [InlineData("disabled", 1, true)]
    [InlineData("not-found", 4, true)]
    [InlineData("static", 0, true)]
    [InlineData("not-found", 1, false)]
    [InlineData("disabled", 4, false)]
    [InlineData("bad", 1, false)]
    [InlineData("", 1, false)]
    public async Task EnablementProbeDoesNotConfuseMissingOrDisabledFilesWithErrors(string state, int exitCode, bool succeeds)
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithCommandResponse(TimerProbe, Success("0 44"))
            .WithCommandResponse(LoadedTimerProbe, Success(MissingUnit))
            .WithCommandResponse(EnabledProbe, new CommandResult(exitCode, state, ""))
            .WithCommandResponse(FilesProbe, Success("present"))
            .WithCommandResponse(Remove, Success()));

        Assert.Equal(succeeds, (await fixture.ApplyAsync(Absent())).Succeeded);
        fixture.Target("linux").AssertCommandInvoked(Remove, succeeds ? 1 : 0);
        fixture.Target("linux").AssertCommandInvoked(Disable, 0);
    }

    [Fact]
    public async Task AbsentWithLocalFileDoesNotStopCachedVendorTimer()
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithService(Timer, ServiceState.Running)
            .WithCommandResponse(TimerProbe, Success("0 44"))
            .WithCommandResponse(LoadedTimerProbe, Success(UnitState("/usr/lib/systemd/system/disk-report.timer")))
            .WithCommandResponse(EnabledProbe, new CommandResult(1, "disabled", ""))
            .WithCommandResponse(FilesProbe, Success("present"))
            .WithCommandResponse(Remove, Success()));

        (await fixture.ApplyAsync(Absent())).AssertSucceeded();
        fixture.Target("linux").AssertCommandInvoked("systemctl stop -- 'disk-report.timer'", 0);
    }

    [Theory]
    [InlineData(LinuxResourceState.Present)]
    [InlineData(LinuxResourceState.Absent)]
    public async Task ReturnedReferenceRepresentsChanges(LinuxResourceState state)
    {
        var fixture = new PipelineFixture().WithTarget(Linux, target => target
            .WithService(Timer, ServiceState.Stopped)
            .WithCommandResponse(ReloadProbe, Success(LoadedUnits))
            .WithCommandResponse(Reload, Success())
            .WithCommandResponse(TimerProbe, Success("44 0"))
            .WithCommandResponse(FilesProbe, Success("present"))
            .WithCommandResponse(Remove, Success())
            .WithCommandResponse("printf changed", Success("changed")));
        var pipeline = PipelineBuilder.Build("timer", builder =>
        {
            ValueRef<ChangeResult> changed = builder.EnsureSystemdTimer("disk-report",
                "/usr/local/bin/disk-report --summary", "daily", state, name: "Disk report");
            builder.When(builder.Compute(changed, result => result.Changed), scope =>
                scope.ExecWrite(new ShellCommand("printf changed")));
        });
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        fixture.Target("linux").WithCommandResponse(TimerProbe, Success("44 44"))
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
        var preflight = SubstitutePaths(TimerProbe);
        var removalProbe = SubstitutePaths(FilesProbe);
        var apply = SubstitutePaths(Remove);
        try
        {
            Assert.Equal(Success("44 44\n"), await RunShell(preflight));
            File.WriteAllText(timer, "local timer");
            Assert.Equal(Success("0 44\n"), await RunShell(preflight));
            File.WriteAllText(service, "local service");
            Assert.Equal(Success("0 0\n"), await RunShell(preflight));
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
