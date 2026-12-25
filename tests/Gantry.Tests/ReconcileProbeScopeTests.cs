using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Modules.Apt;
using Gantry.Modules.Dnf;
using Gantry.Modules.Linux;
using Gantry.Modules.Windows;
using Gantry.Secrets;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class ReconcileProbeScopeTests
{
    private const string Name = "Reconcile resource";
    private static readonly TargetHost Linux = new("node", "node", TargetOs.Linux);

    [Theory]
    [InlineData("apt", "/etc/motd", false)]
    [InlineData("apt", "/etc/apt/sources.list.d/example.list", true)]
    [InlineData("apt", "/etc/apt-backup/config", false)]
    [InlineData("apt-system-upgrade", "/etc/motd", false)]
    [InlineData("apt-system-upgrade", "/etc/apt/apt.conf", true)]
    [InlineData("dnf", "/etc/motd", false)]
    [InlineData("dnf", "/etc/yum.repos.d/example.repo", true)]
    [InlineData("dnf", "/etc/dnf/dnf.conf", true)]
    [InlineData("dnf", "/etc/DNF/dnf.conf", false)]
    [InlineData("linux-user", "/etc/motd", false)]
    [InlineData("linux-user", "/etc/passwd", true)]
    [InlineData("linux-user", "/etc/shadow", true)]
    [InlineData("linux-group", "/etc/motd", false)]
    [InlineData("linux-group", "/etc/group", true)]
    [InlineData("linux-group", "/etc/group.bak", false)]
    [InlineData("linux-group-member", "/etc/motd", false)]
    [InlineData("linux-group-member", "/etc/gshadow", true)]
    public async Task BuiltInScopesDeterminePlanAndInteractiveApplyPreflight(string kind, string path, bool deferred)
    {
        var pipeline = Build(kind, graph => graph.WriteFile(graph.Platform.Linux(path), "desired"u8.ToArray()));
        var probe = Assert.Single(pipeline.Body.OfType<ReconcileNode>()).Probe.Linux.Script;
        var transport = new InMemoryTargetTransport();
        var host = transport.AddHost(Linux);
        host.ThrowOnUnhandledCommand = true;
        host.Files[path] = "before"u8.ToArray();
        var probes = 0;
        host.CommandHandler = (_, command, _) =>
        {
            if (command.Script != probe)
                return ValueTask.FromResult<CommandResult?>(null);
            probes++;
            return ValueTask.FromResult<CommandResult?>(CurrentState(kind));
        };
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [Linux] });
        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));

        CheckPlan(await engine.PlanAsync(request));
        var approvals = 0;
        var apply = await engine.ApplyAsync(request with
        {
            ApproveApplyAsync = (preflight, _) =>
            {
                approvals++;
                CheckPlan(preflight);
                Assert.Equal("before"u8.ToArray(), host.Files[path]);
                return ValueTask.FromResult(true);
            }
        });

        apply.AssertSucceeded().AssertReconcile(Linux.Id, Name, kind, false);
        Assert.Equal(1, approvals);
        Assert.Equal("desired"u8.ToArray(), host.Files[path]);
        Assert.Equal(deferred ? 1 : 3, probes);

        void CheckPlan(PlanResult plan) => plan.AssertSucceeded()
            .AssertStep(Linux.Id, Name, deferred ? PlanDisposition.Deferred : PlanDisposition.NoChange)
            .AssertReconcile(Linux.Id, Name, kind, deferred ? null : false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedProbeStillDefersAfterOpaqueCommandOrReboot(bool reboot)
    {
        var pipeline = Build("apt", graph =>
        {
            if (reboot)
                graph.Reboot();
            else
                graph.ExecWrite(new ShellCommand("change arbitrary state"));
        });
        var fixture = new PipelineFixture().WithTarget(Linux);

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertStep(Linux.Id, Name, PlanDisposition.Deferred);
        Assert.Empty(fixture.Target(Linux.Id).Commands);
    }

    [Theory]
    [InlineData("/etc/motd", false)]
    [InlineData("/etc/apt/sources.list", true)]
    public async Task DeleteFileInvalidatesTheSamePathsAsWrites(string path, bool deferred)
    {
        var pipeline = Build("apt", graph => graph.DeleteFile(graph.Platform.Linux(path)));
        var probe = Assert.Single(pipeline.Body.OfType<ReconcileNode>()).Probe.Linux.Script;
        var fixture = new PipelineFixture().WithTarget(Linux, target => target.WithFile(path, "old")
            .WithCommandResponse(probe, CurrentState("apt")));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertStep(Linux.Id, Name, deferred ? PlanDisposition.Deferred : PlanDisposition.NoChange);
        fixture.Target(Linux.Id).AssertCommandInvoked(probe, deferred ? 0 : 1);
    }

    [Theory]
    [InlineData(null, PlanDisposition.Deferred)]
    [InlineData(@"\APP\config.yaml", PlanDisposition.Deferred)]
    [InlineData(@"C:\app\other.yaml", PlanDisposition.NoChange)]
    public async Task CustomScopeIsOptionalAndUsesTargetPathSemantics(string? file, PlanDisposition expected)
    {
        const string path = @"c:\app\CONFIG.yaml";
        const string probe = "read resource";
        var windows = new TargetHost("windows", "windows", TargetOs.Windows);
        var pipeline = PipelineBuilder.Build("Custom probes", graph =>
        {
            graph.WriteFile(graph.Platform.Windows(path), "desired"u8.ToArray());
            graph.Reconcile("custom", Name, new ShellCommand(probe), (_, _) => new ReconcilePlan<bool>(false, false),
                (_, _) => throw new InvalidOperationException(), probeScope: file is null ? null : new(files: [file]));
        });
        var fixture = new PipelineFixture().WithTarget(windows, target => target.WithFile(path, "old")
            .WithCommandResponse(probe, new CommandResult(0, "", "")));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertStep(windows.Id, Name, expected);
        fixture.Target(windows.Id).AssertCommandInvoked(probe, expected == PlanDisposition.Deferred ? 0 : 1);
    }

    [Theory]
    [InlineData("win-user-right")]
    [InlineData("win-scheduled-task-present")]
    [InlineData("win-scheduled-task-absent")]
    [InlineData("winget")]
    [InlineData("win-feature")]
    public async Task WindowsLiveStateModulesDoNotDeferAfterUnrelatedFileWrites(string kind)
    {
        const string path = @"C:\app\config.yaml";
        var windows = new TargetHost("windows", "windows", TargetOs.Windows);
        var pipeline = PipelineBuilder.Build("Windows scoped probes", graph =>
        {
            graph.WriteFile(graph.Platform.Windows(path), "desired"u8.ToArray());
            _ = kind switch
            {
                "win-user-right" => graph.EnsureWindowsUserRight("SeServiceLogonRight", @"NT AUTHORITY\LOCAL SERVICE", name: Name),
                "win-scheduled-task-present" => graph.EnsureScheduledTask(new WindowsScheduledTask("Cleanup")
                {
                    Executable = @"C:\Windows\System32\cmd.exe",
                    Trigger = new WindowsScheduledTaskTrigger(WindowsScheduledTaskTriggerKind.AtStartup)
                }, name: Name),
                "win-scheduled-task-absent" => graph.EnsureScheduledTask(new WindowsScheduledTask("Cleanup")
                {
                    State = WindowsResourceState.Absent
                }, name: Name),
                "winget" => graph.EnsureWinGetPackage("7zip.7zip", name: Name),
                "win-feature" => graph.EnsureWindowsFeature(new WindowsFeature("Web-Server"), name: Name),
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        });
        var probe = Assert.Single(pipeline.Body.OfType<ReconcileNode>()).Probe.Windows.Script;
        var fixture = new PipelineFixture().WithTarget(windows, target => target.WithFile(path, "old")
            .WithCommandResponse(probe, WindowsCurrentState(kind)));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertStep(windows.Id, Name, PlanDisposition.NoChange);
        fixture.Target(windows.Id).AssertCommandInvoked(probe, 1);
    }

    private static CommandResult WindowsCurrentState(string kind) => new(0, kind switch
    {
        "winget" => "gantry-winget-before\n7zip.7zip\t24.08\t\n",
        "win-feature" => "installed\n",
        _ => "converged\n"
    }, "");

    private static Pipeline Build(string kind, Action<PipelineBuilder> prior) =>
        PipelineBuilder.Build("Scoped probes", graph =>
        {
            prior(graph);
            _ = kind switch
            {
                "apt" => graph.EnsureAptPackage("curl", name: Name),
                "apt-system-upgrade" => graph.EnsureAptSystemUpgrade(updateCache: false, name: Name),
                "dnf" => graph.EnsureDnfPackage("curl", name: Name),
                "linux-user" => graph.EnsureLinuxUser("demo", LinuxResourceState.Absent, name: Name),
                "linux-group" => graph.EnsureLinuxGroup("demo", LinuxResourceState.Absent, name: Name),
                "linux-group-member" => graph.EnsureLinuxGroupMember("demo", "member", name: Name),
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        });

    private static CommandResult CurrentState(string kind) => new(0, kind switch
    {
        "apt" => "curl\tinstalled\t1.0-1\t\n",
        "apt-system-upgrade" => "gantry-apt-upgrade\n0 upgraded, 0 newly installed, 0 to remove and 0 not upgraded.\n\ngantry-apt-upgrade-end\n",
        "dnf" => "gantry-dnf-before\ninstalled\tcurl\t0:1-1\tx86_64\n",
        "linux-user" or "linux-group" => "missing\n",
        "linux-group-member" => "present\n",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    }, "");
}
