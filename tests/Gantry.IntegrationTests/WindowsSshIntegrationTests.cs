using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.IntegrationTests.Fixtures;
using Gantry.Modules.Windows;
using Gantry.Transport.Ssh;
using Xunit;
using Xunit.Abstractions;

namespace Gantry.IntegrationTests;

[Trait("Category", "WindowsSsh")]
public sealed class WindowsSshIntegrationTests(ITestOutputHelper output)
{
    private const string FixturePrefix = "GANTRY_TEST_WIN_";

    [WinGetFact(FixturePrefix, "WINGET", "HOST", "USER", "KEY", "HOSTKEY")]
    [Trait("Probe", "WinGet")]
    public Task CanQueryWinGetWithoutInteraction() =>
        WinGetFixture.VerifyAsync(new SshTargetTransport(), WinGetTarget(), output);

    [WinGetFact(FixturePrefix, "WINGET_LIFECYCLE", "HOST", "USER", "KEY", "HOSTKEY")]
    [Trait("Probe", "WinGetLifecycle")]
    public Task CanReconcileWinGetPackageLifecycle() =>
        WinGetFixture.VerifyLifecycleAsync(new SshTargetTransport(), WinGetTarget(), FixturePrefix, output);

    [WindowsSshFact]
    public async Task ElevatedShellUsesOneConnectionAndInheritsDestinationAclBeforeRename()
    {
        await using var proxy = new TcpFaultProxy(Setting("HOST"), 22);
        var target = Target(proxy.Port, "127.0.0.1");
        await using var session = await new SshTargetTransport().OpenSessionAsync(target);

        Assert.True(await session.CheckElevationAsync());
        var probe = await SshFixture.RunAsync(session, "[Console]::Error.Write('stderr-probe'); 'stdout-probe'");
        Assert.Equal("stdout-probe", probe.StandardOutput.Trim());
        Assert.Equal("stderr-probe", probe.StandardError.Trim());

        var directory = (await SshFixture.RunAsync(session, """
            $testDirectory = New-Item -ItemType Directory -Path (Join-Path $env:ProgramData ('Gantry-test-' + [Guid]::NewGuid().ToString('N')))
            $testDirectory.FullName
            """)).StandardOutput.Trim();
        var path = directory + @"\test.bin";
        try
        {
            const string sid = "S-1-5-32-545";
            await SshFixture.RunAsync(session, $$"""
                $folderAcl = Get-Acl -LiteralPath {{Literal(directory)}}
                $sid = [Security.Principal.SecurityIdentifier]::new('{{sid}}')
                $rule = [Security.AccessControl.FileSystemAccessRule]::new(
                    $sid, 'ReadAndExecute', 'ObjectInherit', 'None', 'Allow')
                $folderAcl.AddAccessRule($rule)
                Set-Acl -LiteralPath {{Literal(directory)}} -AclObject $folderAcl
                [IO.File]::WriteAllText({{Literal(path)}}, 'original')
                """);

            // Multiple payload frames and binary data exercise the shell transfer path.
            var payload = Enumerable.Range(0, 98_437).Select(i => (byte)i).ToArray();
            var stage = await session.GetFileStagePathAsync(path, Guid.NewGuid());
            await session.StageFileAsync(stage, payload);
            Assert.Equal("False", await HasInheritedUsersRule(stage));

            await SshFixture.RunAsync(session, $"$held = [IO.File]::Open({Literal(path)}, 'Open', 'Read', 'None')");
            try
            {
                await Assert.ThrowsAsync<IOException>(async () => await session.PublishStagedFileAsync(stage, path, null));
            }
            finally
            {
                await SshFixture.RunAsync(session, "$held.Dispose()");
            }

            // The sharing violation prevented the rename, so the ACL must have been applied to the source.
            Assert.Equal("True", await HasInheritedUsersRule(stage));
            var original = await session.ReadFileAsync(path);
            Assert.Equal("original", Encoding.UTF8.GetString(original!.Value.Span));
            Assert.True(await session.PublishStagedFileAsync(stage, path, null));
            await session.DeleteStagedFileAsync(stage);
            Assert.Equal("True", await HasInheritedUsersRule(path));
            Assert.Equal(payload, (await session.ReadFileAsync(path))!.Value.ToArray());

            await session.WriteFileAsync(path, "shell overwrite"u8.ToArray());
            Assert.Equal("shell overwrite"u8.ToArray(), (await session.ReadFileAsync(path))!.Value.ToArray());
            Assert.Equal(1, proxy.ConnectionCount);

            async Task<string> HasInheritedUsersRule(string file) =>
                (await SshFixture.RunAsync(session, $$"""
                    $rules = (Get-Acl -LiteralPath {{Literal(file)}}).GetAccessRules($false, $true, [Security.Principal.SecurityIdentifier])
                    [bool]($rules | Where-Object { $_.IdentityReference.Value -eq '{{sid}}' -and $_.AccessControlType -eq 'Allow' })
                    """)).StandardOutput.Trim();
        }
        finally
        {
            await SshFixture.RunAsync(session, $"Remove-Item -LiteralPath {Literal(directory)} -Recurse -Force");
        }
    }

