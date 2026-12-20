using System.Collections.Concurrent;
using Gantry.Cli;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Modules.Apt;
using Gantry.Modules.Dnf;
using Gantry.Modules.Packages;
using Gantry.Modules.Windows;
using Gantry.Secrets;
using Gantry.Testing;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

public sealed class PortablePackageTests
{
    private const string Step = "Manage packages";
    private const string Kind = "packages";
    private const string AptBefore = "gantry-apt-before\n";
    private const string AptAfter = "gantry-apt-after\n";
    private const string DnfBefore = "gantry-dnf-before\n";
    private const string DnfAfter = "gantry-dnf-after\n";
    private const string WinGetBefore = "gantry-winget-before\n";
    private const string WinGetAfter = "gantry-winget-after\n";
    private static readonly string AptPin = $"1:2.0.{new string('7', 250)}-3";
    private static readonly string DnfPin = $"2:3.0.{new string('8', 250)}-2.fc42";
    private static readonly DateTimeOffset AsOf = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void MixedManagerContractCoversEveryPortableStateAndProvider()
    {
        var states = Enum.GetValues<PackageState>();
        Assert.Equal(new[] { PackageState.Present, PackageState.Absent, PackageState.Latest }, states);
        foreach (var state in states)
        {
            var pipeline = PipelineBuilder.Build("Portable packages", graph =>
                graph.EnsurePackage(new PackageSpec("curl", WinGet: "cURL.cURL"), state));
            var reconcile = Assert.IsType<ReconcileByTargetNode>(Assert.Single(pipeline.Body));
            Assert.Equal(new[] { "apt", "dnf", "winget" }, reconcile.Variants.Keys.Order(StringComparer.Ordinal));
        }
    }

