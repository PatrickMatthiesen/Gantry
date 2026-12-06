using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Modules.Windows;
using Gantry.Testing;
using Gantry.Transport.Ssh;
using Xunit;

namespace Gantry.Tests;

public sealed class WindowsFeatureTests
{
    private const string Name = "Ensure feature";
    private const string Kind = "win-feature";

    [Theory]
    [InlineData(WindowsFeatureBackend.ServerManager, true, true)]
    [InlineData(WindowsFeatureBackend.ServerManager, true, false)]
    [InlineData(WindowsFeatureBackend.ServerManager, false, true)]
    [InlineData(WindowsFeatureBackend.ServerManager, false, false)]
    [InlineData(WindowsFeatureBackend.Dism, true, true)]
    [InlineData(WindowsFeatureBackend.Dism, true, false)]
    [InlineData(WindowsFeatureBackend.Dism, false, true)]
    [InlineData(WindowsFeatureBackend.Dism, false, false)]
    public async Task PlanAndApplyReconcileDesiredState(WindowsFeatureBackend backend, bool desired, bool installed)
    {
        var feature = new WindowsFeature("Web-Server", desired) { Backend = backend };
        var changed = desired != installed;
        var pipeline = Build(feature, new ChangeResult(changed));
        var (probe, mutation) = Commands(pipeline, feature);
        var current = State(installed);
        var fixture = Fixture(target => target.WithCommandResponse(probe, current)
            .WithCommandResponse(mutation, Success("changed")));

        var plan = await fixture.PlanAsync(pipeline);

        plan.AssertSucceeded()
            .AssertStep("windows", Name, changed ? PlanDisposition.Change : PlanDisposition.NoChange)
            .AssertReconcile("windows", Name, Kind, changed);
        Assert.Equal(changed
                ? desired ? "Feature is uninstalled. Install feature." : "Feature is installed. Uninstall feature."
                : installed ? "Feature is installed." : "Feature is uninstalled.",
            Assert.Single(plan.Steps, step => step.Path[^1] == Name).Summary);
        Assert.Equal(probe, Assert.Single(fixture.Target("windows").Commands).Script);

        var apply = await fixture.ApplyAsync(pipeline);

        apply.AssertSucceeded().AssertReconcile("windows", Name, Kind, changed)
            .AssertStep("windows", Name, changed ? StepOutcome.Changed : StepOutcome.Unchanged);
        fixture.Target("windows").AssertCommandInvoked(probe, 3);
        fixture.Target("windows").AssertCommandInvoked(mutation, changed ? 1 : 0);
    }

    [Theory]
    [InlineData(WindowsFeatureBackend.ServerManager)]
    [InlineData(WindowsFeatureBackend.Dism)]
    public async Task ApplyProbesAgainAndSkipsConvergedFeature(WindowsFeatureBackend backend)
    {
        var feature = new WindowsFeature("Web-Server") { Backend = backend };
        var pipeline = Build(feature, new ChangeResult(false));
        var (probe, mutation) = Commands(pipeline, feature);
        var fixture = Fixture(target => target.WithCommandResponses(probe, State(false), State(true)));

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("windows", Name, Kind, false);
        fixture.Target("windows").AssertCommandInvoked(probe, 2);
        fixture.Target("windows").AssertCommandInvoked(mutation, 0);
    }

    [Theory]
    [InlineData(WindowsFeatureBackend.ServerManager)]
    [InlineData(WindowsFeatureBackend.Dism)]
    public async Task ChangedFeatureIsIdempotentAfterConvergence(WindowsFeatureBackend backend)
    {
        var feature = new WindowsFeature("Web-Server") { Backend = backend };
        var pipeline = Build(feature);
        var (probe, mutation) = Commands(pipeline, feature);
        var fixture = Fixture(target => target.WithCommandResponses(probe, State(false), State(false), State(true))
            .WithCommandResponse(mutation, Success("changed")));

        (await fixture.AssertIdempotentAsync(pipeline)).AssertReconcile("windows", Name, Kind, false);
        fixture.Target("windows").AssertCommandInvoked(mutation, 1);
    }

    [Theory]
    [InlineData(WindowsFeatureBackend.ServerManager, "changed", true, false)]
    [InlineData(WindowsFeatureBackend.ServerManager, "changed reboot-required", true, true)]
    [InlineData(WindowsFeatureBackend.ServerManager, "unchanged", false, false)]
    [InlineData(WindowsFeatureBackend.ServerManager, "unchanged reboot-required", false, true)]
    [InlineData(WindowsFeatureBackend.Dism, "changed", true, false)]
    [InlineData(WindowsFeatureBackend.Dism, "changed reboot-required", true, true)]
    public async Task ApplyReturnsActualChangeAndRebootSignals(WindowsFeatureBackend backend, string response, bool changed, bool reboot)
    {
        var feature = new WindowsFeature("Web-Server") { Backend = backend };
        var pipeline = Build(feature, new ChangeResult(changed) { RebootRequired = reboot });
        var (probe, mutation) = Commands(pipeline, feature);
        var fixture = Fixture(target => target.WithCommandResponse(probe, State(false))
            .WithCommandResponse(mutation, Success(response)));

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("windows", Name, Kind, changed);
        Assert.Equal(new[] { probe, probe, mutation }, fixture.Target("windows").Commands.Select(command => command.Script));
    }