    [WindowsSshFact]
    public async Task Win32ServiceEnsureUpdatesStartupTypeAndIsIdempotent()
    {
        var target = Target(22);
        var transport = new SshTargetTransport();
        await using var session = await transport.OpenSessionAsync(target);
        var name = "Gantry-test-" + Guid.NewGuid().ToString("N");
        await SshFixture.RunAsync(session, $"New-Service -Name '{name}' -BinaryPathName \"$env:SystemRoot\\System32\\cmd.exe\" -StartupType Manual | Out-Null");
        try
        {
            var request = SshFixture.Request(target, "Ensure Windows SCM settings", graph =>
            {
                var service = graph.Platform.Windows(new WindowsServiceSpec(name, null, WindowsServiceStartupType.Disabled));
                graph.Assert(graph.Compute(graph.ReadService(service), state => state == ServiceState.Stopped));
                graph.ServiceEnsure(service, ServiceState.Stopped, name: "Ensure service");
            });
            var engine = SshFixture.Engine(transport);
            var first = await engine.ApplyAsync(request);
            SshFixture.AssertSuccess(first);
            Assert.Equal(StepOutcome.Changed, Assert.Single(first.Steps, step => step.Path[^1] == "Ensure service").Outcome);
            var startMode = await SshFixture.RunAsync(session, $"(Get-CimInstance Win32_Service -Filter \"Name = '{name}'\").StartMode");
            Assert.Equal("Disabled", startMode.StandardOutput.Trim());

            var second = await engine.ApplyAsync(request);
            SshFixture.AssertSuccess(second);
            Assert.Equal(StepOutcome.Unchanged, Assert.Single(second.Steps, step => step.Path[^1] == "Ensure service").Outcome);
        }
        finally
        {
            await SshFixture.RunAsync(session, $"sc.exe delete '{name}'; if ($LASTEXITCODE -ne 0) {{ throw 'Could not delete fixture service' }}");
        }
    }

    [WindowsSshFact]
    public Task EnsurePackageDirectInstallIsIdempotent() => EnsureRegistryFixturePackageAsync(runAsAdmin: false);

    [WindowsSshFact]
    public Task EnsurePackageScheduledInstallIsIdempotent() => EnsureRegistryFixturePackageAsync(runAsAdmin: true);

