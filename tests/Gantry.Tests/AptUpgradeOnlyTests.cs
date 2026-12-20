using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Modules.Apt;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class AptUpgradeOnlyTests
{
    private const string Name = "Install or upgrade packages";

    [Theory]
    [InlineData("missing", "", "2.0", false)]
    [InlineData("installed", "1:2.0~rc1-1", "1:2.0-1", true)]
    public async Task InstallsMissingPackagesAndUpgradesToNewerCandidates(
        string status, string installed, string candidate, bool newer)
    {
        var pipeline = SinglePackage();
        var before = Rows(Row("jq", status, installed, candidate, newer));
        var after = Rows(Row("jq", "installed", candidate, candidate));
        var (node, probe) = Reconcile(pipeline);
        var apply = Apply(node, before);
        var fixture = Fixture(probe, before, before, before, after);
        var target = fixture.Target("node").WithCommandResponse(apply, Applied(before, after));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "apt", true);
        Assert.Equal(probe, Assert.Single(target.Commands).Script);
        Assert.Contains("dpkg --compare-versions \"$1\" gt \"$2\"", probe);
        Assert.DoesNotContain("apt-get", probe);
        Assert.Contains(" -o APT::Get::allow-downgrades=false -o APT::Get::force-yes=false", apply);
        Assert.Contains("--no-remove", apply);
        Assert.DoesNotContain("--allow-downgrades", apply);
        Assert.Contains("requested_selector=\"$apt_selector=$requested_version\"", apply);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged("node", Name);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("node", Name, StepOutcome.Unchanged);
        target.AssertCommandInvoked(apply, 1);
    }

    [Theory]
    [InlineData("1:1.0", "0:9.0")]
    [InlineData("1.0-2", "1.0-2")]
    [InlineData("1.0", "1.0-0")]
    [InlineData("1.0-2", "")]
    public async Task InstalledPackageWithoutANewerCandidateNeedsNoApply(string installed, string candidate)
    {
        var pipeline = SinglePackage();
        var (_, probe) = Reconcile(pipeline);
        var fixture = Fixture(probe, Rows(Row("jq", "installed", installed, candidate)));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "apt", false);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("node", Name, StepOutcome.Unchanged);
        Assert.All(fixture.Target("node").Commands, command => Assert.Equal(probe, command.Script));
    }

    [Fact]
    public async Task MultiPackageApplyRefreshesAndRechecksAllRequestsInOrder()
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptPackages(["jq", "curl", "jq", "bash"], AptPackageState.UpgradeOnly,
                updateCache: true, noInstallRecommends: true, name: Name));
        var before = Rows(
            Row("jq", "installed", "3.0", "2.0"),
            Row("curl", "missing", candidate: "2.0"),
            Row("bash", "installed", "1.0", "2.0", newer: true));
        var after = Rows(
            Row("jq", "installed", "3.0", "2.0"),
            Row("curl", "installed", "2.0", "2.0"),
            Row("bash", "installed", "3.0", "3.0"));
        var (node, probe) = Reconcile(pipeline);
        var apply = Apply(node, before);
        var fixture = Fixture(probe, before);
        fixture.Target("node").WithCommandResponse(apply, Applied(before, after));
        var refresh = apply.IndexOf("apt-get update", StringComparison.Ordinal);
        var installStart = apply.IndexOf("install_upgrades() {", StringComparison.Ordinal);
        Assert.True(refresh >= 0 && refresh < installStart);
        var install = apply[installStart..];
        var jq = install.IndexOf("read_package 'jq' 'jq'", StringComparison.Ordinal);
        var curl = install.IndexOf("read_package 'curl' 'curl'", StringComparison.Ordinal);
        var bash = install.IndexOf("read_package 'bash' 'bash'", StringComparison.Ordinal);

        Assert.True(jq >= 0 && jq < curl && curl < bash);
        Assert.Equal(jq, install.LastIndexOf("read_package 'jq' 'jq'", StringComparison.Ordinal));
        Assert.Contains("if [ \"$package_status\" != installed ] || [ \"$newer\" = true ]; then", install);
        Assert.Contains("apt-get -y --no-remove --no-install-recommends", install);
        Assert.Contains("install -- \"$@\"", install);
        Assert.Contains("compare_versions \"$before_version_0\" \"$installed_version\"", apply);

        var result = (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged("node", Name);
        Assert.Equal("APT packages requiring UpgradeOnly: curl, bash.", Assert.Single(result.Steps).Summary);
    }

    [Fact]
    public async Task CacheRefreshThatMakesCandidateOlderLeavesPackageUnchanged()
    {
        var pipeline = SinglePackage(updateCache: true);
        var before = Rows(Row("jq", "installed", "2.0", "3.0", newer: true));
        var after = Rows(Row("jq", "installed", "2.0", "1.0"));
        var (node, probe) = Reconcile(pipeline);
        var apply = Apply(node, before);
        var fixture = Fixture(probe, before);
        fixture.Target("node").WithCommandResponse(apply, Applied(before, after));

        Assert.Contains("if [ \"$#\" -gt 0 ]; then", apply);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("node", Name, StepOutcome.Unchanged);
    }

    [Fact]
    public async Task SuccessfulCommandThatLeavesANewerCandidateFailsVerification()
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptPackages(["jq", "curl"], AptPackageState.UpgradeOnly, name: Name));
        var before = Rows(Row("jq", "installed", "1.0", "1.0"), Row("curl", "missing", candidate: "2.0"));
        var after = Rows(Row("jq", "installed", "1.0", "2.0", newer: true), Row("curl", "installed", "2.0", "2.0"));
        var (node, probe) = Reconcile(pipeline);
        var fixture = Fixture(probe, before);
        fixture.Target("node").WithCommandResponse(Apply(node, before), Applied(before, after));

        var result = await fixture.ApplyAsync(pipeline);
        Assert.False(result.Succeeded);
        Assert.Equal(StepOutcome.Failed, Assert.Single(result.Steps).Outcome);
    }

    [Fact]
    public async Task ComparisonFailureCannotTriggerApply()
    {
        var pipeline = SinglePackage();
        var (_, probe) = Reconcile(pipeline);
        var fixture = Fixture(probe, new CommandResult(2, "", "APT version comparison failed for jq (exit 2)."));

        Assert.Contains("0:) newer=true", probe);
        Assert.Contains("1:) newer=false", probe);
        Assert.Contains("APT version comparison failed", probe);
        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
        Assert.False((await fixture.ApplyAsync(pipeline)).Succeeded);
        var target = fixture.Target("node");
        target.AssertCommandInvoked(probe, 2);
        Assert.Equal(2, target.Commands.Count);
    }

    private static Pipeline SinglePackage(bool updateCache = false) => PipelineBuilder.Build("APT", graph =>
        graph.EnsureAptPackage("jq", AptPackageState.UpgradeOnly, updateCache: updateCache, name: Name));

    private static (ReconcileNode Node, string Probe) Reconcile(Pipeline pipeline)
    {
        var node = Assert.Single(pipeline.Body.OfType<ReconcileNode>());
        return (node, node.Probe.Linux!.Script);
    }

    private static string Apply(ReconcileNode node, CommandResult before) =>
        node.BuildApply(node.Evaluate(before, null!).State, null!).Script;

    private static string Row(string package, string status, string version = "", string candidate = "", bool newer = false) =>
        $"{package}\t{status}\t{version}\t{candidate}\t{(newer ? "true" : "false")}";

    private static CommandResult Rows(params string[] rows) => new(0, string.Join('\n', rows) + "\n", "");

    private static CommandResult Applied(CommandResult before, CommandResult after) =>
        new(0, "gantry-apt-before\n" + before.StandardOutput + "gantry-apt-after\n" + after.StandardOutput, "");

    private static PipelineFixture Fixture(string probe, params CommandResult[] responses) =>
        new PipelineFixture().WithTarget(new TargetHost("node", "node", TargetOs.Linux),
            target => target.WithCommandResponses(probe, responses));
}
