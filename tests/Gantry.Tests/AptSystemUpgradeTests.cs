using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Modules.Apt;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class AptSystemUpgradeTests
{
    private const string Name = "Upgrade system";
    private const string Kind = "apt-system-upgrade";
    private const string Marker = "/var/run/reboot-required";
    private const string SuccessStamp = "/var/lib/apt/gantry-update-success-stamp";
    private const string Required = "Reboot required";
    private const string Zero = "0 upgraded, 0 newly installed, 0 to remove and 0 not upgraded.";
    private const string Upgraded = "2 upgraded, 0 newly installed, 0 to remove and 1 not upgraded.";
    private const string Removed = "0 upgraded, 0 newly installed, 1 to remove and 0 not upgraded.";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("*** System restart required ***\n")]
    public async Task RebootMarkerIsReadOnlyAndTriggersRebootExactlyWhenPresent(string? content)
    {
        var present = content is not null;
        var pipeline = PipelineBuilder.Build("APT reboot", graph =>
        {
            var required = graph.ReadAptRebootRequired(name: Required);
            graph.Assert(graph.Compute(required, result => result.Changed == present && result.RebootRequired == present));
            graph.Reboot(ifChanged: [required], name: "Reboot");
        });
        var fixture = LinuxFixture();
        var target = fixture.Target("node");
        if (content is not null)
            target.WithFile(Marker, content);

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertStep("node", Required, PlanDisposition.NoChange)
            .AssertStep("node", "Reboot", present ? PlanDisposition.Change : PlanDisposition.NoChange);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertStep("node", Required, StepOutcome.Unchanged)
            .AssertStep("node", "Reboot", present ? StepOutcome.Changed : StepOutcome.Unchanged);
        if (content is not null)
            target.AssertFile(Marker, content);
        else
            target.AssertFileMissing(Marker);
        Assert.Empty(target.Commands);
    }

    [Theory]
    [InlineData(AptUpgradeMode.Safe, "upgrade")]
    [InlineData(AptUpgradeMode.Full, "dist-upgrade")]
    public async Task PlanUsesOnlyReadOnlySimulationAndApplyUsesSelectedMode(AptUpgradeMode mode, string verb)
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptSystemUpgrade(mode, updateCache: false, name: Name));
        var probe = Probe(pipeline);
        var drift = Output(Upgraded);
        var apply = Apply(pipeline, drift);
        Assert.Contains("LC_ALL=C", probe);
        Assert.Contains("Dir::Cache::pkgcache=", probe);
        Assert.Contains("Dir::Cache::srcpkgcache=", probe);
        Assert.Contains("apt-get -s", probe);
        Assert.Contains("APT::Output-Version=10", probe);
        Assert.Contains("quiet=1", probe);
        Assert.Contains("-c /dev/stdin", probe);
        Assert.Contains("<<'GANTRY_APT_PROBE_CONFIG'", probe);
        Assert.Contains("#clear APT::Install::Pre-Invoke;", probe);
        Assert.Contains("#clear APT::Install::Post-Invoke-Success;", probe);
        Assert.Contains("#clear AptCli::Hooks;", probe);
        Assert.Contains("#clear DPkg::Pre-Invoke;", probe);
        Assert.Contains("#clear DPkg::Post-Invoke;", probe);
        Assert.Contains("#clear DPkg::Pre-Install-Pkgs;", probe);
        Assert.Contains(" " + verb, probe);
        Assert.DoesNotContain("apt-get update", probe);
        Assert.DoesNotContain("autoremove", probe);
        Assert.DoesNotContain("autoclean", probe);
        Assert.Contains("LC_ALL=C", apply);
        Assert.Contains("DEBIAN_FRONTEND=noninteractive", apply);
        Assert.Contains("--force-confdef", apply);
        Assert.Contains("--force-confold", apply);
        Assert.Contains(" " + verb, apply);
        Assert.Contains("apt-get -y", apply);
        AssertActualMode(Assert.Single(apply.Split('\n'), line => line.Contains(" " + verb, StringComparison.Ordinal)));
        Assert.Contains("APT::Get::AutomaticRemove=false", probe);
        Assert.Contains("APT::Get::AutomaticRemove=false", apply);
        Assert.DoesNotContain("apt-get -s", apply);
        if (mode == AptUpgradeMode.Safe)
        {
            Assert.Contains("--no-remove", probe);
            Assert.Contains("--no-remove", apply);
            Assert.Contains("APT::Get::Upgrade-Allow-New=false", probe);
            Assert.Contains("APT::Get::Upgrade-Allow-New=false", apply);
        }
        else
        {
            Assert.DoesNotContain("--no-remove", probe);
            Assert.DoesNotContain("--no-remove", apply);
        }
        Assert.DoesNotContain("apt-get update", apply);
        Assert.DoesNotContain("autoremove", apply);
        Assert.DoesNotContain("autoclean", apply);
        var fixture = Fixture(pipeline, drift);
        var target = fixture.Target("node").WithCommandResponse(apply, drift);

        var plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, true);
        Assert.Equal("Cached upgrade: 2 upgraded, 0 newly installed, 0 removed, 1 not upgraded.", Assert.Single(plan.Steps).Summary);
        target.AssertCommandInvoked(probe, 1);
        Assert.Single(target.Commands);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, true);
        target.AssertCommandInvoked(probe, 3); // Explicit plan, apply preflight and apply.
        target.AssertCommandInvoked(apply, 1);
    }

    [Theory]
    [InlineData(Zero, Upgraded, true)]
    [InlineData(Upgraded, Zero, false)]
    [InlineData(Zero, Zero, false)]
    public async Task DefaultRefreshPlansChangeButActualPackageCountsDetermineResult(
        string simulated, string actual, bool changed)
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
        {
            var upgrade = graph.EnsureAptSystemUpgrade(name: Name);
            graph.Reboot(ifChanged: [upgrade], name: "Reboot");
        });
        var before = Output(simulated);
        var apply = Apply(pipeline, before);
        var refresh = Assert.Single(apply.Split('\n'), line => line.Contains(" update", StringComparison.Ordinal));
        Assert.Contains("apt-get", refresh);
        Assert.Contains("APT::Update::Error-Mode=any", refresh);
        Assert.Contains(">&2", refresh);
        AssertActualMode(refresh);
        var fixture = Fixture(pipeline, before);
        var target = fixture.Target("node").WithCommandResponse(apply, Output(actual));

        var plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, true)
            .AssertStep("node", "Reboot", PlanDisposition.Change);
        Assert.StartsWith("Refresh APT indexes. Cached upgrade:", plan.Steps.Single(step => step.Path[^1] == Name).Summary);
        target.AssertCommandInvoked(apply, 0);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, changed)
            .AssertStep("node", "Reboot", changed ? StepOutcome.Changed : StepOutcome.Unchanged);
        target.AssertCommandInvoked(apply, 1);
    }

    [Theory]
    [InlineData("16401", Zero, false)]
    [InlineData("16400", Zero, false)]
    [InlineData("16399", Zero, true)]
    [InlineData("", Zero, true)]
    [InlineData("20001", Zero, true)]
    [InlineData("16401", Upgraded, false)]
    public async Task CacheLifetimeControlsUpgradePlanAndGeneratedRefresh(string timestamp, string packages, bool refresh)
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptSystemUpgrade(name: Name, cacheValidTime: TimeSpan.FromSeconds(3600)));
        var transaction = Output(packages);
        var response = transaction with { StandardOutput = $"gantry-apt-cache\t20000\t{timestamp}\n" + transaction.StandardOutput };
        var probe = Probe(pipeline);
        var fixture = Fixture(pipeline, response);
        var target = fixture.Target("node");
        var planned = refresh || packages != Zero;

        Assert.Contains("date +%s", probe);
        Assert.Contains("apt-get -s", probe);
        Assert.Contains(SuccessStamp, probe);
        Assert.DoesNotContain("apt-get update", probe);
        Assert.DoesNotContain("touch ", probe);
        Assert.DoesNotContain('\r', probe);
        if (planned)
        {
            var apply = Apply(pipeline, response);
            Assert.DoesNotContain('\r', apply);
            Assert.Equal(refresh, apply.Contains("apt-get update", StringComparison.Ordinal));
            Assert.Equal(refresh, apply.Contains($"touch -- {SuccessStamp}", StringComparison.Ordinal));
            if (refresh)
                Assert.True(apply.IndexOf("apt-get update", StringComparison.Ordinal) <
                    apply.IndexOf("apt-get -y", StringComparison.Ordinal));
            target.WithCommandResponse(apply, transaction);
        }

        var plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, planned);
        Assert.Equal(refresh, Assert.Single(plan.Steps).Summary!.StartsWith("Refresh APT indexes.", StringComparison.Ordinal));
        Assert.Equal(probe, Assert.Single(target.Commands).Script);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, packages != Zero);
        Assert.Equal(planned ? 4 : 3, target.Commands.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuccessfulCacheRefreshIsReusedWhileFailedRefreshIsRetried(bool updateSucceeded)
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptSystemUpgrade(name: Name, cacheValidTime: TimeSpan.FromHours(1)));
        var transaction = Output(Zero);
        var stale = transaction with { StandardOutput = "gantry-apt-cache\t20000\t10000\n" + transaction.StandardOutput };
        var fresh = transaction with { StandardOutput = "gantry-apt-cache\t20000\t20000\n" + transaction.StandardOutput };
        var probe = Probe(pipeline);
        var refresh = Apply(pipeline, stale);
        var fixture = LinuxFixture();
        var target = fixture.Target("node")
            .WithCommandResponses(probe, stale, stale, updateSucceeded ? fresh : stale)
            .WithCommandResponse(refresh, updateSucceeded ? transaction : new CommandResult(100, "", "APT update failed"));

        var update = Assert.Single(refresh.Split('\n'), line => line.StartsWith("apt-get update", StringComparison.Ordinal));
        Assert.EndsWith(">&2 || exit \"$?\"", update);
        Assert.Contains($"{update}\ntouch -- {SuccessStamp} || exit \"$?\"\n", refresh);

        Assert.Equal(updateSucceeded, (await fixture.ApplyAsync(pipeline)).Succeeded);
        Assert.Equal(updateSucceeded, (await fixture.ApplyAsync(pipeline)).Succeeded);
        target.AssertCommandInvoked(refresh, updateSucceeded ? 1 : 2);
    }

    [Fact]
    public async Task ApplyUsesItsOwnCacheAgeProbeAfterPlanning()
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptSystemUpgrade(name: Name, cacheValidTime: TimeSpan.FromHours(1)));
        var probe = Probe(pipeline);
        var transaction = Output(Zero);
        var stale = transaction with { StandardOutput = "gantry-apt-cache\t20000\t10000\n" + transaction.StandardOutput };
        var fresh = transaction with { StandardOutput = "gantry-apt-cache\t20000\t19000\n" + transaction.StandardOutput };
        var fixture = LinuxFixture();
        var target = fixture.Target("node").WithCommandResponses(probe, stale, fresh, fresh);

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, true);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, false);
        target.AssertCommandInvoked(probe, 3);
        Assert.All(target.Commands, command => Assert.Equal(probe, command.Script));
    }

    [Theory]
    [InlineData(false, 3600, false)]
    [InlineData(true, 0, true)]
    [InlineData(true, null, true)]
    public void DisabledRefreshAndDefaultLifetimeSkipUpgradeCacheAgeProbe(bool updateCache, int? seconds, bool refresh)
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptSystemUpgrade(updateCache: updateCache,
                cacheValidTime: seconds is int value ? TimeSpan.FromSeconds(value) : null));

        Assert.DoesNotContain("gantry-apt-cache", Probe(pipeline));
        var apply = Apply(pipeline, Output(Upgraded));
        Assert.Equal(refresh, apply.Contains("apt-get update", StringComparison.Ordinal));
        Assert.DoesNotContain(SuccessStamp, apply);
    }

    [Fact]
    public void UpgradeRejectsNegativeCacheLifetime()
    {
        var builder = new PipelineBuilder("APT");

        Assert.Equal("cacheValidTime", Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.EnsureAptSystemUpgrade(cacheValidTime: TimeSpan.FromTicks(-1))).ParamName);
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("0 upgraded, 1 newly installed, 0 to remove and 0 not upgraded.")]
    [InlineData(Removed)]
    public async Task FullUpgradeReportsNewPackagesAndRemovals(string summary)
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptSystemUpgrade(AptUpgradeMode.Full, updateCache: false, name: Name));
        var drift = Output(summary);
        var fixture = Fixture(pipeline, drift);
        fixture.Target("node").WithCommandResponse(Apply(pipeline, drift), drift);

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, true);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, true);
    }

    [Fact]
    public async Task ProbeAcceptsAptSimulationNotesAndPackageRecords()
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptSystemUpgrade(AptUpgradeMode.Full, updateCache: false, name: Name));
        var before = new CommandResult(0, Section("upgrade", """
            NOTE: This is only a simulation!
                  apt-get needs root privileges for real execution.
            Keep in mind that locking is deactivated,
            so don't depend on the relevance to the real current situation!
            Reading package lists...
            Building dependency tree...
            Reading state information...
            The following packages will be REMOVED:
              obsolete-package
            The following packages will be upgraded:
              curl
            1 upgraded, 0 newly installed, 1 to remove and 0 not upgraded.
            Remv obsolete-package [1.0-1]
            Inst curl [7.88.1-10] (7.88.1-11 Debian:12/stable [amd64])
            Conf curl (7.88.1-11 Debian:12/stable [amd64])
            """), "");
        var fixture = Fixture(pipeline, before);
        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, true);
    }

    [Theory]
    [InlineData("0 upgraded, 0 newly installed, 1 reinstalled, 0 to remove and 0 not upgraded.")]
    [InlineData("0 upgraded, 0 newly installed, 1 downgraded, 0 to remove and 0 not upgraded.")]
    [InlineData(Zero + "\n1 not fully installed or removed.")]
    [InlineData("0 upgraded, 0 newly installed, 1 reinstalled, 1 downgraded, 0 to remove and 0 not upgraded.\n1 not fully installed or removed.")]
    [InlineData(Zero)]
    public async Task ActualHeaderCountsTransactionsAndIgnoresMaintainerOutput(string header)
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptSystemUpgrade(name: Name));
        var before = Output(Zero);
        var actual = Output(header + "\n" + """
            Need to get 316 kB of archives.
            After this operation, 0 B of additional disk space will be used.
            Get:1 http://deb.debian.org/debian bookworm/main amd64 curl amd64 7.88.1-11 [316 kB]
            Fetched 316 kB in 1s (316 kB/s)
            (Reading database ... 115484 files and directories currently installed.)
            Preparing to unpack .../curl_7.88.1-11_amd64.deb ...
            Unpacking curl (7.88.1-11) over (7.88.1-10) ...
            Setting up curl (7.88.1-11) ...
            Maintainer script: 12 upgraded, 3 newly installed, 1 to remove and 1 not upgraded.
            Maintainer script: 8 not fully installed or removed.
            8 upgraded, 0 newly installed, 0 to remove and 0 not upgraded.
            gantry-apt-maintainer-message
            Processing triggers for man-db (2.11.2-2) ...
            """);
        var fixture = Fixture(pipeline, before);
        fixture.Target("node").WithCommandResponse(Apply(pipeline, before), actual);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, header != Zero);
    }

    [Fact]
    public async Task CachedNoOpSkipsApplyAndIgnoresHeldBackPackages()
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptSystemUpgrade(updateCache: false, name: Name));
        var fixture = Fixture(pipeline,
            Output("0 upgraded, 0 newly installed, 0 to remove and 4 not upgraded."));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, false);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, false);
        Assert.All(fixture.Target("node").Commands, command => Assert.Equal(Probe(pipeline), command.Script));
    }

    [Fact]
    public async Task ExistingMarkerIsNotDeferredAfterCachedNoOp()
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
        {
            graph.EnsureAptSystemUpgrade(updateCache: false, name: Name);
            var required = graph.ReadAptRebootRequired(name: Required);
            graph.Reboot(ifChanged: [required], name: "Reboot");
        });
        var fixture = Fixture(pipeline, Output(Zero));
        fixture.Target("node").WithFile(Marker, "");

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, false)
            .AssertStep("node", Required + " marker", PlanDisposition.NoChange)
            .AssertStep("node", Required, PlanDisposition.NoChange)
            .AssertStep("node", "Reboot", PlanDisposition.Change);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, false)
            .AssertStep("node", "Reboot", StepOutcome.Changed);
        Assert.All(fixture.Target("node").Commands, command => Assert.Equal(Probe(pipeline), command.Script));
    }

    [Theory]
    [InlineData(Removed, "", true, true)]
    [InlineData(Zero, "Del curl 7.88.1-10 [316 kB]\n", true, false)]
    [InlineData(Zero, "", false, false)]
    public async Task OptionalCleanupPlansDriftButOnlyPackageRemovalCountsAsChange(
        string autoremove, string autoclean, bool planned, bool changed)
    {
        var pipeline = PipelineBuilder.Build("APT", graph => graph.EnsureAptSystemUpgrade(
            updateCache: false, autoremove: true, autoclean: true, name: Name));
        var before = Output(Zero, autoremove, autoclean);
        var fixture = Fixture(pipeline, before);
        var probe = Probe(pipeline);
        Assert.Contains(" autoremove", probe);
        Assert.Contains(" autoclean", probe);
        if (planned)
        {
            var apply = Apply(pipeline, before);
            Assert.Contains(" autoremove", apply);
            Assert.Contains(" autoclean", apply);
            fixture.Target("node").WithCommandResponse(apply, before);
        }

        var plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, planned);
        Assert.Contains("Autoremove (current cache):", Assert.Single(plan.Steps).Summary);
        Assert.Contains($"Autoclean: {(autoclean.Length == 0 ? 0 : 1)} obsolete archives.", Assert.Single(plan.Steps).Summary);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, changed);
        Assert.Equal(planned ? 4 : 3, fixture.Target("node").Commands.Count);
    }

    [Fact]
    public async Task CombinedPlanSummaryRetainsArchiveCountWithinDisplayLimit()
    {
        var pipeline = PipelineBuilder.Build("APT", graph => graph.EnsureAptSystemUpgrade(
            AptUpgradeMode.Full, updateCache: true, autoremove: true, autoclean: true, name: Name));
        const string archives = "Del curl 7.88.1-10 [316 kB]\nDel libcurl4:amd64 7.88.1-10 [390 kB]\n";
        var before = Output(Upgraded, Removed, archives);
        var fixture = Fixture(pipeline, before);
        var plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, true);
        Assert.Equal("Refresh APT indexes. Cached upgrade: 2 upgraded, 0 newly installed, 0 removed, 1 not upgraded. Autoremove (current cache): 1 removed. Autoclean: 2 obsolete archives.",
            Assert.Single(plan.Steps).Summary);

        var extended = Output("2 upgraded, 0 newly installed, 3 reinstalled, 4 downgraded, 0 to remove and 1 not upgraded.\n5 not fully installed or removed.", Removed, archives);
        fixture = Fixture(pipeline, extended);
        plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, true);
        var summary = Assert.Single(plan.Steps).Summary;
        Assert.NotNull(summary);
        Assert.True(summary.Length <= 240);
        Assert.Contains("3 reinstalled", summary);
        Assert.Contains("4 downgraded", summary);
        Assert.Contains("5 pending", summary);
        Assert.EndsWith("Autoclean: 2 obsolete archives.", summary);

        var manyChanges = Output(
            "200 upgraded, 100 newly installed, 300 reinstalled, 400 downgraded, 50 to remove and 10 not upgraded.\n5 not fully installed or removed.",
            "20 upgraded, 10 newly installed, 30 reinstalled, 40 downgraded, 5 to remove and 0 not upgraded.\n5 not fully installed or removed.", archives);
        var compactPlan = (await Fixture(pipeline, manyChanges).PlanAsync(pipeline)).AssertSucceeded();
        var compact = Assert.Single(compactPlan.Steps).Summary;
        Assert.NotNull(compact);
        Assert.True(compact.Length <= 240);
        Assert.Contains("upg=200", compact);
        Assert.Contains("not-upgraded=10", compact);
        Assert.EndsWith("Autoclean: 2 obsolete archives.", compact);

        var apply = Apply(pipeline, extended);
        foreach (var verb in new[] { "dist-upgrade", "autoremove", "autoclean" })
        {
            AssertActualMode(Assert.Single(apply.Split('\n'), line => line.Contains(" " + verb, StringComparison.Ordinal)));
            var probeCommand = Assert.Single(Probe(pipeline).Split('\n'), line => line.Contains(" " + verb, StringComparison.Ordinal));
            Assert.Contains("-c /dev/stdin", probeCommand);
            Assert.Contains("<<'GANTRY_APT_PROBE_CONFIG'", probeCommand);
            Assert.Contains("APT::Output-Version=10", probeCommand);
            Assert.Contains("quiet=1", probeCommand);
        }
        fixture.Target("node").WithCommandResponse(apply, extended);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MarkerReadIsDeferredAfterPlannedUpgradeAndResolvesOnApply(bool present)
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
        {
            graph.EnsureAptSystemUpgrade(updateCache: false, name: Name);
            var required = graph.ReadAptRebootRequired(name: Required);
            graph.Reboot(ifChanged: [required], name: "Reboot");
        });
        var drift = Output(Upgraded);
        var fixture = Fixture(pipeline, drift);
        var target = fixture.Target("node").WithCommandResponse(Apply(pipeline, drift), drift);

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, true)
            .AssertStep("node", Required + " marker", PlanDisposition.Deferred)
            .AssertStep("node", Required, PlanDisposition.Deferred)
            .AssertStep("node", "Reboot", PlanDisposition.Deferred);

        if (present)
            target.WithFile(Marker, "");
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, true)
            .AssertStep("node", "Reboot", present ? StepOutcome.Changed : StepOutcome.Unchanged);
    }

    [Theory]
    [InlineData(100, "", "E: Failed to read package lists")]
    [InlineData(0, "", "")]
    [InlineData(0, "gantry-apt-upgrade\nReading package lists...\ngantry-apt-upgrade-end\n", "")]
    [InlineData(0, "gantry-apt-upgrade\n" + Zero + "\n" + Zero + "\ngantry-apt-upgrade-end\n", "")]
    [InlineData(0, "gantry-apt-upgrade\n" + Zero + "\n", "")]
    [InlineData(0, "gantry-apt-upgrade\n" + Removed + "\ngantry-apt-upgrade-end\n", "")]
    [InlineData(0, "gantry-apt-upgrade\n0 upgraded, 1 newly installed, 0 to remove and 0 not upgraded.\ngantry-apt-upgrade-end\n", "")]
    [InlineData(0, "gantry-apt-upgrade\n" + Zero + "\ngantry-apt-upgrade-end\nunexpected trailing output\n", "")]
    public async Task InvalidProbeCannotTriggerApply(int exitCode, string output, string error)
    {
        var pipeline = PipelineBuilder.Build("APT", graph => graph.EnsureAptSystemUpgrade(name: Name));
        var fixture = Fixture(pipeline, new CommandResult(exitCode, output, error));
        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
        Assert.False((await fixture.ApplyAsync(pipeline)).Succeeded);
        Assert.All(fixture.Target("node").Commands, command => Assert.Equal(Probe(pipeline), command.Script));
    }

    [Theory]
    [InlineData(100, "", "E: Some index files failed to download")]
    [InlineData(100, "gantry-apt-upgrade\n", "E: Sub-process /usr/bin/dpkg returned an error code")]
    [InlineData(0, "gantry-apt-upgrade\nReading package lists...", "")]
    [InlineData(0, "gantry-apt-upgrade\n" + Removed + "\ngantry-apt-upgrade-end\n", "")]
    [InlineData(0, "gantry-apt-upgrade\n0 upgraded, 1 newly installed, 0 to remove and 0 not upgraded.\ngantry-apt-upgrade-end\n", "")]
    [InlineData(0, "gantry-apt-upgrade\n" + Zero + "\ngantry-apt-upgrade-end\nunexpected trailing output\n", "")]
    public async Task FailedOrMalformedApplyReportsFailure(int exitCode, string output, string error)
    {
        var pipeline = PipelineBuilder.Build("APT", graph => graph.EnsureAptSystemUpgrade(name: Name));
        var before = Output(Upgraded);
        var fixture = Fixture(pipeline, before);
        var apply = Apply(pipeline, before);
        fixture.Target("node").WithCommandResponse(apply, new CommandResult(exitCode, output, error));
        var result = await fixture.ApplyAsync(pipeline);
        Assert.False(result.Succeeded);
        Assert.Equal(StepOutcome.Failed, Assert.Single(result.Steps).Outcome);
        fixture.Target("node").AssertCommandInvoked(apply, 1);
    }

    [Theory]
    [InlineData("Del curl 7.88.1-10", "")]
    [InlineData("Del", "")]
    [InlineData("Del curl 7.88.1-10 [316 kB]\nDel libcurl4", "")]
    [InlineData("Del curl 7.88.1-10 [316 kB]", "unexpected trailing output\n")]
    public async Task MalformedCleanupOrTrailingOutputFailsProbeAndApply(string archives, string trailing)
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
            graph.EnsureAptSystemUpgrade(autoremove: true, autoclean: true, name: Name));
        var malformed = Output(Zero, Zero, archives);
        malformed = new CommandResult(0, malformed.StandardOutput + trailing, "");
        var fixture = Fixture(pipeline, malformed);
        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
        Assert.False((await fixture.ApplyAsync(pipeline)).Succeeded);
        Assert.All(fixture.Target("node").Commands, command => Assert.Equal(Probe(pipeline), command.Script));

        var before = Output(Upgraded, Zero, "");
        fixture = Fixture(pipeline, before);
        var apply = Apply(pipeline, before);
        fixture.Target("node").WithCommandResponse(apply, malformed);
        var result = await fixture.ApplyAsync(pipeline);
        Assert.False(result.Succeeded);
        Assert.Equal(StepOutcome.Failed, Assert.Single(result.Steps).Outcome);
        fixture.Target("node").AssertCommandInvoked(apply, 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpgradeAndRebootMarkerAreLinuxOnly(bool marker)
    {
        var pipeline = PipelineBuilder.Build("APT", graph =>
        {
            if (marker)
                graph.ReadAptRebootRequired();
            else
                graph.EnsureAptSystemUpgrade();
        });
        var fixture = new PipelineFixture().WithTarget(new TargetHost("windows", "windows", TargetOs.Windows));
        var plan = await fixture.PlanAsync(pipeline);
        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Code == "PLATFORM_MISSING");
        Assert.Empty(fixture.Target("windows").Commands);
    }

    [Fact]
    public void InvalidUpgradeModeIsRejected()
    {
        var builder = new PipelineBuilder("APT");
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.EnsureAptSystemUpgrade((AptUpgradeMode)999));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t\n")]
    public void InvalidRebootMarkerNameDoesNotAddNodes(string name)
    {
        var builder = new PipelineBuilder("APT");
        Assert.Throws<ArgumentException>(() => builder.ReadAptRebootRequired(name));
        Assert.Empty(builder.Build().Body);
    }

    private static void AssertActualMode(string command)
    {
        Assert.Contains("APT::Get::Simulate=false", command);
        Assert.Contains("APT::Get::Download-Only=false", command);
        Assert.Contains("APT::Get::Print-URIs=false", command);
        Assert.Contains("Debug::pkgDPkgPM=false", command);
        Assert.Contains("APT::Output-Version=10", command);
    }

    private static CommandResult Output(string upgrade, string? autoremove = null, string? autoclean = null) =>
        new(0, Section("upgrade", "Reading package lists...\nBuilding dependency tree...\n" + upgrade) +
            (autoremove is null ? "" : Section("autoremove", autoremove)) +
            (autoclean is null ? "" : Section("autoclean", autoclean)), "");

    private static string Section(string operation, string output) =>
        $"gantry-apt-{operation}\n{output}\n\ngantry-apt-{operation}-end\n";

    private static string Probe(Pipeline pipeline)
    {
        var node = Assert.Single(pipeline.Body.OfType<ReconcileNode>());
        Assert.Equal(Kind, node.Kind);
        Assert.False(node.Probe.HasWindows);
        Assert.NotNull(node.Probe.Linux);
        Assert.False(node.Probe.Linux.PreserveShellState);
        return node.Probe.Linux.Script;
    }

    private static string Apply(Pipeline pipeline, CommandResult probe)
    {
        var node = Assert.Single(pipeline.Body.OfType<ReconcileNode>());
        var decision = node.Evaluate(probe, null!);
        Assert.True(decision.Changed);
        var command = node.BuildApply(decision.State, null!);
        Assert.False(command.PreserveShellState);
        return command.Script;
    }

    private static PipelineFixture LinuxFixture() =>
        new PipelineFixture().WithTarget(new TargetHost("node", "node", TargetOs.Linux));

    private static PipelineFixture Fixture(Pipeline pipeline, CommandResult response)
    {
        var fixture = LinuxFixture();
        fixture.Target("node").WithCommandResponse(Probe(pipeline), response);
        return fixture;
    }
}