    [Theory]
    [InlineData(1, "", "Access denied")]
    [InlineData(1, "uninstalled", "Feature name is unknown")]
    [InlineData(0, "", "")]
    [InlineData(0, "unknown", "")]
    [InlineData(0, "pending", "")]
    [InlineData(0, "installed\nuninstalled", "")]
    [InlineData(0, "uninstalled", "Unexpected error")]
    [InlineData(0, " uninstalled ", "")]
    [InlineData(0, "uninstalled\n\n", "")]
    public async Task InvalidProbeFailsRatherThanInstalling(int code, string output, string error)
    {
        foreach (var backend in Enum.GetValues<WindowsFeatureBackend>())
        {
            var feature = new WindowsFeature("Web-Server") { Backend = backend };
            var pipeline = Build(feature);
            var (probe, mutation) = Commands(pipeline, feature);
            var fixture = Fixture(target => target.WithCommandResponse(probe, new CommandResult(code, output, error)));

            Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
            Assert.False((await fixture.ApplyAsync(pipeline)).Succeeded);
            fixture.Target("windows").AssertCommandInvoked(mutation, 0);
        }
    }

    [Theory]
    [InlineData(1, "", "Installation failed")]
    [InlineData(3010, "changed reboot-required", "")]
    [InlineData(0, "", "")]
    [InlineData(0, "changed\nchanged", "")]
    [InlineData(0, "changed\n\n", "")]
    [InlineData(0, "changed reboot-required", "Unexpected error")]
    [InlineData(0, "unknown", "")]
    public async Task InvalidMutationFailsRatherThanReportingSuccess(int code, string output, string error)
    {
        foreach (var backend in Enum.GetValues<WindowsFeatureBackend>())
        {
            var feature = new WindowsFeature("Web-Server") { Backend = backend };
            var pipeline = Build(feature);
            var (probe, mutation) = Commands(pipeline, feature);
            var fixture = Fixture(target => target.WithCommandResponse(probe, State(false))
                .WithCommandResponse(mutation, new CommandResult(code, output, error)));

            var apply = await fixture.ApplyAsync(pipeline);
            Assert.False(apply.Succeeded);
            apply.AssertStep("windows", Name, StepOutcome.Failed);
            fixture.Target("windows").AssertCommandInvoked(mutation, 1);
        }
    }