    private static async Task EnsureRegistryFixturePackageAsync(bool runAsAdmin)
    {
        const string stepName = "Ensure fixture package";
        const string displayName = "Gantry integration fixture";
        var target = Target(22);
        var transport = new SshTargetTransport();
        await using var session = await transport.OpenSessionAsync(target);
        Assert.True(await session.CheckElevationAsync());

        var name = "Gantry-test-" + Guid.NewGuid().ToString("N");
        const string uninstallRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        var subkey = uninstallRoot + @"\" + name;
        var registryPath = @"Registry::HKEY_LOCAL_MACHINE\" + subkey;
        var executable = (await SshFixture.RunAsync(session, "Join-Path ([Environment]::SystemDirectory) 'reg.exe'")).StandardOutput.Trim();
        // Use the 64-bit registry view both for the native installer fixture and the verification/cleanup.
        Assert.Equal("True", (await SshFixture.RunAsync(session, "[Environment]::Is64BitProcess")).StandardOutput.Trim());
        Assert.Equal("True", (await SshFixture.RunAsync(session, $"Test-Path -LiteralPath {Literal(@"Registry::HKEY_LOCAL_MACHINE\" + uninstallRoot)} -ErrorAction Stop")).StandardOutput.Trim());
        Assert.Equal("False", (await SshFixture.RunAsync(session, $"Test-Path -LiteralPath {Literal(registryPath)} -ErrorAction Stop")).StandardOutput.Trim());

        string? fixtureDirectory = null;
        try
        {
            if (runAsAdmin)
            {
                // Program Files prevents ordinary users from modifying the scheduled executable.
                var directory = (await SshFixture.RunAsync(session, $$"""
                    $directory = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) {{Literal(name + " installer")}}
                    (New-Item -ItemType Directory -Path $directory -ErrorAction Stop).FullName
                    """)).StandardOutput.Trim();
                fixtureDirectory = directory;
                var copiedExecutable = directory + @"\reg.exe";
                await SshFixture.RunAsync(session, $"Copy-Item -LiteralPath {Literal(executable)} -Destination {Literal(copiedExecutable)} -ErrorAction Stop");
                executable = copiedExecutable;
            }

            var request = SshFixture.Request(target, "Ensure registry fixture package", graph =>
                graph.EnsurePackage(new WindowsInstaller(executable)
                {
                    UninstallKeyName = name,
                    SilentArguments = ["add", @"HKLM\" + subkey, "/v", "DisplayName", "/t", "REG_SZ", "/d", displayName, "/f", "/reg:64"],
                    RunAsAdmin = runAsAdmin,
                    Timeout = TimeSpan.FromMinutes(1)
                }, stepName));

            var engine = SshFixture.Engine(transport);
            var first = await engine.ApplyAsync(request);
            SshFixture.AssertSuccess(first);
            Assert.Equal(StepOutcome.Changed, Assert.Single(first.Steps, step => step.Path[^1] == stepName).Outcome);
            var actual = await SshFixture.RunAsync(session, $"(Get-ItemProperty -LiteralPath {Literal(registryPath)} -Name DisplayName -ErrorAction Stop).DisplayName");
            Assert.Equal(displayName, actual.StandardOutput.Trim());

            if (runAsAdmin)
            {
                var remainingTasks = await SshFixture.RunAsync(session, $$"""
                    $ErrorActionPreference = 'Stop'
                    $scheduler = New-Object -ComObject 'Schedule.Service'
                    $scheduler.Connect()
                    foreach ($task in $scheduler.GetFolder('\').GetTasks(1)) {
                        if ($task.Name -notlike 'Gantry-Installer-*') { continue }
                        foreach ($action in $task.Definition.Actions) {
                            if ($action.Type -eq 0 -and $action.Path.Trim('"') -eq {{Literal(executable)}}) {
                                $task.Name
                            }
                        }
                    }
                    """);
                Assert.Empty(remainingTasks.StandardOutput.Trim());
            }

            var second = await engine.ApplyAsync(request);
            SshFixture.AssertSuccess(second);
            Assert.Equal(StepOutcome.Unchanged, Assert.Single(second.Steps, step => step.Path[^1] == stepName).Outcome);
        }
        finally
        {
            try
            {
                await SshFixture.RunAsync(session, $"if (Test-Path -LiteralPath {Literal(registryPath)} -ErrorAction Stop) {{ Remove-Item -LiteralPath {Literal(registryPath)} -Recurse -Force -ErrorAction Stop }}");
                Assert.Equal("False", (await SshFixture.RunAsync(session, $"Test-Path -LiteralPath {Literal(registryPath)} -ErrorAction Stop")).StandardOutput.Trim());
            }
            finally
            {
                if (fixtureDirectory is not null)
                    await SshFixture.RunAsync(session, $"Remove-Item -LiteralPath {Literal(fixtureDirectory)} -Recurse -Force -ErrorAction Stop");
            }
        }
    }

    [WindowsSshFact]
    public Task ServerManagerFeaturePlanMatchesCurrentState() => VerifyFeaturePlanAsync(
        WindowsFeatureBackend.ServerManager, "Web-Server", "Get-WindowsFeature", "InstallState", "Installed", ["Available", "Removed"]);

    [WindowsSshFact]
    public Task DismFeaturePlanMatchesCurrentState() => VerifyFeaturePlanAsync(
        WindowsFeatureBackend.Dism, "NetFx3", "Get-WindowsOptionalFeature", "State", "Enabled", ["Disabled", "DisabledWithPayloadRemoved"]);

    private async Task VerifyFeaturePlanAsync(WindowsFeatureBackend backend, string featureName, string cmdlet,
        string stateProperty, string installedState, string[] uninstalledStates)
    {
        const string stepName = "Ensure feature";
        var target = Target(22);
        var transport = new SshTargetTransport();
        await using var session = await transport.OpenSessionAsync(target);
        Assert.True(await session.CheckElevationAsync());
        var available = await SshFixture.RunAsync(session, $"$WarningPreference = 'SilentlyContinue'; if (Get-Command {cmdlet} -ErrorAction SilentlyContinue) {{ 'True' }} else {{ 'False' }}");
        if (available.StandardOutput.Trim() == "False")
        {
            Assert.False(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true",
                $"{cmdlet} must be available on the Windows CI runner.");
            output.WriteLine($"{cmdlet} is not available on the target; no feature query was run.");
            return;
        }
        Assert.Equal("True", available.StandardOutput.Trim());

        var query = backend == WindowsFeatureBackend.ServerManager
            ? $"{cmdlet} -Name {Literal(featureName)}"
            : $"{cmdlet} -Online -FeatureName {Literal(featureName)}";
        var current = await SshFixture.RunAsync(session, $"$WarningPreference = 'SilentlyContinue'; $ProgressPreference = 'SilentlyContinue'; [string](({query} -ErrorAction Stop).{stateProperty})");
        var state = current.StandardOutput.Trim();
        Assert.Contains(state, uninstalledStates.Append(installedState));
        var installed = state == installedState;
        var engine = SshFixture.Engine(transport);

        // Planning both desired states exercises the real feature query without changing the target role configuration.
        foreach (var desired in new[] { installed, !installed })
        {
            var request = SshFixture.Request(target, "Plan Windows feature", graph =>
                graph.EnsureWindowsFeature(new WindowsFeature(featureName, desired) { Backend = backend }, stepName));
            var plan = await engine.PlanAsync(request);
            Assert.True(plan.Succeeded, string.Join(Environment.NewLine, plan.Diagnostics));
            Assert.Equal(desired == installed ? PlanDisposition.NoChange : PlanDisposition.Change,
                Assert.Single(plan.Steps, step => step.Path[^1] == stepName).Disposition);
        }
    }

    private static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static TargetHost WinGetTarget()
    {
        var port = Environment.GetEnvironmentVariable(FixturePrefix + "PORT");
        if (string.IsNullOrWhiteSpace(port))
            return Target(22);

        Assert.True(int.TryParse(port, out var value) && value is >= 1 and <= 65535,
            "GANTRY_TEST_WIN_PORT must be a TCP port from 1 through 65535.");
        return Target(value);
    }

    private static TargetHost Target(int port, string? connectionHost = null)
    {
        var host = Setting("HOST");
        return new TargetHost("windows", host, TargetOs.Windows)
        {
            User = Setting("USER"),
            Elevate = true,
            ResolvedProxy = new SshProxyConfig("single-session", SshProxyKind.PamProxy, connectionHost ?? host)
            {
                Port = port,
                IdentityKey = Setting("KEY"),
                HostKeySha256 = Setting("HOSTKEY"),
                UsernameTemplate = "{targetUser}",
                FileTransfer = FileTransferMode.Shell
            }
        };
    }

    private static string Setting(string name) => Environment.GetEnvironmentVariable(FixturePrefix + name)!;
}

internal sealed class WindowsSshFactAttribute : FactAttribute
{
    public WindowsSshFactAttribute()
    {
        if (new[] { "HOST", "USER", "KEY", "HOSTKEY" }.Any(name =>
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GANTRY_TEST_WIN_" + name))))
            Skip = "Set GANTRY_TEST_WIN_HOST, GANTRY_TEST_WIN_USER, GANTRY_TEST_WIN_KEY and GANTRY_TEST_WIN_HOSTKEY.";
    }
}
