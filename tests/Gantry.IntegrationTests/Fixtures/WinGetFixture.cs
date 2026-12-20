using System.Text.RegularExpressions;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Modules.Packages;
using Gantry.Modules.Windows;
using Xunit;
using Xunit.Abstractions;

namespace Gantry.IntegrationTests.Fixtures;

internal sealed class WinGetFactAttribute : FactAttribute
{
    public WinGetFactAttribute(string fixturePrefix, string flag, params string[] settings)
    {
        var optIn = fixturePrefix + flag;
        if (Environment.GetEnvironmentVariable(optIn) != "1")
        {
            Skip = $"Set {optIn}=1 to run this probe against a disposable Windows fixture.";
            return;
        }

        var missing = settings.Select(name => fixturePrefix + name)
            .Where(name => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))).ToArray();
        if (missing.Length != 0)
            Skip = $"WinGet probe requested, but fixture settings are missing: {string.Join(", ", missing)}.";
    }
}

internal static class WinGetFixture
{
    private const string PackageId = "7zip.7zip";
    private const string LifecyclePackageId = "BurntSushi.ripgrep.MSVC";
    private const uint NoPackageFound = 0x8A150014u;
    private static readonly SemaphoreSlim LifecycleGate = new(1, 1);

    public static async Task VerifyAsync(ITargetTransport transport, TargetHost target, ITestOutputHelper output)
    {
        using var connectDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var session = await transport.OpenSessionAsync(target, connectDeadline.Token);

        var version = (await RunAsync(session, "--version", "--version --disable-interactivity")).Trim();
        Assert.True(Regex.IsMatch(version, @"\Av\d+(?:\.\d+)+(?:-[0-9A-Za-z.-]+)?\z"),
            $"WinGet --version completed without a recognizable version. stdout: {Excerpt(version)}");
        output.WriteLine($"WinGet version {version}.");

        await CatalogVersionAsync(session, PackageId);
        output.WriteLine($"WinGet returned an exact catalog match for {PackageId} from the winget source.");
    }

    public static async Task VerifyLifecycleAsync(
        ITargetTransport transport, TargetHost target, string fixturePrefix, ITestOutputHelper output)
    {
        // SSH and WinRM may use the same test account on the same VM.
        await LifecycleGate.WaitAsync();
        try
        {
            await ReconcileLifecycleAsync(transport, target with { PackageManager = "winget", Elevate = false },
                fixturePrefix, output);
        }
        finally
        {
            LifecycleGate.Release();
        }
    }

    private static async Task ReconcileLifecycleAsync(
        ITargetTransport transport, TargetHost target, string fixturePrefix, ITestOutputHelper output)
    {
        var packageId = Environment.GetEnvironmentVariable(fixturePrefix + "WINGET_PACKAGE_ID") ?? LifecyclePackageId;
        var package = new PackageSpec(WinGet: packageId);
        var engine = SshFixture.Engine(transport);
        const string stepName = "Reconcile WinGet package";
        EngineRequest Request(PackageState state) => SshFixture.Request(target, $"WinGet {state} {packageId}",
            graph => graph.EnsurePackage(package, state, name: stepName));
        // The package builder validates the ID before any command interpolates it.
        var present = Request(PackageState.Present);
        var latest = Request(PackageState.Latest);
        var absent = Request(PackageState.Absent);

        string catalogVersion;
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            await using var session = await transport.OpenSessionAsync(target, deadline.Token);
            catalogVersion = await CatalogVersionAsync(session, packageId);
        }
        var version = Environment.GetEnvironmentVariable(fixturePrefix + "WINGET_VERSION") ?? catalogVersion;
        var pin = SshFixture.Request(target, $"Install exact WinGet version of {packageId}",
            graph => graph.EnsurePackage(package, new PackageLag(VersionsBehind: 0, WinGet: [new PackageRelease(version)]),
                name: stepName));

        await AssertPlanAsync(absent, PlanDisposition.NoChange);
        await AssertPlanAsync(present, PlanDisposition.Change);
        await AssertPlanAsync(pin, PlanDisposition.Change);
        var installed = await InstalledVersionAsync();
        Assert.True(installed is null,
            $"WinGet already lists {packageId} {installed}. Use a disposable fixture where the package is absent.");

        output.WriteLine($"Installing {packageId} {version}; WinGet catalog version is {catalogVersion}.");
        var needsCleanup = true;
        try
        {
            var installOutcome = await ApplyAsync(pin);
            // A successful no-op can mean the package appeared after the absence check.
            needsCleanup = installOutcome != StepOutcome.Unchanged;
            Assert.Equal(StepOutcome.Changed, installOutcome);
            Assert.Equal(version, await InstalledVersionAsync());
            await AssertApplyAsync(pin, StepOutcome.Unchanged);
            await AssertApplyAsync(present, StepOutcome.Unchanged);

            var upgrade = !string.Equals(version, catalogVersion, StringComparison.Ordinal);
            await AssertPlanAsync(latest, upgrade ? PlanDisposition.Change : PlanDisposition.NoChange);
            await AssertApplyAsync(latest, upgrade ? StepOutcome.Changed : StepOutcome.Unchanged);
            Assert.Equal(catalogVersion, await InstalledVersionAsync());
            await AssertApplyAsync(latest, StepOutcome.Unchanged);

            await AssertPlanAsync(absent, PlanDisposition.Change);
            await AssertApplyAsync(absent, StepOutcome.Changed);
            await AssertApplyAsync(absent, StepOutcome.Unchanged);
            Assert.Null(await InstalledVersionAsync());
            needsCleanup = false;
        }
        catch (Exception failure)
        {
            output.WriteLine(failure.Message);
            throw;
        }
        finally
        {
            if (needsCleanup)
            {
                var cleanup = await engine.ApplyAsync(absent);
                SshFixture.AssertSuccess(cleanup);
                Assert.Null(await InstalledVersionAsync());
            }
        }