    [Fact]
    public async Task WindowsOnlyProfileAndDefaultName()
    {
        var pipeline = PipelineBuilder.Build("feature", graph =>
            graph.EnsureWindowsFeature(new WindowsFeature("Web-Server")));
        var node = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body));
        Assert.Equal("Ensure Windows feature Web-Server installed", node.Name);
        Assert.True(node.Probe.HasWindows);
        Assert.False(node.Probe.HasLinux);
        var fixture = new PipelineFixture().WithTarget(new TargetHost("linux", "linux", TargetOs.Linux));

        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
        Assert.Empty(fixture.Target("linux").Commands);
    }

    [Fact]
    public void ServerManagerCommandsUseExactNameAndInstallOptionsWithoutRestart()
    {
        var feature = new WindowsFeature("Web-'example’") {
            IncludeManagementTools = true,
            IncludeAllSubFeature = true,
            Source = @"\\server\share\O'Brien’s $($name)"
        };
        var (probe, mutation) = Commands(Build(feature), feature);

        Assert.Contains("Get-WindowsFeature -Name 'Web-''example’’' -ErrorAction Stop", probe);
        Assert.Contains("$feature.Count -ne 1", probe);
        Assert.Contains("$feature[0].Name -ne 'Web-''example’’'", probe);
        Assert.Contains("'Available' { 'uninstalled' }", probe);
        Assert.Contains("'Removed' { 'uninstalled' }", probe);
        Assert.Contains(@"Install-WindowsFeature -Name 'Web-''example’’' -IncludeManagementTools -IncludeAllSubFeature -Source '\\server\share\O''Brien’’s $($name)'", mutation);
        Assert.Contains("-Confirm:$false -ErrorAction Stop", mutation);
        Assert.Contains("$result[0].Success -isnot [bool]", mutation);
        Assert.Contains("SuccessRestartRequired", mutation);
        Assert.Contains("NoChangeNeeded", mutation);
        Assert.DoesNotContain(" -Restart", mutation);
        Assert.DoesNotContain("Restart-Computer", mutation);

        feature = feature with { Installed = false, Source = null, IncludeAllSubFeature = false };
        (_, mutation) = Commands(Build(feature), feature);
        Assert.Contains("Uninstall-WindowsFeature -Name 'Web-''example’’' -IncludeManagementTools", mutation);
        Assert.DoesNotContain(" -IncludeAllSubFeature", mutation);
        Assert.DoesNotContain(" -Source", mutation);
        Assert.DoesNotContain(" -Restart", mutation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DismCommandsUseOptionalFeatureCmdletsWithoutAutomaticRestart(bool installed)
    {
        var feature = new WindowsFeature("NetFx3", installed)
        {
            Backend = WindowsFeatureBackend.Dism,
            Source = installed ? @"C:\O'Brien\sxs" : null
        };
        var (probe, mutation) = Commands(Build(feature), feature);

        Assert.Contains("Get-WindowsOptionalFeature -Online -FeatureName 'NetFx3' -ErrorAction Stop", probe);
        Assert.Contains("'DisabledWithPayloadRemoved' { 'uninstalled' }", probe);
        Assert.Contains("'EnablePending' { throw", probe);
        Assert.Contains("'DisablePending' { throw", probe);
        Assert.Contains(installed
            ? @"Enable-WindowsOptionalFeature -Online -FeatureName 'NetFx3' -Source 'C:\O''Brien\sxs' -NoRestart"
            : "Disable-WindowsOptionalFeature -Online -FeatureName 'NetFx3' -NoRestart", mutation);
        Assert.Contains("$result[0].RestartNeeded -isnot [bool]", mutation);
        Assert.DoesNotContain(" -IncludeManagementTools", mutation);
        Assert.DoesNotContain(" -IncludeAllSubFeature", mutation);
        Assert.DoesNotContain("Get-WindowsFeature", probe);
        Assert.DoesNotContain("Restart-Computer", mutation);
    }

    [Theory]
    [InlineData(WindowsFeatureBackend.ServerManager, true)]
    [InlineData(WindowsFeatureBackend.ServerManager, false)]
    [InlineData(WindowsFeatureBackend.Dism, true)]
    [InlineData(WindowsFeatureBackend.Dism, false)]
    public async Task GeneratedProbeAndMutationScriptsParseInPowerShell(WindowsFeatureBackend backend, bool installed)
    {
        if (!PowerShellAvailable())
            return;

        var feature = new WindowsFeature("Feature-O'Brien’s", installed)
        {
            Backend = backend,
            Source = installed ? @"\\server\share\O'Brien’s $($name)" : null,
            IncludeManagementTools = backend == WindowsFeatureBackend.ServerManager,
            IncludeAllSubFeature = backend == WindowsFeatureBackend.ServerManager && installed
        };
        var (probe, mutation) = Commands(Build(feature), feature);
        await using var shell = TransportFileRegressionTests.StartShell(ShellKind.Pwsh);

        foreach (var script in new[] { probe, mutation })
        {
            var result = await shell.ExecuteAsync(new ShellCommand(
                $"[void][scriptblock]::Create({ShellProtocol.QuotePowerShell(script)})"));
            Assert.Equal(0, result.ExitCode);
            Assert.Empty(result.StandardError);
        }
    }

    [Theory]
    [InlineData("Success", "Yes", true, true)]
    [InlineData("Success", "No", true, false)]
    [InlineData("Success", "Maybe", true, true)]
    [InlineData("SuccessRestartRequired", "No", true, true)]
    [InlineData("NoChangeNeeded", "No", false, false)]
    [InlineData("NoChangeNeeded", "Maybe", false, true)]
    public async Task ServerManagerMutationMapsMockedCmdletResult(string code, string restart, bool changed, bool reboot)
    {
        if (!PowerShellAvailable())
            return;

        var mockCmdlets = $$"""
            function Install-WindowsFeature {
                [CmdletBinding(SupportsShouldProcess)]
                param([string]$Name)
                [pscustomobject]@{ Success = $true; ExitCode = '{{code}}'; RestartNeeded = '{{restart}}' }
            }
            function Uninstall-WindowsFeature {
                [CmdletBinding(SupportsShouldProcess)]
                param([string]$Name)
                [pscustomobject]@{ Success = $true; ExitCode = '{{code}}'; RestartNeeded = '{{restart}}' }
            }

            """;
        await using var shell = TransportFileRegressionTests.StartShell(ShellKind.Pwsh);

        foreach (var installed in new[] { true, false })
        {
            var feature = new WindowsFeature("Gantry-Test-Feature", installed);
            var pipeline = Build(feature);
            var (_, mutation) = Commands(pipeline, feature);
            var result = await shell.ExecuteAsync(new ShellCommand(mockCmdlets + mutation));

            Assert.Equal(0, result.ExitCode);
            Assert.Empty(result.StandardError);
            var node = Assert.IsAssignableFrom<ReconcileNode>(pipeline.Body[0]);
            Assert.Equal(new ChangeResult(changed) { RebootRequired = reboot }, node.Result!(result));
        }
    }

    [Theory]
    [InlineData(WindowsFeatureBackend.ServerManager, true)]
    [InlineData(WindowsFeatureBackend.ServerManager, false)]
    [InlineData(WindowsFeatureBackend.Dism, true)]
    [InlineData(WindowsFeatureBackend.Dism, false)]
    public void OnlyMutationUsesFeatureTimeout(WindowsFeatureBackend backend, bool installed)
    {
        var feature = new WindowsFeature("x", installed) { Backend = backend };
        Assert.Equal(TimeSpan.FromMinutes(30), feature.Timeout);

        foreach (var spec in new[] { feature, feature with { Timeout = TimeSpan.FromMinutes(42) },
                     feature with { Timeout = TimeSpan.FromTicks(1) }, feature with { Timeout = TimeSpan.FromDays(1) } })
        {
            var node = Assert.IsAssignableFrom<ReconcileNode>(Build(spec).Body[0]);
            Assert.Null(node.Probe.Windows.Timeout);
            var values = new NoValues();
            var plan = node.Evaluate(State(!installed), values);
            Assert.True(plan.Changed);
            Assert.Equal(spec.Timeout, node.BuildApply(plan.State, values).Timeout);
        }
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(0L)]
    [InlineData(TimeSpan.TicksPerDay + 1)]
    public void RejectsInvalidTimeout(long ticks) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(new WindowsFeature("x") { Timeout = TimeSpan.FromTicks(ticks) }));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(" Web-Server")]
    [InlineData("Web-Server ")]
    [InlineData("Web-*")]
    [InlineData("Web-?")]
    [InlineData("Web-[a]")]
    [InlineData("Web-Server\n")]
    [InlineData("Web-Server\0")]
    public void RejectsMalformedFeatureName(string? name) =>
        Assert.ThrowsAny<ArgumentException>(() => Build(new WindowsFeature(name!)));

    [Fact]
    public void RejectsIncompatibleOptions()
    {
        Assert.ThrowsAny<ArgumentException>(() => Build(new WindowsFeature("x", false) { IncludeAllSubFeature = true }));
        Assert.ThrowsAny<ArgumentException>(() => Build(new WindowsFeature("x", false) { Source = "source" }));
        Assert.ThrowsAny<ArgumentException>(() => Build(new WindowsFeature("x") { Source = " " }));
        Assert.ThrowsAny<ArgumentException>(() => Build(new WindowsFeature("x") { Source = "source\n" }));
        Assert.ThrowsAny<ArgumentException>(() => Build(new WindowsFeature("x") { Backend = (WindowsFeatureBackend)99 }));
        Assert.ThrowsAny<ArgumentException>(() => Build(new WindowsFeature("x") { Backend = WindowsFeatureBackend.Dism, IncludeAllSubFeature = true }));
        Assert.ThrowsAny<ArgumentException>(() => Build(new WindowsFeature("x") { Backend = WindowsFeatureBackend.Dism, IncludeManagementTools = true }));
        Assert.ThrowsAny<ArgumentException>(() => Build(new WindowsFeature("x", false) { Backend = WindowsFeatureBackend.Dism, IncludeManagementTools = true }));
    }

    private static Pipeline Build(WindowsFeature feature, ChangeResult? expected = null) =>
        PipelineBuilder.Build("feature", graph =>
        {
            var result = graph.EnsureWindowsFeature(feature, Name);
            if (expected is not null)
                graph.Assert(graph.Compute(result, value => value == expected));
        });

    private static (string Probe, string Mutation) Commands(Pipeline pipeline, WindowsFeature feature)
    {
        var node = Assert.IsAssignableFrom<ReconcileNode>(pipeline.Body[0]);
        var values = new NoValues();
        var plan = node.Evaluate(State(!feature.Installed), values);
        Assert.True(plan.Changed);
        return (node.Probe.Windows.Script, node.BuildApply(plan.State, values).Script);
    }

    private static PipelineFixture Fixture(Action<TargetFixture> configure) =>
        new PipelineFixture().WithTarget(new TargetHost("windows", "windows", TargetOs.Windows), configure);

    private static CommandResult State(bool installed) => Success(installed ? "installed" : "uninstalled");

    private static CommandResult Success(string output) => new(0, output + "\r\n", "");

    private static bool PowerShellAvailable() => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Any(directory => File.Exists(Path.Combine(directory, OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh")));

    private sealed class NoValues : IValueReader
    {
        public T Read<T>(ValueRef<T> reference) => throw new InvalidOperationException("Unexpected value dependency.");
    }
}
