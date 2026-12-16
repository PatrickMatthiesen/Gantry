using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Modules.Windows;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class WindowsRebootTests
{
    [Theory]
    [InlineData("gantry.reboot=pending\r\n", true)]
    [InlineData("gantry.reboot=clear\n", false)]
    public async Task ProbeTriggersRebootOnlyWhenPending(string stdout, bool pending)
    {
        var pipeline = PipelineBuilder.Build("Windows reboot", graph =>
        {
            var required = graph.ReadWindowsRebootRequired("Check reboot markers");
            graph.Assert(graph.Compute(required, result => result.Changed == pending && result.RebootRequired == pending));
            graph.Reboot(ifChanged: [required], name: "Reboot");
        });
        var probe = Assert.IsType<ReadExecNode>(pipeline.Body[0]);
        Assert.Equal("Check reboot markers probe", probe.Name);
        Assert.False(probe.Command.HasLinux);
        var script = probe.Command.Windows.Script;
        Assert.Contains(@"CurrentVersion\Component Based Servicing\RebootPending", script);
        Assert.Contains(@"CurrentVersion\WindowsUpdate\Auto Update\RebootRequired", script);
        var fixture = new PipelineFixture().WithTarget(new TargetHost("node", "node", TargetOs.Windows),
            target => target.WithCommandResponse(script, new CommandResult(0, stdout, "")));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertStep("node", "Check reboot markers", PlanDisposition.NoChange)
            .AssertStep("node", "Reboot", pending ? PlanDisposition.Change : PlanDisposition.NoChange);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertStep("node", "Check reboot markers", StepOutcome.Unchanged)
            .AssertStep("node", "Reboot", pending ? StepOutcome.Changed : StepOutcome.Unchanged);
        Assert.All(fixture.Target("node").Commands, command => Assert.Equal(script, command.Script));
    }

    [Theory]
    [InlineData(1, "gantry.reboot=pending", "")]
    [InlineData(0, "gantry.reboot=clear", "access denied")]
    [InlineData(0, "", "")]
    [InlineData(0, "gantry.reboot=unknown", "")]
    [InlineData(0, "gantry.reboot=pending\ngantry.reboot=clear\n", "")]
    [InlineData(0, "gantry.reboot=clear\n\n", "")]
    public async Task ProbeRejectsFailuresAndMalformedOutput(int exitCode, string stdout, string stderr)
    {
        var pipeline = PipelineBuilder.Build("Windows reboot", graph => graph.ReadWindowsRebootRequired());
        var probe = Assert.IsType<ReadExecNode>(pipeline.Body[0]);
        var fixture = new PipelineFixture().WithTarget(new TargetHost("node", "node", TargetOs.Windows),
            target => target.WithCommandResponse(probe.Command.Windows.Script, new CommandResult(exitCode, stdout, stderr)));

        var result = await fixture.ApplyAsync(pipeline);
        Assert.False(result.Succeeded);
        Assert.Empty(result.Steps);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "STEP_FAILED");
    }

    [Fact]
    public async Task ProbeRejectsLinuxTargets()
    {
        var pipeline = PipelineBuilder.Build("Windows reboot", graph => graph.ReadWindowsRebootRequired());
        var fixture = new PipelineFixture().WithTarget(new TargetHost("node", "node", TargetOs.Linux));
        var result = await fixture.PlanAsync(pipeline);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "PLATFORM_MISSING");
        Assert.Empty(fixture.Target("node").Commands);
    }
}
