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
        Assert.Equal(installed ? "Package is installed." : "Package was missing.", Assert.Single(plan.Steps).Summary);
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
    [InlineData(0, false, false, false)]
    [InlineData(3010, false, false, true)]
    [InlineData(1641, false, false, false)]
    [InlineData(42, true, false, true)]
    [InlineData(42, true, true, true)]
    [InlineData(3010, true, true, false)]
    public async Task AcceptedExitCodeMapsChangedAndRebootRequired(int code, bool custom, bool runAsAdmin, bool reboot)
    {
        var installer = Msi with
        {
            RunAsAdmin = runAsAdmin,
            AcceptedExitCodes = [0, 3010, 1641, 42],
            RebootRequiredExitCodes = custom ? [42] : Msi.RebootRequiredExitCodes
        };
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

    [Theory]
    [InlineData(65536, false)]
    [InlineData(65537, true)]
    public async Task ReservedInstallerFailureCodesAreReported(int exitCode, bool acceptZero)
    {
        var (pipeline, probe, apply) = Build(acceptZero ? Msi : Msi with { AcceptedExitCodes = [42] });
        var fixture = Fixture(target => target.WithCommandResponse(probe.Script, Missing)
            .WithCommandResponse(apply.Script, new CommandResult(exitCode, "", "")));
        var result = await fixture.ApplyAsync(pipeline);
        Assert.False(result.Succeeded);
        result.AssertReconcile("node", Name, Kind, null);
        var diagnostic = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Code == "RECONCILE_APPLY_FAILED");
        Assert.Contains($"Exit code: {exitCode}.", diagnostic.Message);
        fixture.Target("node").AssertCommandInvoked(apply.Script, 1);
    }

    [Fact]
    public async Task RejectedNonzeroInstallerExitCodeIsReportedWithoutInstallerOutput()
    {
        var (pipeline, probe, apply) = Build(Msi);
        var fixture = Fixture(target => target.WithCommandResponse(probe.Script, Missing)
            .WithCommandResponse(apply.Script, new CommandResult(1603, "", "vendor-specific output")));
        var result = await fixture.ApplyAsync(pipeline);
        Assert.False(result.Succeeded);
        var diagnostic = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Code == "RECONCILE_APPLY_FAILED");
        Assert.Contains("Exit code: 1603.", diagnostic.Message);
        Assert.DoesNotContain("vendor-specific output", diagnostic.Message);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ApplyReusesTheExactRegistryProbeAndSuppressesExtraneousStreams(bool runAsAdmin)
    {
        var (_, probe, apply) = Build(Msi with { RunAsAdmin = runAsAdmin });
        Assert.Contains(RegistryProbeBody(probe), apply.Script);
        Assert.Contains("if (@(3010) -notcontains $installerExitCode)", apply.Script);
        Assert.Contains("if (-not $installed) { $global:LASTEXITCODE = 65537; return }", apply.Script);
        Assert.Contains("if ($installerExitCode -eq 0) { $global:LASTEXITCODE = 65536; return }", apply.Script);
        foreach (var script in new[] { probe.Script, apply.Script })
        {
            foreach (var stream in new[] { "Warning", "Progress", "Information", "Verbose", "Debug" })
                Assert.Contains($"${stream}Preference = 'SilentlyContinue'", script);
            Assert.Contains("$WhatIfPreference = $false", script);
            Assert.Contains("$ConfirmPreference = 'None'", script);
        }
    }

    [Theory]
    [InlineData(0, true, true, false, 0, "gantry.package.exit=0")]
    [InlineData(0, false, true, false, 65537, "")]
    [InlineData(3010, false, true, false, 0, "gantry.package.exit=3010")]
    [InlineData(42, false, true, false, 42, "")]
    [InlineData(42, false, false, false, 0, "gantry.package.exit=42")]
    [InlineData(42, false, false, true, 0, "gantry.package.exit=42")]
    [InlineData(3010, false, false, true, 65537, "")]
    [InlineData(0, true, false, false, 65536, "")]
    [InlineData(1603, true, true, false, 1603, "")]
    [InlineData(65536, true, true, false, 65538, "")]
    [InlineData(65537, true, true, false, 65538, "")]
    public async Task ApplyStatusProtocolWithMockedInstallerAndRegistry(int installerExitCode, bool installed,
        bool useDefaultCodes, bool runAsAdmin, int expectedExitCode, string expectedOutput)
    {
        if (!PowerShellAvailable())
            return;

        var installer = Msi with { RunAsAdmin = runAsAdmin };
        if (!useDefaultCodes)
            installer = installer with { AcceptedExitCodes = [42, 3010], RebootRequiredExitCodes = [42] };
        else if (installerExitCode == 42)
            installer = installer with { RebootRequiredExitCodes = [42] };
        var (_, probe, apply) = Build(installer);
        // Exercise the actual status script through the persistent shell protocol, replacing only the
        // Windows-specific installer and registry operations with deterministic test values.
        var registryProbe = RegistryProbeBody(probe);
        var prefix = apply.Script[..apply.Script.IndexOf("$path =", StringComparison.Ordinal)];
        var outcome = apply.Script[apply.Script.IndexOf("if (@(", StringComparison.Ordinal)..]
            .Replace(registryProbe, installed ? "$installed = $true" : "$installed = $false", StringComparison.Ordinal);
        await using var shell = TransportFileRegressionTests.StartShell(ShellKind.Pwsh);
        var result = await shell.ExecuteAsync(apply with { Script = prefix + $"$installerExitCode = {installerExitCode}\n" + outcome });
        Assert.Equal(expectedExitCode, result.ExitCode);
        Assert.Equal(expectedOutput, result.StandardOutput.TrimEnd('\r', '\n'));
        Assert.Empty(result.StandardError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneratedApplyScriptParsesInPowerShell(bool runAsAdmin)
    {
        if (!PowerShellAvailable())
            return;

        var (_, _, apply) = Build(Msi with { RunAsAdmin = runAsAdmin });
        await using var shell = TransportFileRegressionTests.StartShell(ShellKind.Pwsh);
        var scriptLiteral = apply.Script.Replace("'", "''", StringComparison.Ordinal);
        var result = await shell.ExecuteAsync(new ShellCommand($"[void][scriptblock]::Create('{scriptLiteral}')"));
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.StandardError);
    }

    [Fact]
    public void MsiCommandHasSilentDefaultsAndDoesNotUseShellArgumentParsing()
    {
        var (_, _, apply) = Build(Msi);
        Assert.Contains("$executable = [IO.Path]::Combine([Environment]::SystemDirectory, 'msiexec.exe')", apply.Script);
        Assert.Contains("""$arguments = '/i "C:\Installers\Example Package.msi" /quiet /norestart'""", apply.Script);
        Assert.Contains("$start.UseShellExecute = $false", apply.Script);
        Assert.Contains("$start.Arguments = $arguments", apply.Script);
        Assert.Contains("CopyToAsync([IO.Stream]::Null)", apply.Script);
        Assert.Contains("@(0, 3010) -notcontains $installerExitCode", apply.Script);
        Assert.Contains("$global:LASTEXITCODE = 0", apply.Script);
        Assert.Contains("WaitForExit($timeoutSeconds * 1000)", apply.Script);
        Assert.Contains("$global:LASTEXITCODE = $installerExitCode", apply.Script);
        Assert.Contains("$start.RedirectStandardInput = $true", apply.Script);
        Assert.Contains("$process.StandardInput.Close()", apply.Script);
        Assert.Contains("$process.Kill($true)", apply.Script);
        Assert.Contains("$process.Kill()", apply.Script);
        Assert.Contains("WaitForExit(5000)", apply.Script);
        Assert.Equal(TimeSpan.FromMinutes(32), apply.Timeout);
    }

    [Fact]
    public void MsiPropertiesUseMsiQuotingAndRetainQuietAndNoRestart()
    {
        var (_, _, apply) = Build(Msi with
        {
            SilentArguments = ["INSTALLDIR=C:\\Program Files\\Vendor", "TARGETDIR=C:\\Vendor\\", "ALLUSERS=1", "EMPTY=", "LABEL=O'Brien", "/QN", "/NORESTART"]
        });
        Assert.Contains("""$arguments = '/i "C:\Installers\Example Package.msi" /quiet /norestart INSTALLDIR="C:\Program Files\Vendor" TARGETDIR=C:\Vendor\ ALLUSERS=1 EMPTY="" LABEL=O''Brien'""", apply.Script);
        var (_, _, emptyApply) = Build(Msi with { SilentArguments = [] });
        Assert.Equal(Build(Msi).Apply.Script, emptyApply.Script);
    }

    [Theory]
    [InlineData("/passive")]
    [InlineData("/qb")]
    [InlineData("/qf")]
    [InlineData("/promptrestart")]
    [InlineData("/forcerestart")]
    [InlineData("REBOOT=Force")]
    [InlineData("REBOOTPROMPT=S")]
    [InlineData("/x")]
    [InlineData("PROPERTY=\"prequoted\"")]
    [InlineData("PROPERTY =value")]
    [InlineData("private=value")]
    public void RejectsUnsupportedOrConflictingMsiArguments(string argument) =>
        Assert.Throws<ArgumentException>(() => Build(Msi with { SilentArguments = [argument] }));

    [Fact]
    public void RejectsMsiPropertyWithWhitespaceAndTrailingBackslash()
    {
        var exception = Assert.Throws<ArgumentException>(() => Build(Msi with
            { SilentArguments = [@"INSTALLDIR=C:\Program Files\Vendor\"] }));
        Assert.Contains("must not end in a backslash", exception.Message);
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
        Assert.Contains("""$arguments = '/silent "" "a\"b" C:\trailing\ "before\\\"quote" "O’’Brien''s $value; &"'""",
            apply.Script);
    }

    [Fact]
    public void ScheduledModeRequiresExistingElevationAndBoundsTaskLifetime()
    {
        var (_, _, apply) = Build(Msi with { RunAsAdmin = true, Timeout = TimeSpan.FromSeconds(60) });
        Assert.Contains("IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)", apply.Script);
        Assert.Contains("RunAsAdmin requires an already elevated administrator session", apply.Script);
        Assert.Contains("$action.Path = $executable", apply.Script);
        Assert.Contains("""$action.Path = '"' + $executable + '"'""", apply.Script);
        Assert.Contains("$action.Arguments = $arguments", apply.Script);
        Assert.Contains("[Guid]::NewGuid()", apply.Script);
        Assert.Contains("RegisterTaskDefinition($taskName, $definition, 2,", apply.Script);
        Assert.Contains("'D:P(A;;GA;;;SY)(A;;GA;;;BA)'", apply.Script);
        Assert.Contains("$definition.Settings.ExecutionTimeLimit", apply.Script);
        Assert.Contains("$definition.Settings.AllowDemandStart = $false", apply.Script);
        Assert.Contains("$definition.Settings.StartWhenAvailable = $false", apply.Script);
        Assert.Contains("$definition.Settings.AllowHardTerminate = $true", apply.Script);
        Assert.Contains("$definition.Settings.DeleteExpiredTaskAfter", apply.Script);
        Assert.Contains("$definition.Triggers.Create(1)", apply.Script);
        Assert.Contains("$trigger.StartBoundary", apply.Script);
        Assert.Contains("$trigger.EndBoundary", apply.Script);
        Assert.Contains("$trigger.ExecutionTimeLimit = $definition.Settings.ExecutionTimeLimit", apply.Script);
        Assert.Contains("$current.LastTaskResult -ne 0x41303", apply.Script);
        Assert.Contains("$current.LastRunTime -ge $startBoundary.LocalDateTime.AddSeconds(-1)", apply.Script);
        Assert.Contains("$current.GetInstances(0).Count -eq 0", apply.Script);
        Assert.DoesNotContain("$task.Run(", apply.Script);
        Assert.Contains("$task.Enabled = $false", apply.Script);
        Assert.Contains("$task.Stop(0)", apply.Script);
        Assert.Contains("$folder.DeleteTask($taskName, 0)", apply.Script);
        Assert.Contains("ReparsePoint", apply.Script);
        Assert.DoesNotContain("New-TemporaryFile", apply.Script);
        Assert.DoesNotContain("EncodedCommand", apply.Script);
        Assert.DoesNotContain("Invoke-Expression", apply.Script);
        Assert.Equal(TimeSpan.FromMinutes(3), apply.Timeout);
    }

    [Theory]
    [InlineData(@"C:\Installers\Example Vendor\setup.exe", "\"C:\\Installers\\Example Vendor\\setup.exe\"")]
    [InlineData(@"C:\Installers\setup.exe", @"C:\Installers\setup.exe")]
    public async Task ScheduledExeActionQuotesOnlyPathsWithWhitespace(string path, string expectedPath)
    {
        var (_, _, apply) = Build(Exe() with { Path = path, RunAsAdmin = true });
        Assert.Contains($"$path = '{path}'", apply.Script);
        Assert.Contains("$executable = $path", apply.Script);
        if (!PowerShellAvailable())
            return;

        var assignment = apply.Script[apply.Script.IndexOf("if ($executable -match", StringComparison.Ordinal)..
            apply.Script.IndexOf("$action.Arguments =", StringComparison.Ordinal)];
        await using var shell = TransportFileRegressionTests.StartShell(ShellKind.Pwsh);
        // Exercise the generated action assignment without registering or running any task.
        var result = await shell.ExecuteAsync(new ShellCommand($"$executable = '{path}'\n$action = [pscustomobject]@{{ Path = '' }}\n{assignment}\n$action.Path"));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expectedPath, result.StandardOutput.TrimEnd('\r', '\n'));
        Assert.Empty(result.StandardError);
    }

    [Fact]
    public void BuildSnapshotsMutableArgumentAndCodeLists()
    {
        var arguments = new List<string> { "ALLUSERS=1" };
        var codes = new List<int> { 0 };
        var rebootCodes = new List<int> { 0, 0 };
        var pipeline = PipelineBuilder.Build("package", graph => graph.EnsurePackage(
            Msi with { SilentArguments = arguments, AcceptedExitCodes = codes, RebootRequiredExitCodes = rebootCodes }, Name));
        arguments[0] = "modified";
        codes[0] = 42;
        rebootCodes.Clear();
        var node = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body));
        var apply = node.BuildApply(true, null!);
        Assert.Contains("/quiet /norestart ALLUSERS=1", apply.Script);
        Assert.DoesNotContain("modified", apply.Script);
        Assert.Equal(2, apply.Script.Split("@(0) -notcontains $installerExitCode").Length - 1);
        Assert.Throws<InvalidOperationException>(() => node.Result!(new CommandResult(0, "gantry.package.exit=42", "")));
        Assert.True(node.Result!(Success).Changed);
        Assert.True(node.Result!(Success).RebootRequired);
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
    public void RebootClassificationCanBeDisabled()
    {
        Assert.Equal([3010], Msi.RebootRequiredExitCodes);
        var pipeline = Build(Msi with { RebootRequiredExitCodes = [] }).Pipeline;
        var node = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body));
        Assert.False(node.Result!(new CommandResult(0, "gantry.package.exit=3010", "")).RebootRequired);
        Assert.Contains("@() -notcontains $installerExitCode", node.BuildApply(true, null!).Script);
    }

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
        Assert.Throws<ArgumentException>(() => Build(Exe() with { SilentArguments = [] }));
        Assert.Throws<ArgumentException>(() => Build(Exe() with { SilentArguments = ["", "   "] }));
        Assert.Throws<ArgumentException>(() => Build(Exe() with { SilentArguments = [null!] }));
        Assert.Throws<ArgumentException>(() => Build(Exe() with { SilentArguments = ["\0"] }));
        Assert.Throws<ArgumentException>(() => Build(Msi with { AcceptedExitCodes = [] }));
        Assert.Throws<ArgumentException>(() => Build(Msi with { AcceptedExitCodes = [-1] }));
        Assert.Throws<ArgumentException>(() => Build(Msi with { AcceptedExitCodes = [65536] }));
        Assert.Throws<ArgumentException>(() => Build(Msi with { AcceptedExitCodes = [65537] }));
        Assert.Throws<ArgumentException>(() => Build(Msi with { AcceptedExitCodes = [0x41303] }));
        Assert.Throws<ArgumentNullException>(() => Build(Msi with { RebootRequiredExitCodes = null! }));
        Assert.Throws<ArgumentException>(() => Build(Msi with { RebootRequiredExitCodes = [-1] }));
        Assert.Throws<ArgumentException>(() => Build(Msi with { RebootRequiredExitCodes = [65536] }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(Msi with { Timeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(Msi with { Timeout = TimeSpan.FromDays(2) }));
        Assert.Throws<ArgumentException>(() => Build(Exe() with { RunAsAdmin = true, SilentArguments = ["%TEMP%"] }));
        Assert.Throws<ArgumentException>(() => Build(Exe() with { RunAsAdmin = true, SilentArguments = ["$(Arg0)"] }));
    }

    private static WindowsInstaller Exe() =>
        new(@"C:\Installers\setup.exe") { UninstallKeyName = "Example", SilentArguments = ["/silent"] };

    private static string RegistryProbeBody(ShellCommand probe) =>
        probe.Script[probe.Script.IndexOf("$keyName =", StringComparison.Ordinal)..
            probe.Script.IndexOf("\nif ($installed)", StringComparison.Ordinal)];

    private static bool PowerShellAvailable() => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Any(directory => File.Exists(Path.Combine(directory, OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh")));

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
