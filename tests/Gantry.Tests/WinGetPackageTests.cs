using System.Diagnostics;
using System.Globalization;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;
using Gantry.Modules.Windows;
using Xunit;

namespace Gantry.Tests;

public sealed class WinGetPackageTests
{
    private const string Id = "Gantry.Sample";
    private const string Before = "gantry-winget-before\n";
    private const string After = "gantry-winget-after\n";

    [Fact]
    public void BatchAddsOneWindowsReconcileAndPinReportsExactVersion()
    {
        var pipeline = PipelineBuilder.Build("WinGet", graph => graph.EnsureWinGetPackages(
            [Id, "Gantry.Second", "gantry.sample"], name: "Install test packages"));
        var node = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body));
        Assert.Equal("winget", node.Kind);
        Assert.Equal("Install test packages", node.Name);
        Assert.False(node.Probe.HasLinux);
        Assert.NotNull(node.Probe.Windows);
        Assert.False(node.Probe.Windows.PreserveShellState);
        Assert.Contains("Gantry.Sample", node.Probe.Windows.Script);
        Assert.DoesNotContain("gantry.sample", node.Probe.Windows.Script);

        var pin = Node(version: "2.0-beta.1+build");
        Assert.Contains("Gantry.Sample=2.0-beta.1+build", pin.PlanDetails);
        Assert.False(pin.Evaluate(Output(Before + Row("2.0-beta.1+build")), null!).Changed);
        Assert.True(pin.Evaluate(Output(Before + Row("2.0-beta.1")), null!).Changed);
    }

    [Theory]
    [InlineData("Sample")]
    [InlineData("--id")]
    [InlineData("Gantry.*")]
    [InlineData("Gantry..Sample")]
    [InlineData("Gantry.Sample'")]
    [InlineData("Gantry.Sample;whoami")]
    [InlineData("Gantry.Sample\n")]
    public void RejectsIdsThatAreNotSafeExactIdentifiers(string id)
    {
        Assert.False(WinGetPackageExtensions.IsValidPackageName(id));
        Assert.Throws<ArgumentException>(() => PipelineBuilder.Build("WinGet", graph => graph.EnsureWinGetPackage(id)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("--silent")]
    [InlineData("2.0'")]
    [InlineData("2.0 3.0")]
    [InlineData("2.0*")]
    [InlineData("Unknown")]
    public void RejectsVersionsThatCannotBePassedAsExactTokens(string version) =>
        Assert.Throws<ArgumentException>(() => Node(version: version));

    [Fact]
    public void RejectsEmptyBatchesAndPinsWithOtherStates()
    {
        Assert.Throws<ArgumentException>(() => PipelineBuilder.Build("WinGet", graph => graph.EnsureWinGetPackages([])));
        Assert.Throws<ArgumentException>(() => Node(WinGetPackageState.Latest, "2"));
        Assert.Throws<ArgumentException>(() => Node(WinGetPackageState.Absent, "2"));
        Assert.Throws<ArgumentOutOfRangeException>(() => Node((WinGetPackageState)99));
    }

    [Theory]
    [InlineData(WinGetPackageState.Present, "", "", true)]
    [InlineData(WinGetPackageState.Present, "1.0", "", false)]
    [InlineData(WinGetPackageState.Latest, "", "", true)]
    [InlineData(WinGetPackageState.Latest, "1.0", "2.0", true)]
    [InlineData(WinGetPackageState.Latest, "2.0", "", false)]
    [InlineData(WinGetPackageState.Absent, "", "", false)]
    [InlineData(WinGetPackageState.Absent, "1.0", "", true)]
    public void PlansAgainstNormalizedInventory(WinGetPackageState state, string installed, string available, bool changed) =>
        Assert.Equal(changed, Node(state).Evaluate(Output(Before + Row(installed, available)), null!).Changed);

    [Fact]
    public void RejectsMalformedInventoryAndAnInstallerThatLeavesTheStateUnchanged()
    {
        var node = Node();
        Assert.Throws<InvalidOperationException>(() => node.Evaluate(Output(Before), null!));
        Assert.Throws<InvalidOperationException>(() => node.Evaluate(Output(Before + Row("") + Row("")), null!));
        Assert.Throws<InvalidOperationException>(() => node.Evaluate(Output(Before + "Gantry.Other\t1\t\n"), null!));
        Assert.Throws<InvalidOperationException>(() => node.Evaluate(new CommandResult(0, Before + Row(""), "source failure"), null!));
        Assert.Throws<InvalidOperationException>(() => node.Result!(Output(Before + Row("") + After + Row(""))));
        Assert.False(node.Result!(Output(Before + Row("1.0") + After + Row("1.0"))).Changed);
    }

    [Theory]
    [InlineData(WinGetPackageState.Present, "", null, "install --id Gantry.Sample --exact --silent --no-upgrade --dependency-source winget")]
    [InlineData(WinGetPackageState.Present, "", "2.0", "install --id Gantry.Sample --exact --silent --no-upgrade --dependency-source winget --version 2.0")]
    [InlineData(WinGetPackageState.Present, "1.0", "2.0", "upgrade --id Gantry.Sample --exact --silent --version 2.0")]
    [InlineData(WinGetPackageState.Latest, "1.0", null, "upgrade --id Gantry.Sample --exact --silent")]
    [InlineData(WinGetPackageState.Absent, "1.0", null, "uninstall --id Gantry.Sample --exact --silent --version 1.0")]
    public async Task FramedWindowsPowerShellRunsExactCommandsAndVerifiesState(
        WinGetPackageState state, string installed, string? pin, string expectedCommand)
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var shell = new WinGetShell();
        await shell.InitializeAsync();
        shell.Write("installed", installed);
        shell.Write("available", state == WinGetPackageState.Latest ? "2.0" : "");

        var node = Node(state, pin);
        var probe = await shell.RunAsync(node.Probe.Windows!);
        Assert.True(probe.ExitCode == 0, probe.StandardError);
        Assert.All(shell.Commands, command => Assert.StartsWith("list ", command));
        if (state == WinGetPackageState.Latest)
            Assert.Contains(shell.Commands, command => command.Contains("--upgrade-available", StringComparison.Ordinal));

        var plan = node.Evaluate(probe, null!);
        Assert.True(plan.Changed);
        var applied = await shell.RunAsync(node.BuildApply(plan.State, null!), winRm: true);
        Assert.True(applied.ExitCode == 0, applied.StandardError);
        Assert.True(node.Result!(applied).Changed);
        Assert.Equal(expectedCommand + WinGetShell.CommonArguments,
            Assert.Single(shell.Commands, command => !command.StartsWith("list ", StringComparison.Ordinal)));
        Assert.False(node.Evaluate(await shell.RunAsync(node.Probe.Windows!), null!).Changed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WindowsPowerShellPrefersPathAndFallsBackToTheSessionAlias(bool onPath)
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var shell = new WinGetShell();
        await shell.InitializeAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(shell.AliasPath)!);
        if (onPath)
            File.WriteAllText(shell.AliasPath, "The resolver should prefer the executable on PATH.");
        else
            File.Move(shell.StubPath, shell.AliasPath);

        var node = Node();
        var probe = await shell.RunAsync(node.Probe.Windows!);

        Assert.True(probe.ExitCode == 0, probe.StandardError);
        Assert.True(node.Evaluate(probe, null!).Changed);
        Assert.Equal($"list --id {Id} --exact" + WinGetShell.CommonArguments, Assert.Single(shell.Commands));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowsPowerShellReportsAnUnavailableSessionAlias(bool aliasIsDirectory)
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var shell = new WinGetShell();
        await shell.InitializeAsync();
        File.Delete(shell.StubPath);
        if (aliasIsDirectory)
            Directory.CreateDirectory(shell.AliasPath);

        var probe = await shell.RunAsync(Node().Probe.Windows!, winRm: true);

        Assert.NotEqual(0, probe.ExitCode);
        Assert.Contains(@"Could not resolve winget.exe on PATH or at LocalApplicationData\Microsoft\WindowsApps\winget.exe",
            probe.StandardError);
        Assert.Empty(shell.Commands);
    }

    [Theory]
    [InlineData("source-error", "0x8A150012")]
    [InlineData("source-warning", "Failed to open source")]
    [InlineData("ambiguous", "ambiguous or unrecognized")]
    [InlineData("localized", "ambiguous or unrecognized")]
    [InlineData("alias", "unrecognized package row")]
    public async Task WindowsPowerShellRejectsSourceAndIdentityErrors(string mode, string diagnostic)
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var shell = new WinGetShell();
        await shell.InitializeAsync();
        shell.Write("installed", "1.0");
        shell.Write("mode", mode);
        var node = Node();
        var probe = await shell.RunAsync(node.Probe.Windows!);
        Assert.NotEqual(0, probe.ExitCode);
        Assert.Contains(diagnostic, probe.StandardError);
        Assert.Throws<InvalidOperationException>(() => node.Evaluate(probe, null!));
        Assert.StartsWith("list ", Assert.Single(shell.Commands));
    }

    [Fact]
    public async Task ApplyStopsOnNewDriftAndSkipsAnAlreadyCompletedRemoval()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var shell = new WinGetShell();
        await shell.InitializeAsync();
        shell.Write("installed", "1.0");
        var node = Node(WinGetPackageState.Absent);
        var probe = await shell.RunAsync(node.Probe.Windows!);
        var apply = node.BuildApply(node.Evaluate(probe, null!).State, null!);

        shell.Write("installed", "2.0");
        var changed = await shell.RunAsync(apply);
        Assert.NotEqual(0, changed.ExitCode);
        Assert.Contains("state changed", changed.StandardError);

        shell.Write("installed", "");
        var converged = await shell.RunAsync(apply);
        Assert.True(converged.ExitCode == 0, converged.StandardError);
        Assert.False(node.Result!(converged).Changed);
        Assert.All(shell.Commands, command => Assert.StartsWith("list ", command));
    }

    [Fact]
    public async Task ExactPinReportsUnsupportedDowngradeWithoutTryingAnotherMutation()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var shell = new WinGetShell();
        await shell.InitializeAsync();
        shell.Write("installed", "3.0");
        shell.Write("mode", "downgrade");
        var node = Node(version: "2.0");
        var probe = await shell.RunAsync(node.Probe.Windows!);
        var result = await shell.RunAsync(node.BuildApply(node.Evaluate(probe, null!).State, null!), winRm: true);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("cannot change Gantry.Sample from 3.0 to 2.0", result.StandardError);
        Assert.Equal("upgrade --id Gantry.Sample --exact --silent --version 2.0" + WinGetShell.CommonArguments,
            Assert.Single(shell.Commands, command => !command.StartsWith("list ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task BatchRechecksAPackageInstalledByAnEarlierInstaller()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var shell = new WinGetShell();
        await shell.InitializeAsync();
        var pipeline = PipelineBuilder.Build("WinGet", graph => graph.EnsureWinGetPackages([Id, "Gantry.Second"]));
        var node = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body));
        var probe = await shell.RunAsync(node.Probe.Windows!);
        var result = await shell.RunAsync(node.BuildApply(node.Evaluate(probe, null!).State, null!));

        // The stub's first install also updates the second package's inventory, as a dependency could.
        Assert.True(result.ExitCode == 0, result.StandardError);
        Assert.True(node.Result!(result).Changed);
        Assert.StartsWith("install --id Gantry.Sample ", Assert.Single(shell.Commands,
            command => !command.StartsWith("list ", StringComparison.Ordinal)));
        Assert.False(node.Evaluate(await shell.RunAsync(node.Probe.Windows!), null!).Changed);
    }

    private static ReconcileNode Node(WinGetPackageState state = WinGetPackageState.Present, string? version = null) =>
        Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(PipelineBuilder.Build("WinGet",
            graph => graph.EnsureWinGetPackage(Id, state, version)).Body));

    private static string Row(string installed, string available = "") => $"{Id}\t{installed}\t{available}\n";
    private static CommandResult Output(string text) => new(0, text, "");

    private sealed class WinGetShell : IDisposable
    {
        public const string CommonArguments = " --source winget --disable-interactivity --no-progress --output-locale en-US";
        private readonly string _directory = Directory.CreateTempSubdirectory("gantry-winget-tests-").FullName;
        private string LocalAppData => Path.Combine(_directory, "Local App Data");

        public string StubPath => Path.Combine(_directory, "winget.exe");
        public string AliasPath => Path.Combine(LocalAppData, @"Microsoft\WindowsApps\winget.exe");
        public string[] Commands => File.ReadAllLines(Path.Combine(_directory, "commands"));

        public void Write(string file, string value) => File.WriteAllText(Path.Combine(_directory, file), value);

        public async Task InitializeAsync()
        {
            Write("installed", "");
            Write("available", "");
            Write("mode", "");
            Write("commands", "");
            Write("Stub.cs", StubSource);
            var start = StartInfo();
            start.ArgumentList.Add("Add-Type -Path './Stub.cs' -OutputType ConsoleApplication -OutputAssembly './winget.exe' -ErrorAction Stop");
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(process.ExitCode == 0, (await stderr) + (await stdout));
            Assert.True(File.Exists(StubPath));
        }

        public async Task<CommandResult> RunAsync(ShellCommand command, bool winRm = false)
        {
            const string nonce = "wingettest";
            // Substitute only the known folder lookup so the probe can never use the controller's alias.
            const string knownFolderLookup = "[Environment]::GetFolderPath('LocalApplicationData')";
            Assert.Contains(knownFolderLookup, command.Script);
            command = command with { Script = command.Script.Replace(knownFolderLookup, "$env:LOCALAPPDATA", StringComparison.Ordinal) };
            var start = StartInfo();
            start.ArgumentList.Add("-");
            start.Environment["PATH"] = _directory;
            start.Environment["LOCALAPPDATA"] = LocalAppData;
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            try
            {
                await process.StandardInput.WriteLineAsync(ShellProtocol.WindowsInitialization + "function winget.exe { throw 'Shadow function was used.' }");
                await process.StandardInput.WriteAsync(ShellProtocol.Build(ShellKind.Pwsh, command, null, nonce,
                    inMemoryPowerShellErrors: winRm));
                await process.StandardInput.WriteLineAsync("[Console]::WriteLine('input remained available')");
                process.StandardInput.Close();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                var output = await stdout;
                var errors = await stderr;
                var frames = output.Split($"\u001e{nonce}:", StringSplitOptions.None);
                Assert.True(frames.Length == 4, output + errors);
                var exit = frames[3].Split('\u001f', 2);
                Assert.Contains("input remained available", exit[1]);
                return new CommandResult(int.Parse(exit[0]["exit:".Length..], CultureInfo.InvariantCulture),
                    frames[1]["out\u001f".Length..], frames[2]["err\u001f".Length..] + errors);
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
        }

        private ProcessStartInfo StartInfo()
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            {
                WorkingDirectory = _directory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command" })
                start.ArgumentList.Add(argument);
            start.Environment.Remove("PSModulePath");
            return start;
        }

        public void Dispose() => Directory.Delete(_directory, recursive: true);

        private const string StubSource = """
            using System;
            using System.IO;

            public static class Stub
            {
                public static int Main(string[] args)
                {
                    if (Console.In.Read() != -1) return 98;
                    File.AppendAllText("commands", String.Join(" ", args) + Environment.NewLine);
                    var id = args[Array.IndexOf(args, "--id") + 1];
                    var mode = File.ReadAllText("mode");
                    var installed = File.ReadAllText("installed");
                    var available = File.ReadAllText("available");
                    var versionIndex = Array.IndexOf(args, "--version");
                    switch (args[0])
                    {
                        case "list":
                            if (mode == "source-error") return unchecked((int)0x8A150012);
                            if (mode == "source-warning") Console.WriteLine("Failed to open source");
                            if (installed.Length == 0)
                            {
                                Console.WriteLine("No installed package found matching input criteria.");
                                return unchecked((int)0x8A150014);
                            }
                            var upgrades = Array.IndexOf(args, "--upgrade-available") >= 0;
                            if (upgrades && available.Length == 0)
                            {
                                Console.WriteLine("No available upgrade found.");
                                return 0;
                            }
                            var format = "{0,-22} {1,-18} {2,-10} {3,-10} {4}";
                            Console.WriteLine(format, mode == "localized" ? "Nom" : "Name", "Id", "Version", "Available", "Source");
                            Console.WriteLine(new String('-', 70));
                            if (mode == "alias") id = "Other.Sample";
                            var row = String.Format(format, "Sample Gantry.Sample", id, installed, available, "");
                            Console.WriteLine(row);
                            if (mode == "ambiguous") Console.WriteLine(row);
                            if (upgrades) Console.WriteLine("1 upgrades available.");
                            return 0;
                        case "install":
                        case "upgrade":
                            if (mode == "downgrade") return unchecked((int)0x8A15002B);
                            File.WriteAllText("installed", versionIndex >= 0 ? args[versionIndex + 1] : "2.0");
                            File.WriteAllText("available", "");
                            return 0;
                        case "uninstall":
                            if (versionIndex < 0 || args[versionIndex + 1] != installed) return 97;
                            File.WriteAllText("installed", "");
                            return 0;
                        default:
                            return 99;
                    }
                }
            }
            """;
    }
}