    [Theory]
    [InlineData(PackageState.Present, AptPackageState.Present, DnfPackageState.Present, WinGetPackageState.Present)]
    [InlineData(PackageState.Absent, AptPackageState.Absent, DnfPackageState.Absent, WinGetPackageState.Absent)]
    [InlineData(PackageState.Latest, AptPackageState.UpgradeOnly, DnfPackageState.Latest, WinGetPackageState.Latest)]
    public async Task MixedManagersReconcileOneBatchPerTargetAndReapplyIsUnchanged(
        PackageState state, AptPackageState aptState, DnfPackageState dnfState, WinGetPackageState winGetState)
    {
        var pipeline = PipelineBuilder.Build("Portable packages", graph =>
        {
            var change = graph.EnsurePackages(
                [new PackageSpec("curl", WinGet: "cURL.cURL"), new PackageSpec("httpd", Apt: "apache2", WinGet: "Apache.HTTPServer")],
                state, name: Step);
            graph.WhenOs(linux: scope => scope.ServiceEnsure(scope.Platform.Linux(new SystemdServiceSpec("agent")),
                restartOnChange: [change], name: "Restart agent"));
        });
        var apt = Native(graph => graph.EnsureAptPackages(["curl", "apache2"], aptState));
        var dnf = Native(graph => graph.EnsureDnfPackages(["curl", "httpd"], dnfState));
        var winGet = Native(graph => graph.EnsureWinGetPackages(["cURL.cURL", "Apache.HTTPServer"], winGetState));
        var (aptInitial, aptFinal, dnfInitial, dnfFinal) = state switch
        {
            PackageState.Present => (
                "curl\tinstalled\t1.0-1\t\napache2\tmissing\t\t\n",
                "curl\tinstalled\t1.0-1\t\napache2\tinstalled\t2.0-1\t\n",
                Rpm("curl", "0:1.0-1"), Rpm("curl", "0:1.0-1") + Rpm("httpd", "0:2.0-1")),
            PackageState.Absent => (
                "curl\tinstalled\t1.0-1\t\napache2\tinstalled\t2.0-1\t\n",
                "curl\tmissing\t\t\napache2\tmissing\t\t\n",
                Rpm("curl", "0:1.0-1") + Rpm("httpd", "0:2.0-1"), ""),
            PackageState.Latest => (
                "curl\tinstalled\t1.0-1\t2.0-1\ttrue\napache2\tmissing\t\t2.0-1\tfalse\n",
                "curl\tinstalled\t2.0-1\t2.0-1\tfalse\napache2\tinstalled\t2.0-1\t2.0-1\tfalse\n",
                Rpm("curl", "0:1.0-1") + "upgrade\tcurl\t0:2.0-1\tx86_64\n",
                Rpm("curl", "0:2.0-1") + Rpm("httpd", "0:2.0-1")),
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };

        var (winGetInitial, winGetFinal) = state switch
        {
            PackageState.Present => ("cURL.cURL\t1.0\t\nApache.HTTPServer\t\t\n", "cURL.cURL\t1.0\t\nApache.HTTPServer\t2.0\t\n"),
            PackageState.Absent => ("cURL.cURL\t1.0\t\nApache.HTTPServer\t2.0\t\n", "cURL.cURL\t\t\nApache.HTTPServer\t\t\n"),
            PackageState.Latest => ("cURL.cURL\t1.0\t2.0\nApache.HTTPServer\t\t\n", "cURL.cURL\t2.0\t\nApache.HTTPServer\t2.0\t\n"),
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };
        var fixture = new PipelineFixture().WithTarget(Host("apt")).WithTarget(Host("dnf")).WithTarget(Host("winget"));
        var aptApply = ConfigureTransaction(fixture.Target("apt"), apt, Output(aptInitial), Output(aptFinal),
            Output(AptBefore + aptInitial + AptAfter + aptFinal));
        var dnfApply = ConfigureTransaction(fixture.Target("dnf"), dnf, Output(DnfBefore + dnfInitial),
            Output(DnfBefore + dnfFinal), Output(DnfBefore + dnfInitial + DnfAfter + dnfFinal));
        var winGetApply = ConfigureTransaction(fixture.Target("winget"), winGet, Output(WinGetBefore + winGetInitial),
            Output(WinGetBefore + winGetFinal), Output(WinGetBefore + winGetInitial + WinGetAfter + winGetFinal));
        foreach (var manager in new[] { "apt", "dnf" })
            fixture.Target(manager).WithService("agent", ServiceState.Running);

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertReconcile("apt", Step, Kind, true).AssertReconcile("dnf", Step, Kind, true);
        plan.AssertReconcile("winget", Step, Kind, true);
        if (state == PackageState.Latest)
            Assert.DoesNotContain("--allow-downgrades", aptApply);

        var first = await fixture.ApplyAsync(pipeline);
        first.AssertSucceeded().AssertReconcile("apt", Step, Kind, true).AssertReconcile("dnf", Step, Kind, true);
        first.AssertReconcile("winget", Step, Kind, true);
        var second = await fixture.ApplyAsync(pipeline);
        second.AssertSucceeded().AssertReconcile("apt", Step, Kind, false).AssertReconcile("dnf", Step, Kind, false);
        second.AssertReconcile("winget", Step, Kind, false);
        fixture.Target("winget").AssertCommandInvoked(winGetApply, 1);

        foreach (var (manager, script) in new[] { ("apt", aptApply), ("dnf", dnfApply) })
        {
            first.AssertChanged(manager, "Restart agent");
            second.AssertStep(manager, "Restart agent", StepOutcome.Unchanged);
            fixture.Target(manager).AssertCommandInvoked(script, 1);
        }
    }

