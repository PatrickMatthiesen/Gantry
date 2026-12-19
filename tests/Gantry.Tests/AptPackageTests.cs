using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Modules.Apt;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class AptPackageTests
{
    private const string Name = "Ensure packages";
    private const string SuccessStamp = "/var/lib/apt/gantry-update-success-stamp";
    private const string InstallOptions = " -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold";
    private const string Cache = "apt-cache -o Dir::Cache::pkgcache= -o Dir::Cache::srcpkgcache=";

    [Theory]
    [InlineData("installed", "1.0-1", false)]
    [InlineData("missing", "", true)]
    [InlineData("unpacked", "1.0-1", true)]
    public async Task PresentInstallsMissingOrUnconfiguredPackages(string status, string version, bool changed)
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptPackage("curl", name: Name));
        var probe = Probe(pipeline);
        var before = Rows(Row("curl", status, version));
        var after = Rows(Row("curl", "installed", "1.0-1"));
        var fixture = Fixture(pipeline, before);
        var apply = Apply(pipeline, before);
        if (changed)
        {
            Assert.Contains(InstallLine("'curl':\"$architecture\""), apply);
            Assert.Contains(Cache + " show --no-all-versions -- 'curl':\"$architecture\"", apply);
        }
        fixture.Target("node").WithCommandResponse(apply, Applied(before, after));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "apt", changed);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "apt", changed);

        fixture.Target("node").AssertCommandInvoked(probe, 3);
        fixture.Target("node").AssertCommandInvoked(apply, changed ? 1 : 0);
        Assert.Contains("architecture=$(dpkg --print-architecture)", probe);
        Assert.Contains("selector=\"$package:$architecture\"", probe);
        Assert.Contains("selector=\"$package:all\"", probe);
        Assert.Contains("dpkg-query -W -f='${db:Status-Status}\\t${Version}\\n' -- \"$selector\"", probe);
        Assert.Contains("dpkg-query: no packages found matching $selector", probe);
        Assert.DoesNotContain("apt-cache", probe);
    }

    [Fact]
    public async Task PlanIsReadOnlyAndApplyReprobesPartialDriftThenConverges()
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptPackages(["curl", "jq", "curl"], updateCache: true,
                noInstallRecommends: true, name: Name));
        var probe = Probe(pipeline);
        var first = Rows(Row("curl", "missing"), Row("jq", "installed", "1.6-2.1"));
        var fresh = Rows(Row("curl", "installed", "7.88.1-10"), Row("jq", "missing"));
        var converged = Rows(Row("curl", "installed", "7.88.1-10"), Row("jq", "installed", "1.6-2.1"));
        var apply = Apply(pipeline, fresh);
        Assert.Contains(InstallLine("'jq':\"$architecture\"", " --no-install-recommends"), apply);
        Assert.Contains("apt-get update -o APT::Update::Error-Mode=any >&2 || exit \"$?\"\n", apply);
        Assert.True(apply.IndexOf("apt-get update", StringComparison.Ordinal) <
            apply.IndexOf(" show --no-all-versions", StringComparison.Ordinal));
        var fixture = Fixture(pipeline, first, first, fresh, converged);
        var target = fixture.Target("node").WithCommandResponse(apply, Applied(fresh, converged));

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertReconcile("node", Name, "apt", true);
        Assert.Equal("APT packages requiring Present: curl.", Assert.Single(plan.Steps).Summary);
        Assert.Equal(probe, Assert.Single(target.Commands).Script);
        Assert.DoesNotContain("apt-get", probe);

        var result = await fixture.ApplyAsync(pipeline);
        result.AssertSucceeded().AssertChanged("node", Name).AssertReconcile("node", Name, "apt", true);
        Assert.Equal("APT packages requiring Present: jq.", Assert.Single(result.Steps).Summary);
        Assert.Equal(new[] { probe, probe, probe, apply }, target.Commands.Select(command => command.Script));
        Assert.False(target.Commands[^1].PreserveShellState);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertReconcile("node", Name, "apt", false)
            .AssertStep("node", Name, StepOutcome.Unchanged);
        target.AssertCommandInvoked(probe, 5);
        target.AssertCommandInvoked(apply, 1);
        Assert.Equal(6, target.Commands.Count);
    }

    [Theory]
    [InlineData("single", "16401", false)]
    [InlineData("single", "16400", false)]
    [InlineData("single", "16399", true)]
    [InlineData("single", "", true)]
    [InlineData("single", "20001", true)]
    [InlineData("list", "20000", false)]
    [InlineData("list", "16399", true)]
    [InlineData("versions", "20000", false)]
    [InlineData("versions", "16399", true)]
    public async Task CacheLifetimeControlsRefreshForChangedPackages(string overload, string timestamp, bool refresh)
    {
        var lifetime = TimeSpan.FromSeconds(3600);
        var pipeline = PipelineBuilder.Build("APT", graph => _ = overload switch
        {
            "single" => graph.EnsureAptPackage("curl", updateCache: true, name: Name, cacheValidTime: lifetime),
            "list" => graph.EnsureAptPackages(["curl"], updateCache: true, name: Name, cacheValidTime: lifetime),
            "versions" => graph.EnsureAptPackages(new Dictionary<string, string> { ["curl"] = "1.0" },
                updateCache: true, name: Name, cacheValidTime: lifetime),
            _ => throw new ArgumentOutOfRangeException(nameof(overload))
        });
        var missing = Rows(Row("curl", "missing"));
        var response = missing with { StandardOutput = $"gantry-apt-cache\t20000\t{timestamp}\n" + missing.StandardOutput };
        var probe = Probe(pipeline);
        var apply = Apply(pipeline, response);
        var fixture = Fixture(pipeline, response);
        var target = fixture.Target("node").WithCommandResponse(apply, Applied(missing, Rows(Row("curl", "installed", "1.0"))));

        Assert.Contains("date +%s", probe);
        Assert.Contains("/var/lib/apt/lists/*_Packages", probe);
        var guard = probe.IndexOf("[ -f \"$apt_index\" ] || continue", StringComparison.Ordinal);
        Assert.True(guard >= 0 && guard < probe.IndexOf("stat -Lc %Y", StringComparison.Ordinal));
        Assert.Contains($"for apt_stamp in {SuccessStamp} /var/lib/apt/periodic/update-success-stamp", probe);
        Assert.Contains("[ \"$apt_stamp_mtime\" -gt \"$apt_cache_mtime\" ]", probe);
        Assert.Contains("if [ -z \"$apt_cache_mtime\" ]; then\n        apt_cache_mtime=$(stat -Lc %Y -- /var/lib/apt/lists", probe);
        Assert.DoesNotContain("apt-get update", probe);
        Assert.DoesNotContain("touch ", probe);
        Assert.DoesNotContain('\r', probe);
        Assert.DoesNotContain('\r', apply);
        Assert.Equal(refresh, apply.Contains($"touch -- {SuccessStamp}", StringComparison.Ordinal));
        Assert.Equal(refresh, apply.Contains("apt-get update", StringComparison.Ordinal));
        if (refresh)
            Assert.True(apply.IndexOf("apt-get update", StringComparison.Ordinal) <
                apply.IndexOf("apt-get -y", StringComparison.Ordinal));

        var plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "apt", true);
        Assert.Equal(refresh, Assert.Single(plan.Steps).Summary!.StartsWith("Refresh APT indexes.", StringComparison.Ordinal));
        Assert.Equal(probe, Assert.Single(target.Commands).Script);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "apt", true);
        target.AssertCommandInvoked(apply, 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuccessfulCacheRefreshIsReusedWhileFailedRefreshIsRetried(bool updateSucceeded)
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptPackage("curl", updateCache: true, name: Name, cacheValidTime: TimeSpan.FromHours(1)));
        var missing = Rows(Row("curl", "missing"));
        var stale = Rows("gantry-apt-cache\t20000\t10000", Row("curl", "missing"));
        var fresh = Rows("gantry-apt-cache\t20000\t20000", Row("curl", "missing"));
        var refresh = Apply(pipeline, stale);
        var reuse = Apply(pipeline, fresh);
        var installed = Applied(missing, Rows(Row("curl", "installed", "1.0")));
        var fixture = Fixture(pipeline, stale, stale, updateSucceeded ? fresh : stale);
        var target = fixture.Target("node")
            .WithCommandResponse(refresh, updateSucceeded ? installed : new CommandResult(100, "", "APT update failed"))
            .WithCommandResponse(reuse, installed);

        Assert.Contains($"apt-get update -o APT::Update::Error-Mode=any >&2 || exit \"$?\"\ntouch -- {SuccessStamp} || exit \"$?\"\n", refresh);
        Assert.DoesNotContain("apt-get update", reuse);
        Assert.DoesNotContain(SuccessStamp, reuse);

        Assert.Equal(updateSucceeded, (await fixture.ApplyAsync(pipeline)).Succeeded);
        Assert.Equal(updateSucceeded, (await fixture.ApplyAsync(pipeline)).Succeeded);
        target.AssertCommandInvoked(refresh, updateSucceeded ? 1 : 2);
        target.AssertCommandInvoked(reuse, updateSucceeded ? 1 : 0);
    }

    [Fact]
    public async Task StaleCacheAloneDoesNotChangePackages()
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptPackage("curl", updateCache: true, name: Name, cacheValidTime: TimeSpan.FromHours(1)));
        var probe = Probe(pipeline);
        var result = Rows("gantry-apt-cache\t20000\t10000", Row("curl", "installed", "1.0"));
        var fixture = Fixture(pipeline, result);

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "apt", false);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "apt", false);
        Assert.All(fixture.Target("node").Commands, command => Assert.Equal(probe, command.Script));
    }

    [Theory]
    [InlineData(false, 3600, false)]
    [InlineData(true, 0, true)]
    [InlineData(true, null, true)]
    public void DisabledRefreshAndDefaultLifetimeSkipCacheAgeProbe(bool updateCache, int? seconds, bool refresh)
    {
        var pipeline = PipelineBuilder.Build("APT", graph => graph.EnsureAptPackage("curl",
            updateCache: updateCache, cacheValidTime: seconds is int value ? TimeSpan.FromSeconds(value) : null));

        Assert.DoesNotContain("gantry-apt-cache", Probe(pipeline));
        var apply = Apply(pipeline, Rows(Row("curl", "missing")));
        Assert.Equal(refresh, apply.Contains("apt-get update", StringComparison.Ordinal));
        Assert.DoesNotContain(SuccessStamp, apply);
    }

    [Fact]
    public void AllPackageOverloadsRejectNegativeCacheLifetime()
    {
        var builder = new PipelineBuilder("APT");
        var invalid = TimeSpan.FromTicks(-1);
        Assert.Equal("cacheValidTime", Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.EnsureAptPackage("curl", cacheValidTime: invalid)).ParamName);
        Assert.Equal("cacheValidTime", Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.EnsureAptPackages(["curl"], cacheValidTime: invalid)).ParamName);
        Assert.Equal("cacheValidTime", Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.EnsureAptPackages(new Dictionary<string, string> { ["curl"] = "1.0" }, cacheValidTime: invalid)).ParamName);
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("1.6-2", "1.6-3", true)]
    [InlineData("1.6-3", "1.6-3", false)]
    [InlineData("1.6-4", "1.6-3", true)]
    public async Task LatestComparesInstalledVersionWithCachedCandidate(string installed, string candidate, bool changed)
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptPackage("jq", AptPackageState.Latest, updateCache: true, name: Name));
        var probe = Probe(pipeline);
        var before = Rows(Row("jq", "installed", installed, candidate));
        var after = Rows(Row("jq", "installed", candidate, candidate));
        var apply = Apply(pipeline, before);
        var fixture = Fixture(pipeline, before);
        if (changed)
            Assert.Contains(InstallLine("'jq':\"$architecture\"", " --allow-downgrades"), apply);
        fixture.Target("node").WithCommandResponse(apply, Applied(before, after));

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertReconcile("node", Name, "apt", changed);

        Assert.Contains(Cache + " policy -- 'jq':\"$architecture\"", probe);
        Assert.DoesNotContain("apt-get", probe);
        fixture.Target("node").AssertCommandInvoked(probe, 2);
        fixture.Target("node").AssertCommandInvoked(apply, changed ? 1 : 0);
    }

    [Theory]
    [InlineData("installed", "1.6-2", false, false, true)]
    [InlineData("config-files", "1.6-2", false, false, false)]
    [InlineData("config-files", "1.6-2", true, true, true)]
    [InlineData("config-files", "", true, false, true)]
    [InlineData("missing", "", true, true, false)]
    [InlineData("not-installed", "", true, false, false)]
    public async Task AbsentRemovesInstalledPackagesAndPurgesResidualConfiguration(
        string status, string version, bool purge, bool autoremove, bool changed)
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptPackage("jq", AptPackageState.Absent, purge: purge, autoremove: autoremove, name: Name));
        var before = Rows(Row("jq", status, version));
        var after = Rows(Row("jq", "missing"));
        var apply = Apply(pipeline, before);
        if (changed)
            Assert.Contains("apt-get -y" + (purge ? " --purge" : "") +
                (autoremove ? " --autoremove" : "") + " remove -- 'jq':\"$architecture\"", apply);
        Assert.DoesNotContain(" show --no-all-versions", apply);
        var fixture = Fixture(pipeline, before);
        fixture.Target("node").WithCommandResponse(apply, Applied(before, after));

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "apt", changed);
        fixture.Target("node").AssertCommandInvoked(apply, changed ? 1 : 0);
        Assert.Equal(changed ? 3 : 2, fixture.Target("node").Commands.Count);
    }

    [Theory]
    [InlineData("1:2.1-3", true)]
    [InlineData("1:2.0~rc1-2+deb12u1", false)]
    public async Task PresentRequestsExactVersionIncludingDowngrades(string installed, bool changed)
    {
        const string version = "1:2.0~rc1-2+deb12u1";
        var pipeline = PipelineBuilder.Build("APT", graph => graph.EnsureAptPackage("vendor-agent", version: version, name: Name));
        var before = Rows(Row("vendor-agent", "installed", installed));
        var after = Rows(Row("vendor-agent", "installed", version));
        var apply = Apply(pipeline, before);
        if (changed)
            Assert.Contains(InstallLine($"'vendor-agent':\"$architecture\"='{version}'", " --allow-downgrades"), apply);
        var fixture = Fixture(pipeline, before);
        fixture.Target("node").WithCommandResponse(apply, Applied(before, after));

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "apt", changed);
        fixture.Target("node").AssertCommandInvoked(apply, changed ? 1 : 0);
    }

    [Fact]
    public async Task ExactVersionsKeepAllPinsInOneTransactionAndRemainIdempotent()
    {
        var pipeline = PipelineBuilder.Build("APT", graph => graph.EnsureAptPackages(new Dictionary<string, string>
        {
            ["curl"] = "7.88.1-10",
            ["jq"] = "1.6-2.1",
            ["vendor-agent"] = "2.0"
        }, name: Name));
        var drift = Rows(Row("curl", "installed", "7.88.1-10"), Row("jq", "missing"), Row("vendor-agent", "installed", "3.0"));
        var current = Rows(Row("curl", "installed", "7.88.1-10"), Row("jq", "installed", "1.6-2.1"), Row("vendor-agent", "installed", "2.0"));
        var apply = Apply(pipeline, drift);
        Assert.Contains(InstallLine("'curl':\"$architecture\"='7.88.1-10' 'jq':\"$architecture\"='1.6-2.1' 'vendor-agent':\"$architecture\"='2.0'",
            " --allow-downgrades"), apply);
        var fixture = Fixture(pipeline, drift, drift, current);
        fixture.Target("node").WithCommandResponse(apply, Applied(drift, current));

        (await fixture.AssertIdempotentAsync(pipeline)).AssertReconcile("node", Name, "apt", false);
        fixture.Target("node").AssertCommandInvoked(apply, 1);
    }

    [Fact]
    public async Task SelectorSyntaxRemainsLiteralForSpecialPackageNames()
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptPackages(["libstdc++6", "python3.11", "vendor-"], AptPackageState.Latest, name: Name));
        var probe = Probe(pipeline);
        Assert.Contains("package='libstdc++6'", probe);
        Assert.Contains("package='python3.11'", probe);
        Assert.Contains("package='vendor-'", probe);
        Assert.Contains("policy -- '^libstdc[+][+]6$':\"$architecture\"", probe);
        Assert.Contains("policy -- '^python3[.]11$':\"$architecture\"", probe);
        Assert.Contains("policy -- '^vendor-$':\"$architecture\"", probe);
        var before = Rows(Row("libstdc++6", "missing", candidate: "12.2.0-14"),
            Row("python3.11", "missing", candidate: "3.11.2-6"), Row("vendor-", "missing", candidate: "1.0"));
        var after = Rows(Row("libstdc++6", "installed", "12.2.0-14", "12.2.0-14"),
            Row("python3.11", "installed", "3.11.2-6", "3.11.2-6"), Row("vendor-", "installed", "1.0", "1.0"));
        var fixture = Fixture(pipeline, before);
        var apply = Apply(pipeline, before);
        Assert.Contains(InstallLine("'^libstdc[+][+]6$':\"$architecture\" '^python3[.]11$':\"$architecture\" '^vendor-$':\"$architecture\"",
            " --allow-downgrades"), apply);
        fixture.Target("node").WithCommandResponse(apply, Applied(before, after));

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "apt", true);
        fixture.Target("node").AssertCommandInvoked(apply, 1);
    }

    [Theory]
    [InlineData(2, "", "dpkg-query: error: parsing file '/var/lib/dpkg/status'")]
    [InlineData(0, "jq\tmissing\t\t\n", "W: Unable to read /etc/apt/sources.list.d/")]
    [InlineData(0, "jq\tinstalled\t1.6-2\t1.6-2\nextra\tmissing\t\t\n", "")]
    [InlineData(0, "jq\tinstalled\t1.6-2\n", "")]
    [InlineData(0, "curl\tmissing\t\t\n", "")]
    [InlineData(0, "jq\tunknown\t\t\n", "")]
    [InlineData(0, "jq\tinstalled\t1.6-2\t\n", "")]
    public async Task InvalidLatestProbeCannotTriggerInstallation(int code, string output, string error)
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptPackage("jq", AptPackageState.Latest, name: Name));
        var fixture = Fixture(pipeline, new CommandResult(code, output, error));
        var target = fixture.Target("node");

        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
        var result = await fixture.ApplyAsync(pipeline);
        Assert.False(result.Succeeded);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code == "UNHANDLED_COMMAND");
        target.AssertCommandInvoked(Probe(pipeline), 2);
        Assert.Equal(2, target.Commands.Count);
    }

    [Fact]
    public async Task FailedInstallReportsFailure()
    {
        var pipeline = PipelineBuilder.Build("APT", graph => graph.EnsureAptPackage("jq", name: Name));
        var before = Rows(Row("jq", "missing"));
        var fixture = Fixture(pipeline, before);
        var apply = Apply(pipeline, before);
        fixture.Target("node").WithCommandResponse(apply, new CommandResult(100, "", "E: Unable to locate package jq"));

        var result = await fixture.ApplyAsync(pipeline);

        Assert.False(result.Succeeded);
        Assert.Equal(StepOutcome.Failed, Assert.Single(result.Steps).Outcome);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "RECONCILE_APPLY_FAILED");
        fixture.Target("node").AssertCommandInvoked(apply, 1);
    }

    [Fact]
    public async Task MissingConcreteMetadataFailsApplyWithoutReportingChange()
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptPackage("mail-transport-agent", updateCache: true, name: Name));
        var before = Rows(Row("mail-transport-agent", "missing"));
        var fixture = Fixture(pipeline, before);
        var apply = Apply(pipeline, before);
        Assert.Contains(Cache + " show --no-all-versions -- 'mail-transport-agent':\"$architecture\"", apply);
        Assert.Contains("p == name && (a == arch || a == \"all\")", apply);
        Assert.True(apply.IndexOf("APT has no concrete package metadata", StringComparison.Ordinal) <
            apply.IndexOf("apt-get -y", StringComparison.Ordinal));
        fixture.Target("node").WithCommandResponse(apply,
            new CommandResult(1, "", "APT has no concrete package metadata for mail-transport-agent."));

        var result = await fixture.ApplyAsync(pipeline);
        Assert.False(result.Succeeded);
        Assert.Equal(StepOutcome.Failed, Assert.Single(result.Steps).Outcome);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "RECONCILE_APPLY_FAILED");
    }

    [Fact]
    public async Task CacheRefreshCanEliminateDriftWithoutRestartingService()
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
        {
            var package = graph.EnsureAptPackage("vendor-agent", AptPackageState.Latest, updateCache: true, name: Name);
            graph.ServiceEnsure(graph.Platform.Linux(new SystemdServiceSpec("vendor-agent")),
                restartOnChange: [package], name: "Restart agent");
        });
        var before = Rows(Row("vendor-agent", "installed", "1.0", "2.0"));
        var after = Rows(Row("vendor-agent", "installed", "1.0", "1.0"));
        var fixture = Fixture(pipeline, before);
        var apply = Apply(pipeline, before);
        fixture.Target("node").WithCommandResponse(apply, Applied(before, after))
            .WithService("vendor-agent", ServiceState.Running);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertStep("node", Name, StepOutcome.Unchanged)
            .AssertStep("node", "Restart agent", StepOutcome.Unchanged);
    }

    [Theory]
    [InlineData("jq\tmissing\t\t\n", "jq\tmissing\t\t\n")]
    [InlineData("jq\tmissing\t\t\n", "jq\tunpacked\t1.0\t\n")]
    [InlineData("jq\tmissing\t\t\n", "jq\tinstalled\t1.0\t\nnoise\n")]
    public async Task SuccessfulExitWithNonconvergedOrMalformedSnapshotsFailsApply(string before, string after)
    {
        var pipeline = PipelineBuilder.Build("APT", graph => graph.EnsureAptPackage("jq", name: Name));
        var probe = new CommandResult(0, before, "");
        var fixture = Fixture(pipeline, probe);
        fixture.Target("node").WithCommandResponse(Apply(pipeline, probe),
            Applied(probe, new CommandResult(0, after, "")));

        var result = await fixture.ApplyAsync(pipeline);
        Assert.False(result.Succeeded);
        Assert.Equal(StepOutcome.Failed, Assert.Single(result.Steps).Outcome);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code == "UNHANDLED_COMMAND");
    }

    [Fact]
    public async Task AllExactPinsAreVerifiedAfterApplyIncludingSatisfiedPins()
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptPackages(new Dictionary<string, string> { ["curl"] = "1.0", ["jq"] = "2.0" }, name: Name));
        var before = Rows(Row("curl", "installed", "1.0"), Row("jq", "missing"));
        var after = Rows(Row("curl", "installed", "2.0"), Row("jq", "installed", "2.0"));
        var fixture = Fixture(pipeline, before);
        fixture.Target("node").WithCommandResponse(Apply(pipeline, before), Applied(before, after));

        var result = await fixture.ApplyAsync(pipeline);
        Assert.False(result.Succeeded);
        Assert.Equal(StepOutcome.Failed, Assert.Single(result.Steps).Outcome);
    }

    [Fact]
    public async Task LatestVerifiesAllRequestedPackagesAgainstPostRefreshCandidates()
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptPackages(["curl", "jq"], AptPackageState.Latest, updateCache: true, name: Name));
        var before = Rows(Row("curl", "installed", "1.0", "1.0"), Row("jq", "missing", candidate: "2.0"));
        var after = Rows(Row("curl", "installed", "1.0", "2.0"), Row("jq", "installed", "2.0", "2.0"));
        var fixture = Fixture(pipeline, before);
        var apply = Apply(pipeline, before);
        Assert.Contains(InstallLine("'curl':\"$architecture\" 'jq':\"$architecture\"", " --allow-downgrades"), apply);
        fixture.Target("node").WithCommandResponse(apply, Applied(before, after));

        var result = await fixture.ApplyAsync(pipeline);
        Assert.False(result.Succeeded);
        Assert.Equal(StepOutcome.Failed, Assert.Single(result.Steps).Outcome);
    }

    [Fact]
    public async Task PackagesAreLinuxOnly()
    {
        var pipeline = PipelineBuilder.Build("APT", graph => graph.EnsureAptPackage("jq", name: Name));
        var fixture = Fixture(pipeline, Rows(Row("jq", "installed", "1.6-2")))
            .WithTarget(new TargetHost("windows", "windows", TargetOs.Windows));

        var plan = await fixture.PlanAsync(pipeline);
        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Code == "PLATFORM_MISSING");
        Assert.Empty(fixture.Target("windows").Commands);

        (await fixture.WithTargetFilter("node").PlanAsync(pipeline)).AssertSucceeded()
            .AssertReconcile("node", Name, "apt", false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PackageChangeCanTriggerServiceRestartAndConditionalReboot(bool changed)
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
        {
            var package = graph.EnsureAptPackage("vendor-agent", name: Name);
            graph.ServiceEnsure(graph.Platform.Linux(new SystemdServiceSpec("vendor-agent")),
                restartOnChange: [package], name: "Restart agent");
            graph.Reboot(ifChanged: [package], name: "Reboot");
        });
        var after = Rows(Row("vendor-agent", "installed", "1.0"));
        var before = changed ? Rows(Row("vendor-agent", "missing")) : after;
        var fixture = new PipelineFixture().WithTarget(new TargetHost("node", "node", TargetOs.Linux), target => target
            .WithCommandResponse(Probe(pipeline), before)
            .WithCommandResponse(Apply(pipeline, before), Applied(before, after))
            .WithService("vendor-agent", ServiceState.Running));

        var result = await fixture.ApplyAsync(pipeline);
        var expected = changed ? StepOutcome.Changed : StepOutcome.Unchanged;
        result.AssertSucceeded().AssertReconcile("node", Name, "apt", changed)
            .AssertStep("node", "Restart agent", expected)
            .AssertStep("node", "Reboot", expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("Curl")]
    [InlineData("-curl")]
    [InlineData("curl:amd64")]
    [InlineData("curl=1.0")]
    [InlineData("curl*")]
    [InlineData("curl jq")]
    [InlineData("curl'")]
    [InlineData("curl\n")]
    public void RejectsInvalidPackageNames(string? package)
    {
        var builder = new PipelineBuilder("APT");
        Assert.Throws<ArgumentException>(() => builder.EnsureAptPackage(package!));
        Assert.Throws<ArgumentException>(() => builder.EnsureAptPackages(["jq", package!]));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("")]
    [InlineData("*")]
    [InlineData("stable")]
    [InlineData("1.0*")]
    [InlineData("1.0'")]
    [InlineData("1.0\n")]
    [InlineData("1.0-")]
    [InlineData("10:")]
    [InlineData("0:foo")]
    [InlineData("1:-1")]
    [InlineData("1.0:1")]
    [InlineData("1:1.0-1:2")]
    [InlineData("2147483648:1.0")]
    public void RejectsInvalidExactVersions(string version)
    {
        var builder = new PipelineBuilder("APT");
        Assert.Throws<ArgumentException>(() => builder.EnsureAptPackage("jq", version: version));
        Assert.Throws<ArgumentException>(() => builder.EnsureAptPackages(new Dictionary<string, string> { ["jq"] = version }));
        Assert.Empty(builder.Build().Body);
    }

    [Fact]
    public void RejectsEmptyRequestsAndIncompatibleStates()
    {
        var builder = new PipelineBuilder("APT");
        Assert.Throws<ArgumentException>(() => builder.EnsureAptPackages(Array.Empty<string>()));
        Assert.Throws<ArgumentException>(() => builder.EnsureAptPackages(new Dictionary<string, string>()));
        Assert.Throws<ArgumentException>(() => builder.EnsureAptPackage("jq", AptPackageState.Absent, version: "1.0"));
        Assert.Throws<ArgumentException>(() => builder.EnsureAptPackage("jq", AptPackageState.Latest, version: "1.0"));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.EnsureAptPackage("jq", (AptPackageState)999));
        Assert.Empty(builder.Build().Body);
    }

    private static string Row(string package, string status, string version = "", string candidate = "") =>
        $"{package}\t{status}\t{version}\t{candidate}";

    private static CommandResult Rows(params string[] rows) => new(0, string.Join('\n', rows) + "\n", "");

    private static CommandResult Applied(CommandResult before, CommandResult after) =>
        new(0, "gantry-apt-before\n" + before.StandardOutput + "gantry-apt-after\n" + after.StandardOutput,
            "APT output must not be interpreted as a package record.");

    private static string InstallLine(string selectors, string options = "") =>
        "apt-get -y --no-remove" + options + InstallOptions + " install -- " + selectors + " >&2 || exit \"$?\"";

    private static string Apply(Pipeline pipeline, CommandResult probeResult)
    {
        var node = Assert.Single(pipeline.Body.OfType<ReconcileNode>());
        var plan = node.Evaluate(probeResult, null!);
        return node.BuildApply(plan.State, null!).Script;
    }

    private static string Probe(Pipeline pipeline)
    {
        var node = Assert.Single(pipeline.Body.OfType<ReconcileNode>());
        Assert.Equal("apt", node.Kind);
        Assert.False(node.Probe.HasWindows);
        Assert.NotNull(node.Probe.Linux);
        Assert.False(node.Probe.Linux.PreserveShellState);
        return node.Probe.Linux.Script;
    }

    private static PipelineFixture Fixture(Pipeline pipeline, params CommandResult[] responses) =>
        new PipelineFixture().WithTarget(new TargetHost("node", "node", TargetOs.Linux),
            target => target.WithCommandResponses(Probe(pipeline), responses));
}
