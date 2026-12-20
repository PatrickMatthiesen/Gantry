using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Modules.Dnf;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class DnfRebootTests
{
    private const string Pending = "Reboot is required to fully utilize these updates.";
    private const string Clear = "Reboot should not be necessary.";

    [Theory]
    [InlineData(1, "Core libraries or services have been updated since boot-up:\r\n  * kernel\r\n\r\n" + Pending + "\r\n", true)]
    [InlineData(1, "Core libraries or services have been updated since boot-up:\n  * gantry-reboot-evidence\n\n" + Pending + "\nMore information: https://access.redhat.com/solutions/27943\n", true)]
    [InlineData(0, "No core libraries or services have been updated since boot-up.\n" + Clear + "\n", false)]
    public async Task ReadTriggersRebootOnlyOnConfirmedHint(int exitCode, string stdout, bool pending)
    {
        var pipeline = Build(pending);
        var probe = Assert.IsType<ReadExecNode>(pipeline.Body[0]);
        var script = probe.Command.Linux.Script;
        Assert.False(probe.Command.HasWindows);
        Assert.Contains("command -v dnf || command -v dnf4 || command -v dnf5", script);
        Assert.Contains("rpm -qf --qf", script);
        Assert.Contains("--cacheonly --disablerepo='*'", script);
        Assert.Contains("--quiet needs-restarting -r", script);
        Assert.Contains("as_reader sh -s -- \"$dnf\" <<'DNF5'", script);
        Assert.Contains("--cacheonly --quiet repo list --enabled", script);
        Assert.Contains("--cacheonly --quiet --setopt='*.skip_if_unavailable=false' needs-restarting", script);
        Assert.Contains("runuser -u nobody -- env LC_ALL=C \"$@\"", script);
        var fixture = Fixture(script, new CommandResult(exitCode, stdout, ""));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertStep("node", "Reboot", pending ? PlanDisposition.Change : PlanDisposition.NoChange);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertStep("node", "Reboot", pending ? StepOutcome.Changed : StepOutcome.Unchanged);
        Assert.All(fixture.Target("node").Commands, command => Assert.Equal(script, command.Script));
    }

    [Theory]
    [InlineData(127, "", "DNF command was not found.")]
    [InlineData(2, "", "The DNF reboot probe requires RPM-packaged DNF 4 or DNF 5 with the needs-restarting plugin.")]
    [InlineData(2, "", "The DNF 5 reboot probe requires at least one enabled repository.")]
    [InlineData(127, "", "runuser: not found")]
    [InlineData(1, "", "No such command: needs-restarting")]
    [InlineData(1, "", "Cache-only enabled but no cache for repository \"updates\"")]
    [InlineData(0, Clear, "Error loading local metadata for repository \"updates\"")]
    [InlineData(1, "", "")]
    [InlineData(0, "", "")]
    [InlineData(1, Pending, "Error reading the RPM database.")]
    [InlineData(0, Pending, "")]
    [InlineData(1, Clear, "")]
    [InlineData(1, Pending + "\n" + Clear, "")]
    [InlineData(2, Pending, "")]
    public async Task AbsentOrInconclusiveReadFailsBeforeReboot(int exitCode, string stdout, string stderr)
    {
        var pipeline = Build(false);
        var probe = Assert.IsType<ReadExecNode>(pipeline.Body[0]);
        var fixture = Fixture(probe.Command.Linux.Script, new CommandResult(exitCode, stdout, stderr));

        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
        var result = await fixture.ApplyAsync(pipeline);
        Assert.False(result.Succeeded);
        Assert.DoesNotContain(result.Steps, step => step.Path[^1] == "Reboot");
    }

    private static Pipeline Build(bool pending) => PipelineBuilder.Build("DNF reboot", graph =>
    {
        var required = graph.ReadDnfRebootRequired("Check reboot hint");
        graph.Assert(graph.Compute(required, result => result.Changed == pending && result.RebootRequired == pending));
        graph.Reboot(ifChanged: [required], name: "Reboot");
    });

    private static PipelineFixture Fixture(string script, CommandResult result) =>
        new PipelineFixture().WithTarget(new TargetHost("node", "node", TargetOs.Linux),
            target => target.WithCommandResponse(script, result));
}