    [Fact]
    public async Task LatestLeavesNewerInstalledPackagesAlone()
    {
        var pipeline = PipelineBuilder.Build("Portable packages", graph =>
            graph.EnsurePackage("curl", PackageState.Latest, Step));
        var apt = Native(graph => graph.EnsureAptPackage("curl", AptPackageState.UpgradeOnly));
        var dnf = Native(graph => graph.EnsureDnfPackage("curl", DnfPackageState.Latest));
        var fixture = new PipelineFixture()
            .WithTarget(Host("apt"), target => target.WithCommandResponse(Probe(apt),
                Output("curl\tinstalled\t3.0-1\t2.0-1\tfalse\n")))
            .WithTarget(Host("dnf"), target => target.WithCommandResponse(Probe(dnf),
                Output(DnfBefore + Rpm("curl", "0:3.0-1"))));

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertReconcile("apt", Step, Kind, false).AssertReconcile("dnf", Step, Kind, false);
        Assert.All(fixture.Target("apt").Commands, command => Assert.Equal(Probe(apt), command.Script));
        Assert.All(fixture.Target("dnf").Commands, command => Assert.Equal(Probe(dnf), command.Script));
    }

    [Theory]
    [InlineData("apt")]
    [InlineData("dnf")]
    public async Task FailedProbeStopsThePackageOperation(string manager)
    {
        var pipeline = PipelineBuilder.Build("Portable packages", graph => graph.EnsurePackages(["curl"], name: Step));
        var native = Native(graph => manager == "apt" ? graph.EnsureAptPackage("curl") : graph.EnsureDnfPackage("curl"));
        var probe = Probe(native);
        var fixture = new PipelineFixture().WithTarget(Host(manager), target =>
            target.WithCommandResponse(probe, new CommandResult(2, "", "Failed to read package status.")));

        var plan = await fixture.PlanAsync(pipeline);

        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Code == "STEP_FAILED");
        Assert.Equal(probe, Assert.Single(fixture.Target(manager).Commands).Script);
        Assert.False((await fixture.ApplyAsync(pipeline)).Succeeded);
        Assert.All(fixture.Target(manager).Commands, command => Assert.Equal(probe, command.Script));
    }

    [Theory]
    [InlineData("apt")]
    [InlineData("dnf")]
    public async Task FailedTransactionFailsTheApply(string manager)
    {
        var pipeline = PipelineBuilder.Build("Portable packages", graph => graph.EnsurePackage("curl", name: Step));
        var native = Native(graph => manager == "apt" ? graph.EnsureAptPackage("curl") : graph.EnsureDnfPackage("curl"));
        var before = Output(manager == "apt" ? "curl\tmissing\t\t\n" : DnfBefore);
        var apply = ApplyScript(native, before);
        var fixture = new PipelineFixture().WithTarget(Host(manager), target =>
            target.WithCommandResponse(Probe(native), before)
                .WithCommandResponse(apply, new CommandResult(1, "", "The transaction failed.")));

        var result = await fixture.ApplyAsync(pipeline);

        Assert.False(result.Succeeded);
        result.AssertStep(manager, Step, StepOutcome.Failed);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "RECONCILE_APPLY_FAILED");
        fixture.Target(manager).AssertCommandInvoked(apply, 1);
    }

    [Theory]
    [InlineData(null, TargetOs.Linux, "RECONCILE_VARIANT")]
    [InlineData("dnf", TargetOs.Linux, "RECONCILE_VARIANT")]
    [InlineData("pacman", TargetOs.Linux, "RECONCILE_VARIANT")]
    [InlineData("winget", TargetOs.Windows, "RECONCILE_VARIANT")]
    [InlineData("winget", TargetOs.Linux, "PLATFORM_MISSING")]
    [InlineData("apt", TargetOs.Windows, "PLATFORM_MISSING")]
    public async Task MissingOrIncompatibleMappingsFailBeforeProbing(string? manager, TargetOs os, string code)
    {
        var pipeline = PipelineBuilder.Build("Portable packages", graph =>
            graph.EnsurePackages(
                [new PackageSpec("curl", WinGet: "cURL.cURL"),
                    new PackageSpec(Apt: "apache2", WinGet: os == TargetOs.Linux ? "Apache.HTTPServer" : null)],
                name: Step));
        var target = new TargetHost("node", "node", os) { PackageManager = manager };
        var checker = new PipelineChecker();
        var check = checker.Check(new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [target] }));
        Assert.False(check.Succeeded);
        var diagnostic = Assert.Single(check.Diagnostics, diagnostic => diagnostic.Code == code);
        if (code == "PLATFORM_MISSING")
            Assert.Contains($"has no {os} profile", diagnostic.Message);
        else
        {
            Assert.Contains("packageManager is 'apt' or 'dnf' on Linux or 'winget' on Windows", diagnostic.Message);
            Assert.Contains("each package has a valid name", diagnostic.Message);
        }
        Assert.DoesNotContain("pacman", diagnostic.Message);

        var fixture = new PipelineFixture().WithTarget(target);
        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
        Assert.Empty(fixture.Target(target.Id).Commands);
    }

    [Theory]
    [InlineData("apt", "libstdc++6")]
    [InlineData("winget", "Git.Git")]
    public void CommonNamesBuildVariantsForProvidersThatAcceptThem(string manager, string package)
    {
        var pipeline = PipelineBuilder.Build("Portable packages", graph => graph.EnsurePackage(package));
        var reconcile = Assert.IsType<ReconcileByTargetNode>(Assert.Single(pipeline.Body));
        Assert.Contains(manager, reconcile.Variants.Keys);
        Assert.DoesNotContain(manager == "apt" ? "winget" : "apt", reconcile.Variants.Keys);
        var check = new PipelineChecker().Check(new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [Host(manager)] }));
        Assert.True(check.Succeeded);
    }

    [Fact]
    public void InvalidNamesAndExplicitOverridesFailDuringGraphConstruction()
    {
        var builder = new PipelineBuilder("Portable packages");
        foreach (var package in new[]
        {
            new PackageSpec("~~invalid~~"),
            new PackageSpec("curl", Apt: "Invalid.Deb"),
            new PackageSpec("curl", Dnf: "gpg-pubkey"),
            new PackageSpec("curl", WinGet: "missing-publisher")
        })
            Assert.Throws<ArgumentException>(() => builder.EnsurePackage(package));
        Assert.Empty(builder.Build().Body);
    }

    [Fact]
    public async Task LagPinsExactVersionsAtTheAgeBoundaryAndFreezesSelectionDuringConstruction()
    {
        PackageRelease[] aptReleases =
        [
            new("1:4.0-1", AsOf.AddDays(-1)),
            new("1:3.0-1", AsOf.AddDays(-3).AddTicks(1)),
            new(AptPin, AsOf.AddDays(-3)),
            new("1:1.0-1", AsOf.AddDays(-4))
        ];
        PackageRelease[] dnfReleases =
        [
            new("2:4.0-1.fc42", AsOf.AddDays(-3)),
            new(DnfPin, AsOf.AddDays(-3)),
            new("2:2.0-1.fc42", AsOf.AddDays(-4))
        ];
        PackageRelease[] winGetReleases =
        [
            new("4.0", AsOf.AddDays(-1)),
            new("3.0", AsOf.AddDays(-3).AddTicks(1)),
            new("2.0", AsOf.AddDays(-3))
        ];
        var lag = new PackageLag(VersionsBehind: 1, MinimumAge: TimeSpan.FromDays(3),
            Apt: aptReleases, Dnf: dnfReleases, AsOfUtc: AsOf, WinGet: winGetReleases);
        var pipeline = PipelineBuilder.Build("Portable packages", graph =>
            graph.EnsurePackage(new PackageSpec("httpd", Apt: "apache2", WinGet: "Apache.HTTPServer"), lag, Step));
        aptReleases[2] = new PackageRelease("1:1.0-2", AsOf.AddDays(-4));
        dnfReleases[1] = new PackageRelease("2:2.0-2.fc42", AsOf.AddDays(-4));
        winGetReleases[2] = new PackageRelease("1.0", AsOf.AddDays(-4));

        var apt = Native(graph => graph.EnsureAptPackage("apache2", version: AptPin));
        var dnf = Native(graph => graph.EnsureDnfPackage("httpd", version: DnfPin));
        var winGet = Native(graph => graph.EnsureWinGetPackage("Apache.HTTPServer", version: "2.0"));
        const string aptInitial = "apache2\tinstalled\t1:4.0-1\t\n";
        var aptFinal = $"apache2\tinstalled\t{AptPin}\t\n";
        var dnfInitial = Rpm("httpd", "2:4.0-1.fc42");
        var dnfFinal = Rpm("httpd", DnfPin);
        var events = new PlanEvents();
        var fixture = new PipelineFixture().WithTarget(Host("apt")).WithTarget(Host("dnf")).WithTarget(Host("winget")).WithEvents(events);
        ConfigureTransaction(fixture.Target("apt"), apt, Output(aptInitial), Output(aptFinal),
            Output(AptBefore + aptInitial + AptAfter + aptFinal));
        ConfigureTransaction(fixture.Target("dnf"), dnf, Output(DnfBefore + dnfInitial), Output(DnfBefore + dnfFinal),
            Output(DnfBefore + dnfInitial + DnfAfter + dnfFinal));
        const string winGetInitial = "Apache.HTTPServer\t1.0\t\n";
        const string winGetFinal = "Apache.HTTPServer\t2.0\t\n";
        ConfigureTransaction(fixture.Target("winget"), winGet, Output(WinGetBefore + winGetInitial),
            Output(WinGetBefore + winGetFinal), Output(WinGetBefore + winGetInitial + WinGetAfter + winGetFinal));

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertReconcile("apt", Step, Kind, true).AssertReconcile("dnf", Step, Kind, true);
        plan.AssertReconcile("winget", Step, Kind, true);
        Assert.Equal("APT packages requiring Present: apache2.",
            Assert.Single(plan.Steps, step => step.TargetId == "apt").Summary);
        Assert.Equal("DNF packages requiring Present: httpd.",
            Assert.Single(plan.Steps, step => step.TargetId == "dnf").Summary);
        AssertPortablePinDetails(plan, events);
        var winGetPlan = Assert.Single(plan.Steps, step => step.TargetId == "winget");
        Assert.Contains("Apache.HTTPServer=2.0", winGetPlan.ReconcileDetails);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertReconcile("apt", Step, Kind, true).AssertReconcile("dnf", Step, Kind, true)
            .AssertReconcile("winget", Step, Kind, true);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertReconcile("apt", Step, Kind, false).AssertReconcile("dnf", Step, Kind, false)
            .AssertReconcile("winget", Step, Kind, false);
    }

    [Theory]
    [InlineData(false, "Pending a prior operation.")]
    [InlineData(true, "Pending condition.")]
    public async Task DeferredLagReportsTheSelectedExactPinUnderACustomStepName(bool conditional, string reason)
    {
        var package = new PackageSpec("httpd", Apt: "apache2");
        var lag = new PackageLag(VersionsBehind: 1,
            Apt: [new("1:3.0-1"), new(AptPin)], Dnf: [new("2:4.0-1.fc42"), new(DnfPin)]);
        var pipeline = PipelineBuilder.Build("Portable packages", graph =>
        {
            var prior = graph.ExecWrite(new ShellCommand("prepare packages"));
            if (conditional)
                graph.When(graph.Compute(prior, result => result.ExitCode == 0),
                    body => body.EnsurePackage(package, lag, name: Step));
            else
                graph.EnsurePackage(package, lag, name: Step);
        });
        var events = new PlanEvents();
        var fixture = new PipelineFixture().WithTarget(Host("apt")).WithTarget(Host("dnf")).WithEvents(events);

        var plan = await fixture.PlanAsync(pipeline);

        plan.AssertSucceeded()
            .AssertStep("apt", Step, PlanDisposition.Deferred).AssertReconcile("apt", Step, Kind, null)
            .AssertStep("dnf", Step, PlanDisposition.Deferred).AssertReconcile("dnf", Step, Kind, null);
        Assert.All(plan.Steps.Where(step => step.Path[^1] == Step), step => Assert.Equal(reason, step.Summary));
        AssertPortablePinDetails(plan, events);
        Assert.Empty(fixture.Target("apt").Commands);
        Assert.Empty(fixture.Target("dnf").Commands);
    }

    [Theory]
    [InlineData("apt", false)]
    [InlineData("apt", true)]
    [InlineData("dnf", false)]
    [InlineData("dnf", true)]
    public async Task NativePlansPreserveBothExactPins(string manager, bool deferred)
    {
        var apt = manager == "apt";
        var provider = apt ? "APT" : "DNF";
        var pin = apt ? AptPin : DnfPin;
        var secondPin = apt ? "2.0-1" : "0:2.0-1";
        var versions = new Dictionary<string, string> { ["curl"] = pin, ["jq"] = secondPin };
        var pipeline = PipelineBuilder.Build("Native packages", graph =>
        {
            if (deferred)
                graph.ExecWrite(new ShellCommand("prepare packages"));
            if (apt)
                graph.EnsureAptPackages(versions, name: Step);
            else
                graph.EnsureDnfPackages(versions, name: Step);
        });
        var probe = Probe(Assert.Single(pipeline.Body.OfType<ReconcileNode>()));
        var snapshot = Output(apt ? "curl\tmissing\t\t\njq\tmissing\t\t\n" : DnfBefore);
        var events = new PlanEvents();
        var fixture = new PipelineFixture().WithTarget(Host(manager), target => target.WithCommandResponse(probe, snapshot))
            .WithEvents(events);

        var plan = await fixture.PlanAsync(pipeline);

        plan.AssertSucceeded().AssertStep(manager, Step, deferred ? PlanDisposition.Deferred : PlanDisposition.Change);
        var step = Assert.Single(plan.Steps, step => step.Path[^1] == Step);
        Assert.Equal(deferred ? "Pending a prior operation." : $"{provider} packages requiring Present: curl, jq.",
            step.Summary);
        AssertPinDetails(plan, events, (manager, ExactVersionDetails(provider, $"curl={pin}, jq={secondPin}")));
        if (deferred)
            Assert.Empty(fixture.Target(manager).Commands);
        else
            Assert.Equal(probe, Assert.Single(fixture.Target(manager).Commands).Script);
    }

    [Theory]
    [InlineData("apt", true)]
    [InlineData("dnf", true)]
    [InlineData("winget", true)]
    [InlineData("apt", false)]
    [InlineData("dnf", false)]
    [InlineData("winget", false)]
    public async Task InsufficientHistoryFailsBeforeProbing(string manager, bool byAge)
    {
        var lag = new PackageLag(Apt: [new("1.0-1", AsOf)], Dnf: [new("0:1.0-1", AsOf)],
            AsOfUtc: AsOf, WinGet: [new("1.0", AsOf)]);
        lag = byAge ? lag with { MinimumAge = TimeSpan.FromTicks(1) } : lag with { VersionsBehind = 1 };
        var pipeline = PipelineBuilder.Build("Portable packages", graph =>
            graph.EnsurePackage(new PackageSpec("curl", WinGet: "cURL.cURL"), lag, Step));
        var fixture = new PipelineFixture().WithTarget(Host(manager));

        var plan = await fixture.PlanAsync(pipeline);

        Assert.False(plan.Succeeded);
        var diagnostic = Assert.Single(plan.Diagnostics, diagnostic => diagnostic.Code == "RECONCILE_VARIANT");
        Assert.Contains("packageManager is 'apt' or 'dnf'", diagnostic.Message);
        Assert.Contains("each package has a valid name", diagnostic.Message);
        Assert.Contains("release history", diagnostic.Message);
        Assert.Empty(fixture.Target(manager).Commands);
    }

    [Theory]
    [InlineData("apt", "1.0-1", "curl\tinstalled\t1.0-1\t\n")]
    [InlineData("dnf", "0:1.0-1", DnfBefore + "installed\tcurl\t0:1.0-1\tx86_64\n")]
    public async Task VersionOffsetAloneAllowsUndatedReleasesAndProviderOnlyMappings(
        string manager, string version, string snapshot)
    {
        var apt = manager == "apt";
        var package = apt ? new PackageSpec(Apt: "curl") : new PackageSpec(Dnf: "curl");
        var lag = new PackageLag(VersionsBehind: 0, Apt: apt ? [new(version)] : null, Dnf: apt ? null : [new(version)]);
        var pipeline = PipelineBuilder.Build("Portable packages", graph => graph.EnsurePackage(package, lag, Step));
        var native = Native(graph => apt ? graph.EnsureAptPackage("curl", version: version) :
            graph.EnsureDnfPackage("curl", version: version));
        var fixture = new PipelineFixture().WithTarget(Host(manager), target =>
            target.WithCommandResponse(Probe(native), Output(snapshot)));

        var plan = await fixture.PlanAsync(pipeline);

        plan.AssertSucceeded().AssertReconcile(manager, Step, Kind, false);
        var step = Assert.Single(plan.Steps);
        var provider = apt ? "APT" : "DNF";
        Assert.Equal($"{provider} packages already match the desired state.", step.Summary);
        Assert.Equal(ExactVersionDetails(provider, $"curl={version}"), step.ReconcileDetails);
    }

    [Fact]
    public void InvalidLagInputsFailDuringGraphConstruction()
    {
        var builder = new PipelineBuilder("Portable packages");
        var package = new PackageSpec("curl");
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.EnsurePackage(package, new PackageLag(VersionsBehind: -1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.EnsurePackage(package, new PackageLag(MinimumAge: TimeSpan.FromTicks(-1))));
        foreach (var lag in new PackageLag[]
        {
            new(Apt: [new("1.0-1")]),
            new(0, Apt: [new("1.0-1"), new("1.0-1")]),
            new(0, Dnf: [new("1.0-1"), new("00:1.0-1")]),
            new(0, WinGet: [new("1.0"), new("1.0")]),
            new(1, Apt: [new("broken"), new("1.0-1")]),
            new(1, Dnf: [new("1.0"), new("1.0-1")]),
            new(1, WinGet: [new("invalid version"), new("1.0")]),
            new(MinimumAge: TimeSpan.Zero, Apt: [new("1.0-1")]),
            new(MinimumAge: TimeSpan.Zero, Dnf: [new("0:1.0-1", AsOf.ToOffset(TimeSpan.FromHours(1)))]),
            new(MinimumAge: TimeSpan.Zero, AsOfUtc: AsOf,
                Apt: [new("2.0-1", AsOf.AddDays(-2)), new("1.0-1", AsOf.AddDays(-1))]),
            new(MinimumAge: TimeSpan.Zero, AsOfUtc: AsOf,
                Dnf: [new("0:2.0-1", AsOf.AddDays(-2)), new("0:1.0-1", AsOf.AddDays(-1))]),
            new(0, AsOfUtc: AsOf.ToOffset(TimeSpan.FromHours(1)))
        })
            Assert.Throws<ArgumentException>(() => builder.EnsurePackage(package, lag));

        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("apt")]
    [InlineData("dnf")]
    public async Task PackageCommandsRunWithTheElevatedSessionIdentity(string manager)
    {
        var pipeline = PipelineBuilder.Build("Portable packages", graph => graph.ElevatedSession("Root", root =>
            root.EnsurePackage(new PackageSpec("curl"), name: Step)));
        var native = Native(graph => manager == "apt" ? graph.EnsureAptPackage("curl") : graph.EnsureDnfPackage("curl"));
        var before = Output(manager == "apt" ? "curl\tmissing\t\t\n" : DnfBefore);
        var after = Output(manager == "apt"
            ? AptBefore + before.StandardOutput + AptAfter + "curl\tinstalled\t1.0-1\t\n"
            : DnfBefore + DnfAfter + Rpm("curl", "0:1.0-1"));
        var apply = ApplyScript(native, before);
        var target = Host(manager);
        var transport = new InMemoryTargetTransport();
        var host = transport.AddHost(target);
        var calls = new ConcurrentQueue<(string Script, bool Elevated)>();
        host.ThrowOnUnhandledCommand = true;
        host.CommandHandler = (session, command, _) =>
        {
            calls.Enqueue((command.Script, session.Target.Elevate));
            return ValueTask.FromResult<CommandResult?>(command.Script == Probe(native) ? before :
                command.Script == apply ? after : null);
        };
        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));
        var result = await engine.ApplyAsync(new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [target] }));

        result.AssertSucceeded().AssertReconcile(manager, Step, Kind, true);
        Assert.Single(calls, call => call.Script == apply && call.Elevated);
        Assert.All(calls.Where(call => call.Script == Probe(native)), call => Assert.True(call.Elevated));
    }

    private static TargetHost Host(string manager) =>
        new(manager, manager, manager == "winget" ? TargetOs.Windows : TargetOs.Linux) { PackageManager = manager };
    private static CommandResult Output(string text) => new(0, text, "");
    private static string Rpm(string name, string version) => $"installed\t{name}\t{version}\tx86_64\n";

    private static string ExactVersionDetails(string provider, string versions) =>
        $"{provider} exact versions: {versions}. Applying exact versions may downgrade installed packages.";

    private static void AssertPortablePinDetails(PlanResult plan, PlanEvents events) =>
        AssertPinDetails(plan, events,
            ("apt", ExactVersionDetails("APT", $"apache2={AptPin}")),
            ("dnf", ExactVersionDetails("DNF", $"httpd={DnfPin}")));

    private static void AssertPinDetails(PlanResult plan, PlanEvents events, params (string Target, string Details)[] expected)
    {
        using var output = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(output)
        });
        console.Profile.Width = 512;
        var renderer = new SpectreRenderer(console);
        renderer.Render(plan, TimeSpan.Zero);
        var renderedPlan = output.ToString();
        output.GetStringBuilder().Clear();
        renderer.RenderApplyPreflight(plan, TimeSpan.Zero);
        var preflight = output.ToString();

        foreach (var (target, details) in expected)
        {
            var step = Assert.Single(plan.Steps, step => step.TargetId == target && step.Path[^1] == Step);
            var completed = Assert.Single(events, item => item.TargetId == target &&
                item.Kind == ExecutionEventKind.StepCompleted && item.Path[^1] == Step);
            Assert.Equal(details, step.ReconcileDetails);
            Assert.Equal(details, completed.ReconcileDetails);
            Assert.Equal(step.Summary, completed.Summary);
            Assert.Contains(details, renderedPlan);
            Assert.Contains(details, preflight);
        }
    }

    private sealed class PlanEvents : ConcurrentQueue<ExecutionEvent>, IProgress<ExecutionEvent>
    {
        public void Report(ExecutionEvent value) => Enqueue(value);
    }

    private static ReconcileNode Native(Func<PipelineBuilder, ValueRef<ChangeResult>> build) =>
        Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(PipelineBuilder.Build("Native packages", graph => build(graph)).Body));

    private static string Probe(ReconcileNode node) => (node.Probe.HasLinux ? node.Probe.Linux : node.Probe.Windows)!.Script;

    private static string ApplyScript(ReconcileNode node, CommandResult before) =>
        node.BuildApply(node.Evaluate(before, null!).State, null!).Script;

    private static string ConfigureTransaction(TargetFixture fixture, ReconcileNode node, CommandResult initial,
        CommandResult final, CommandResult transaction)
    {
        var apply = ApplyScript(node, initial);
        fixture.WithCommandResponses(Probe(node), initial, initial, initial, final)
            .WithCommandResponse(apply, transaction);
        return apply;
    }
}