        async Task AssertPlanAsync(EngineRequest request, PlanDisposition disposition)
        {
            var plan = await engine.PlanAsync(request);
            Assert.True(plan.Succeeded, string.Join(Environment.NewLine, plan.Diagnostics));
            Assert.Equal(disposition, Assert.Single(plan.Steps, step => step.Path[^1] == stepName).Disposition);
        }

        async Task AssertApplyAsync(EngineRequest request, StepOutcome outcome) =>
            Assert.Equal(outcome, await ApplyAsync(request));

        async Task<StepOutcome> ApplyAsync(EngineRequest request)
        {
            var apply = await engine.ApplyAsync(request);
            SshFixture.AssertSuccess(apply);
            return Assert.Single(apply.Steps, step => step.Path[^1] == stepName).Outcome;
        }

        async Task<string?> InstalledVersionAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var session = await transport.OpenSessionAsync(target, deadline.Token);
            var result = await ExecuteAsync(session, "list",
                $"list --id {packageId} --exact --source winget --disable-interactivity --no-progress");
            var report = result.StandardOutput.Trim();
            const string absentMessage = "No installed package found matching input criteria.";
            var missing = unchecked((uint)result.ExitCode) switch
            {
                NoPackageFound => report is "" or absentMessage,
                0 => report == absentMessage,
                _ => false
            };
            if (missing && string.IsNullOrWhiteSpace(result.StandardError))
                return null;

            AssertWinGetSuccess(result, "list");
            return ParseVersion(result.StandardOutput, "list", packageId);
        }
    }

    private static async Task<string> CatalogVersionAsync(ITargetSession session, string packageId)
    {
        var search = await RunAsync(session, "search",
            $"search --id {packageId} --exact --source winget --disable-interactivity");
        return ParseVersion(search, "search", packageId);
    }

    private static string ParseVersion(string output, string operation, string packageId)
    {
        var match = Regex.Match(output,
            $@"(?im)^[^\r\n]+[ \t]+{Regex.Escape(packageId)}[ \t]+(\d[^\s\x1b]*)(?:[ \t]|\r?$)");
        Assert.True(match.Success,
            $"WinGet {operation} completed without an exact {packageId} result row with a version. stdout: {Excerpt(output)}");
        return match.Groups[1].Value;
    }

    private static async Task<string> RunAsync(ITargetSession session, string operation, string arguments)
    {
        var result = await ExecuteAsync(session, operation, arguments);
        AssertWinGetSuccess(result, operation);
        return result.StandardOutput;
    }

    private static async Task<CommandResult> ExecuteAsync(ITargetSession session, string operation, string arguments)
    {
        // The native process must not inherit the persistent interpreter's input pipe.
        // Use the Windows PowerShell-compatible Process API in both transports.
        var command = new ShellCommand($$"""
            & {
                $ErrorActionPreference = 'Stop'
                {{WinGetPackageScript.ResolveExecutable}}

                $start = [Diagnostics.ProcessStartInfo]::new()
                $start.FileName = $exe
                $start.Arguments = '{{arguments}} --output-locale en-US'
                $start.UseShellExecute = $false
                $start.CreateNoWindow = $true
                $start.RedirectStandardInput = $true
                $start.RedirectStandardOutput = $true
                $start.RedirectStandardError = $true
                $process = [Diagnostics.Process]::new()
                $process.StartInfo = $start
                $started = $false
                try {
                    $started = $process.Start()
                    if (-not $started) { throw 'winget.exe did not start.' }
                    $process.StandardInput.Close()
                    $stdout = $process.StandardOutput.ReadToEndAsync()
                    $stderr = $process.StandardError.ReadToEndAsync()
                    if (-not $process.WaitForExit(30000)) { throw 'winget.exe did not exit within 30 seconds.' }
                    if (-not [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($stdout, $stderr), 5000)) {
                        throw 'WinGet output pipes did not close within five seconds after exit.'
                    }
                    [Console]::Write($stdout.Result)
                    [Console]::Error.Write($stderr.Result)
                    $global:LASTEXITCODE = $process.ExitCode
                } finally {
                    try {
                        if ($started -and -not $process.HasExited) {
                            try { $process.Kill() }
                            catch { if (-not $process.HasExited) { throw } }
                            if (-not $process.WaitForExit(5000)) { throw 'WinGet did not stop after termination.' }
                        }
                    } finally {
                        $process.Dispose()
                    }
                }
            }
            """, Timeout: TimeSpan.FromSeconds(45));

        try
        {
            return await session.ExecuteAsync(command);
        }
        catch (OperationCanceledException ex)
        {
            throw new TimeoutException($"The remote WinGet {operation} probe exceeded its 45-second command deadline.", ex);
        }
    }

    private static void AssertWinGetSuccess(CommandResult result, string operation)
    {
        var reason = unchecked((uint)result.ExitCode) switch
        {
            0x8A15000Fu => " Source data is missing.",
            0x8A150012u => " The named source is unavailable.",
            NoPackageFound => " The source returned no matching package.",
            0x8A150046u => " The remote account has outstanding source agreements.",
            _ => ""
        };
        Assert.True(result.ExitCode == 0 && string.IsNullOrWhiteSpace(result.StandardError),
            $"WinGet {operation} failed (exit {result.ExitCode}, 0x{result.ExitCode:X8}).{reason}\n" +
            $"stdout: {Excerpt(result.StandardOutput)}\nstderr: {Excerpt(result.StandardError)}");
    }

    private static string Excerpt(string value)
    {
        var text = value.Trim();
        return text.Length <= 600 ? text : text[..600] + "...";
    }
}
