using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Modules.Windows;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class WindowsInstallerTests
{
    private const string Name = "Install test package";
    private const string Kind = "win-package";
    private const string ProductCode = "{C8FBEA5B-CF27-4DE9-A522-D36A41B9902B}";
    private static readonly WindowsInstaller Msi = new(@"C:\Installers\Example Package.msi") { ProductCode = ProductCode };
    private static readonly CommandResult Installed = new(0, "gantry.package=installed\r\n", "");
    private static readonly CommandResult Missing = new(0, "gantry.package=missing\r\n", "");
    private static readonly CommandResult Success = new(0, "gantry.package.exit=0\r\n", "");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlanOnlyProbesTheRegistry(bool installed)
    {
        var (pipeline, probe, apply) = Build(Msi);
        var fixture = Fixture(target => target.WithCommandResponse(probe.Script, installed ? Installed : Missing));
        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertReconcile("node", Name, Kind, !installed)
            .AssertStep("node", Name, installed ? PlanDisposition.NoChange : PlanDisposition.Change);
        Assert.Equal(installed ? "Package is installed." : "Package is missing.", Assert.Single(plan.Steps).Summary);
        Assert.Equal(probe.Script, Assert.Single(fixture.Target("node").Commands).Script);
        fixture.Target("node").AssertCommandInvoked(apply.Script, 0);
    }

    [Fact]
    public async Task ApplyReprobesAndSkipsAnAlreadyInstalledPackage()
    {
        var (pipeline, probe, apply) = Build(Msi, changed: false);
        var fixture = Fixture(target => target.WithCommandResponses(probe.Script, Missing, Installed));
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, false);
        fixture.Target("node").AssertCommandInvoked(probe.Script, 2);
        fixture.Target("node").AssertCommandInvoked(apply.Script, 0);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(3010, true)]
    [InlineData(42, false)]
    public async Task AcceptedExitCodeMapsChangedAndRebootRequired(int code, bool reboot)
    {
        var installer = code == 42 ? Msi with { AcceptedExitCodes = [42] } : Msi;
        var (pipeline, probe, apply) = Build(installer, changed: true, reboot: reboot);
        var fixture = Fixture(target => target.WithCommandResponse(probe.Script, Missing)
            .WithCommandResponse(apply.Script, new CommandResult(0, $"gantry.package.exit={code}\n", "")));
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, true);
        fixture.Target("node").AssertCommandInvoked(probe.Script, 2);
        fixture.Target("node").AssertCommandInvoked(apply.Script, 1);
    }

    [Fact]
    public async Task SecondApplyIsIdempotent()
    {
        var (pipeline, probe, apply) = Build(Msi);
        var fixture = Fixture(target => target.WithCommandResponses(probe.Script, Missing, Missing, Installed)
            .WithCommandResponse(apply.Script, Success));
        (await fixture.AssertIdempotentAsync(pipeline)).AssertReconcile("node", Name, Kind, false);
        fixture.Target("node").AssertCommandInvoked(probe.Script, 4);
        fixture.Target("node").AssertCommandInvoked(apply.Script, 1);
    }

    [Theory]
    [InlineData(1, "gantry.package=missing", "")]
    [InlineData(0, "gantry.package=missing", "access denied")]
    [InlineData(0, "", "")]
    [InlineData(0, "missing", "")]
    [InlineData(0, "gantry.package=missing\nextra", "")]
    [InlineData(0, " gantry.package=missing", "")]
    [InlineData(0, "gantry.package=missing\n\n", "")]
    public async Task FailedOrMalformedProbeDoesNotInstall(int exitCode, string stdout, string stderr)
    {
        var (pipeline, probe, apply) = Build(Msi);
        var fixture = Fixture(target => target.WithCommandResponse(probe.Script, new CommandResult(exitCode, stdout, stderr)));
        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
        Assert.False((await fixture.ApplyAsync(pipeline)).Succeeded);
        fixture.Target("node").AssertCommandInvoked(apply.Script, 0);
    }

    [Theory]
    [InlineData(1, "gantry.package.exit=0", "")]
    [InlineData(0, "gantry.package.exit=0", "unexpected failure")]
    [InlineData(0, "", "")]
    [InlineData(0, "gantry.package.exit=1603", "")]
    [InlineData(0, "gantry.package.exit=03010", "")]
    [InlineData(0, "gantry.package.exit=+0", "")]
    [InlineData(0, "gantry.package.exit=0\ninstaller output", "")]
    [InlineData(0, "gantry.package.exit=0\n\n", "")]
    public async Task FailedOrMalformedInstallerResultFailsApply(int exitCode, string stdout, string stderr)
    {
        var (pipeline, probe, apply) = Build(Msi);
        var fixture = Fixture(target => target.WithCommandResponse(probe.Script, Missing)
            .WithCommandResponse(apply.Script, new CommandResult(exitCode, stdout, stderr)));
        Assert.False((await fixture.ApplyAsync(pipeline)).Succeeded);
        fixture.Target("node").AssertCommandInvoked(apply.Script, 1);
    }

    [Fact]
    public async Task RejectsLinuxTargets()
    {
        var (pipeline, _, _) = Build(Msi);
        var fixture = new PipelineFixture().WithTarget(new TargetHost("linux", "linux", TargetOs.Linux));
        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
        Assert.Empty(fixture.Target("linux").Commands);
    }

    [Fact]
    public void ProbeUsesExactMachineRegistryKeyInBothViews()
    {
        var (_, probe, _) = Build(Msi with { ProductCode = ProductCode.ToLowerInvariant() });
        Assert.Contains($"$keyName = '{ProductCode}'", probe.Script);
        Assert.Contains("RegistryView]::Registry32", probe.Script);
        Assert.Contains("RegistryView]::Registry64", probe.Script);
        Assert.Contains("RegistryHive]::LocalMachine", probe.Script);
        Assert.Contains(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", probe.Script);
        Assert.Contains("OpenSubKey($keyName, $false)", probe.Script);
        Assert.Contains("$ErrorActionPreference = 'Stop'", probe.Script);
        Assert.DoesNotContain("Win32_Product", probe.Script);
        Assert.DoesNotContain("DisplayName", probe.Script);

        var (_, exeProbe, _) = Build(Exe() with { UninstallKeyName = "O'Brien’s[*]$name" });
        Assert.Contains("$keyName = 'O''Brien’’s[*]$name'", exeProbe.Script);
    }

    [Fact]
    public void MsiCommandHasSilentDefaultsAndDoesNotUseShellArgumentParsing()
    {
        var (_, _, apply) = Build(Msi);
        Assert.Contains("$executable = [IO.Path]::Combine([Environment]::SystemDirectory, 'msiexec.exe')", apply.Script);
        Assert.Contains("""$arguments = '"/i" "C:\Installers\Example Package.msi" "/quiet" "/norestart"'""", apply.Script);
        Assert.Contains("$start.UseShellExecute = $false", apply.Script);
        Assert.Contains("$start.Arguments = $arguments", apply.Script);
        Assert.Contains("CopyToAsync([IO.Stream]::Null)", apply.Script);
        Assert.Contains("@(0, 3010) -notcontains $installerExitCode", apply.Script);
        Assert.Contains("$global:LASTEXITCODE = 0", apply.Script);
        Assert.Contains("WaitForExit($timeoutSeconds * 1000)", apply.Script);
        Assert.Contains("$process.Kill()", apply.Script);
        Assert.Equal(TimeSpan.FromMinutes(32), apply.Timeout);
    }

    [Fact]
    public void QuotesNativeArgumentsAndPowerShellLiteralsIndependently()
    {
        var installer = Exe() with
        {
            Path = @"C:\Installers\Vendor's tools\setup.exe",
            SilentArguments = ["/silent", "", "a\"b", @"C:\trailing\", @"before\""quote", "O’Brien's $value; &"]
        };
        var (_, _, apply) = Build(installer);
        Assert.Contains(@"$path = 'C:\Installers\Vendor''s tools\setup.exe'", apply.Script);
        Assert.Contains("""$arguments = '"/silent" "" "a\"b" "C:\trailing\\" "before\\\"quote" "O’’Brien''s $value; &"'""",
            apply.Script);
    }

    [Fact]
    public void ScheduledModeRequiresExistingElevationAndBoundsTaskLifetime()
    {
        var (_, _, apply) = Build(Msi with { RunAsAdmin = true, Timeout = TimeSpan.FromSeconds(60) });
        Assert.Contains("IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)", apply.Script);
        Assert.Contains("RunAsAdmin requires an already elevated administrator session", apply.Script);
        Assert.Contains("$action.Path = $executable", apply.Script);
        Assert.Contains("$action.Arguments = $arguments", apply.Script);
        Assert.Contains("[Guid]::NewGuid()", apply.Script);
        Assert.Contains("RegisterTaskDefinition($taskName, $definition, 2,", apply.Script);
        Assert.Contains("'D:P(A;;GA;;;SY)(A;;GA;;;BA)'", apply.Script);
        Assert.Contains("$definition.Settings.ExecutionTimeLimit", apply.Script);
        Assert.Contains("$previousRun = $task.LastRunTime", apply.Script);
        Assert.Contains("$task.LastTaskResult -ne 0x41303", apply.Script);
        Assert.Contains("$current.LastRunTime -gt $previousRun", apply.Script);
        Assert.Contains("$current.GetInstances(0).Count -eq 0", apply.Script);
        Assert.Contains("$task.Stop(0)", apply.Script);
        Assert.Contains("$folder.DeleteTask($taskName, 0)", apply.Script);
        Assert.Contains("ReparsePoint", apply.Script);
        Assert.DoesNotContain("New-TemporaryFile", apply.Script);
        Assert.DoesNotContain("EncodedCommand", apply.Script);
        Assert.DoesNotContain("Invoke-Expression", apply.Script);
        Assert.Equal(TimeSpan.FromMinutes(3), apply.Timeout);
    }

    [Fact]
    public void BuildSnapshotsMutableArgumentAndCodeLists()
    {
        var arguments = new List<string> { "/quiet" };
        var codes = new List<int> { 0 };
        var pipeline = PipelineBuilder.Build("package", graph => graph.EnsurePackage(
            Msi with { SilentArguments = arguments, AcceptedExitCodes = codes }, Name));
        arguments[0] = "modified";
        codes[0] = 42;
        var node = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body));
        var apply = node.BuildApply(true, null!);
        Assert.Contains("\"/quiet\"", apply.Script);
        Assert.DoesNotContain("modified", apply.Script);
        Assert.Contains("@(0) -notcontains $installerExitCode", apply.Script);
        Assert.Throws<InvalidOperationException>(() => node.Result!(new CommandResult(0, "gantry.package.exit=42", "")));
        Assert.True(node.Result!(Success).Changed);
    }

    [Theory]
    [InlineData("setup.msi")]
    [InlineData("C:setup.msi")]
    [InlineData(@"\\server\share\setup.msi")]
    [InlineData(@"C:\dir\..\setup.msi")]
    [InlineData(@"C:\dir.\setup.msi")]
    [InlineData(@"C:\setup.msi:stream.exe")]
    [InlineData(@"C:\setup.ps1")]
    [InlineData(@"C:\set*.msi")]
    public void RejectsInvalidPaths(string path) => Assert.ThrowsAny<ArgumentException>(() => Build(Msi with { Path = path }));

    [Fact]
    public void ValidatesInstallerOptions()
    {
        Assert.Throws<ArgumentException>(() => Build(Msi with { ProductCode = null }));
        Assert.Throws<ArgumentException>(() => Build(Msi with { UninstallKeyName = "Example" }));
        Assert.Throws<ArgumentException>(() => Build(Msi with { ProductCode = "not a guid" }));
        Assert.Throws<ArgumentException>(() => Build(Msi with { ProductCode = Guid.Empty.ToString() }));
        Assert.Throws<ArgumentException>(() => Build(Exe() with { UninstallKeyName = @"nested\key" }));
        Assert.Throws<ArgumentException>(() => Build(Exe() with { UninstallKeyName = "" }));
        Assert.Throws<ArgumentException>(() => Build(Exe() with { SilentArguments = null }));
        Assert.Throws<ArgumentException>(() => Build(Exe() with { SilentArguments = [null!] }));
        Assert.Throws<ArgumentException>(() => Build(Exe() with { SilentArguments = ["\0"] }));
        Assert.Throws<ArgumentException>(() => Build(Msi with { AcceptedExitCodes = [] }));
        Assert.Throws<ArgumentException>(() => Build(Msi with { AcceptedExitCodes = [-1] }));
        Assert.Throws<ArgumentException>(() => Build(Msi with { AcceptedExitCodes = [0x41303] }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(Msi with { Timeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(Msi with { Timeout = TimeSpan.FromDays(2) }));
        Assert.Throws<ArgumentException>(() => Build(Exe() with { RunAsAdmin = true, SilentArguments = ["%TEMP%"] }));
        Assert.Throws<ArgumentException>(() => Build(Exe() with { RunAsAdmin = true, SilentArguments = ["$(Arg0)"] }));
    }

    private static WindowsInstaller Exe() =>
        new(@"C:\Installers\setup.exe") { UninstallKeyName = "Example", SilentArguments = ["/silent"] };

    private static (Pipeline Pipeline, ShellCommand Probe, ShellCommand Apply) Build(
        WindowsInstaller installer, bool? changed = null, bool reboot = false)
    {
        var pipeline = PipelineBuilder.Build("package", graph =>
        {
            var result = graph.EnsurePackage(installer, Name);
            if (changed.HasValue)
                graph.Assert(graph.Compute(result, value => value.Changed == changed.Value && value.RebootRequired == reboot));
        });
        var node = Assert.IsAssignableFrom<ReconcileNode>(pipeline.Body[0]);
        Assert.False(node.Probe.HasLinux);
        Assert.True(node.Probe.HasWindows);
        return (pipeline, node.Probe.Windows, node.BuildApply(true, null!));
    }

    private static PipelineFixture Fixture(Action<TargetFixture> configure) =>
        new PipelineFixture().WithTarget(new TargetHost("node", "node", TargetOs.Windows), configure);
}
