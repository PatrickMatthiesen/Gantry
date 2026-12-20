using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Modules.Linux;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class LinuxGroupMembershipTests
{
    private const string Name = "Manage group membership";

    [Theory]
    [InlineData(LinuxResourceState.Present, "absent", "present", "-a")]
    [InlineData(LinuxResourceState.Absent, "present", "absent", "-d")]
    public async Task MutatesOneMembershipAndSecondApplyIsUnchanged(
        LinuxResourceState state, string before, string after, string option)
    {
        var pipeline = Build(state);
        var node = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body));
        var probe = node.Probe.Linux.Script;
        var apply = ApplyScript(node, before);
        Assert.False(node.Probe.HasWindows);
        Assert.Empty(node.Dependencies);
        Assert.Contains("/etc/passwd /etc/group", probe);
        Assert.DoesNotContain("gpasswd", probe);
        Assert.Contains($"gpasswd {option} 'app' -- 'logs' >", apply);
        Assert.True(apply.IndexOf("current=$(membership)", StringComparison.Ordinal) <
            apply.IndexOf("gpasswd", StringComparison.Ordinal));
        Assert.True(apply.IndexOf("verified=$(membership)", StringComparison.Ordinal) >
            apply.IndexOf("gpasswd", StringComparison.Ordinal));
        var fixture = Fixture(node, Status(before), Status(before), Status(before), Status(after));
        var target = fixture.Target("node").WithCommandResponse(apply, Status("changed"));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "linux-group-member", true);
        Assert.Equal(probe, Assert.Single(target.Commands).Script);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged("node", Name);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("node", Name, StepOutcome.Unchanged);
        target.AssertCommandInvoked(apply, 1);
    }

    [Fact]
    public async Task PrimaryGroupSatisfiesPresentAndCannotBeRemoved()
    {
        var present = Build(LinuxResourceState.Present);
        var absent = Build(LinuxResourceState.Absent);
        var presentNode = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(present.Body));
        var absentNode = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(absent.Body));
        var fixture = Fixture(presentNode, Status("primary"));
        Assert.Equal(presentNode.Probe.Linux.Script, absentNode.Probe.Linux.Script);

        (await fixture.ApplyAsync(present)).AssertSucceeded().AssertStep("node", Name, StepOutcome.Unchanged);
        Assert.False((await fixture.PlanAsync(absent)).Succeeded);
        Assert.False((await fixture.ApplyAsync(absent)).Succeeded);
        Assert.All(fixture.Target("node").Commands, command => Assert.Equal(presentNode.Probe.Linux.Script, command.Script));
    }

    [Theory]
    [InlineData(0, "missing", "")]
    [InlineData(1, "", "Expected one valid local user and one valid local group record.")]
    public async Task InconclusiveProbeFailsBeforeMutation(int exitCode, string stdout, string stderr)
    {
        var pipeline = Build(LinuxResourceState.Present);
        var node = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body));
        var fixture = Fixture(node, new CommandResult(exitCode, stdout, stderr));
        Assert.False((await fixture.ApplyAsync(pipeline)).Succeeded);
        Assert.Equal(node.Probe.Linux.Script, Assert.Single(fixture.Target("node").Commands).Script);
    }

    [Theory]
    [InlineData(1, "", false)]
    [InlineData(0, "invalid response", false)]
    [InlineData(0, "unchanged", true)]
    public async Task ApplyRequiresVerificationAndCanReportConvergenceBeforeMutation(
        int exitCode, string stdout, bool succeeded)
    {
        var pipeline = Build(LinuxResourceState.Present);
        var node = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body));
        var fixture = Fixture(node, Status("absent"));
        fixture.Target("node").WithCommandResponse(ApplyScript(node, "absent"), new CommandResult(exitCode, stdout, ""));

        var result = await fixture.ApplyAsync(pipeline);
        Assert.Equal(succeeded, result.Succeeded);
        if (succeeded)
            result.AssertStep("node", Name, StepOutcome.Unchanged);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-root")]
    [InlineData("1000")]
    [InlineData("some group")]
    [InlineData("one,two")]
    [InlineData("app\nroot")]
    [InlineData("app';exit")]
    [InlineData(@"DOMAIN\app")]
    public void RejectsNonliteralAccountNames(string value)
    {
        var builder = new PipelineBuilder("Membership");
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxGroupMember(value, "app"));
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxGroupMember("logs", value));
        Assert.Empty(builder.Build().Body);
    }

    private static Pipeline Build(LinuxResourceState state) =>
        PipelineBuilder.Build("Membership", graph => graph.EnsureLinuxGroupMember("logs", "app", state, Name));

    private static PipelineFixture Fixture(ReconcileNode node, params CommandResult[] responses) =>
        new PipelineFixture().WithTarget(new TargetHost("node", "node", TargetOs.Linux),
            target => target.WithCommandResponses(node.Probe.Linux.Script, responses));

    private static CommandResult Status(string status) => new(0, status + "\n", "");

    private static string ApplyScript(ReconcileNode node, string before)
    {
        var plan = node.Evaluate(Status(before), null!);
        Assert.True(plan.Changed);
        return node.BuildApply(plan.State, null!).Script;
    }
}
