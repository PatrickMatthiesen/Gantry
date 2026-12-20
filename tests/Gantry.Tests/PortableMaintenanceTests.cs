using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Samples.Portable;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class PortableMaintenanceTests
{
    [Theory]
    [InlineData(true, "absent", "-a", "Add-LocalGroupMember")]
    [InlineData(false, "present", "-d", "Remove-LocalGroupMember")]
    public async Task GroupMembershipUsesOsNamesAndReturnsOneChangeTrigger(
        bool present, string linuxBefore, string linuxOption, string windowsCommand)
    {
        const string name = "Manage reporting group";
        var pipeline = PipelineBuilder.Build("Membership", graph => graph.Scope(new AllTargets(), scope =>
        {
            var change = scope.EnsureGroupMember(
                scope.Platform.Select("reporting", "Performance Monitor Users"),
                scope.Platform.Select("reporter", @"CONTOSO\svc_reporter"), present, name);
            scope.When(scope.Compute(change, result => result.Changed),
                changed => changed.Assert(true, name: "Membership changed"));
        }));
        var fixture = new PipelineFixture()
            .WithTarget(Linux("linux"), target => target
                .WithCommandResponse(command => command.Script.Contains($"gpasswd {linuxOption} 'reporter' -- 'reporting'"),
                    Output("changed"))
                .WithCommandResponse(command => command.Script.Contains("-v member='reporter' -v group='reporting'"),
                    Output(linuxBefore)))
            .WithTarget(Windows(), target => target
                .WithCommandResponse(command => command.Script.Contains($"{windowsCommand} -SID $group.SID -Member $sid"),
                    Output("changed"))
                .WithCommandResponse(command => command.Script.Contains("$groupName = 'Performance Monitor Users'") &&
                    command.Script.Contains(@"$principal = 'CONTOSO\svc_reporter'"), Output("drift")));

        var result = await fixture.ApplyAsync(pipeline);

        result.AssertSucceeded()
            .AssertReconcile("linux", name, "group-member", true)
            .AssertReconcile("windows", name, "group-member", true)
            .AssertStep("linux", "Membership changed", StepOutcome.Unchanged)
            .AssertStep("windows", "Membership changed", StepOutcome.Unchanged);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RebootUsesOnlyTheSelectedProbeAndItsTrigger(bool aptPending)
    {
        var fixture = new PipelineFixture()
            .WithTarget(Linux("apt", "apt"))
            .WithTarget(Linux("dnf", "dnf"), target => target.WithCommandResponse(
                command => command.Script.Contains("needs-restarting -r"), aptPending
                    ? Output("Reboot should not be necessary.")
                    : Output("Reboot is required to fully utilize these updates.", 1)))
            .WithTarget(Windows(), target => target.WithCommandResponse(
                command => command.Script.Contains(@"Component Based Servicing\RebootPending"),
                Output(aptPending ? "gantry.reboot=pending" : "gantry.reboot=clear")));
        if (aptPending)
            fixture.Target("apt").WithFile("/var/run/reboot-required", "");

        var result = await fixture.ApplyAsync(RebootPipeline());

        var aptOutcome = aptPending ? StepOutcome.Changed : StepOutcome.Unchanged;
        var dnfOutcome = aptPending ? StepOutcome.Unchanged : StepOutcome.Changed;
        result.AssertSucceeded()
            .AssertStep("apt", "Reboot", aptOutcome)
            .AssertStep("dnf", "Reboot", dnfOutcome)
            .AssertStep("windows", "Reboot", aptOutcome);
        Assert.Empty(fixture.Target("apt").Commands);
        Assert.Equal(2, fixture.Target("dnf").Commands.Count);
        Assert.Equal(2, fixture.Target("windows").Commands.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("unknown")]
    public async Task UnsupportedLinuxManagerStopsTheCohortBeforeAnyReboot(string? manager)
    {
        var fixture = new PipelineFixture()
            .WithTarget(Linux("apt", "apt"), target => target.WithFile("/var/run/reboot-required", ""))
            .WithTarget(Linux("unsupported", manager))
            .WithTarget(Windows(), target => target.WithCommandResponse(
                command => command.Script.Contains("RebootPending"), Output("gantry.reboot=pending")));

        var result = await fixture.PlanAsync(RebootPipeline());

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "ASSERTION_FAILED");
        Assert.DoesNotContain(result.Steps, step => step.Path[^1] == "Reboot");
        Assert.Empty(fixture.Target("windows").Commands);
    }

    private static Pipeline RebootPipeline() => PipelineBuilder.Build("Maintenance", graph =>
        graph.Scope(new AllTargets(), scope => scope.RebootIfRequired(), onFailure: new FailurePolicy.Continue()));

    private static TargetHost Linux(string id, string? manager = null) =>
        new(id, id, TargetOs.Linux) { PackageManager = manager };

    private static TargetHost Windows() => new("windows", "windows", TargetOs.Windows);

    private static CommandResult Output(string status, int exitCode = 0) => new(exitCode, status + "\n", "");
}
