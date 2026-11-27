using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.IntegrationTests.Fixtures;
using Gantry.Transport.Ssh;
using Xunit;

namespace Gantry.IntegrationTests;

[Trait("Category", "WindowsSsh")]
public sealed class WindowsSshIntegrationTests
{
    [WindowsSshFact]
    public async Task ElevatedShellUsesOneConnectionAndInheritsDestinationAclBeforeRename()
    {
        await using var proxy = new TcpFaultProxy(Setting("HOST"), 22);
        var target = Target(proxy.Port);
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

    private static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static TargetHost Target(int port)
    {
        var host = Setting("HOST");
        return new TargetHost("windows", host, TargetOs.Windows)
        {
            User = Setting("USER"),
            Elevate = true,
            ResolvedProxy = new SshProxyConfig("single-session", SshProxyKind.PamProxy, port == 22 ? host : "127.0.0.1")
            {
                Port = port,
                IdentityKey = Setting("KEY"),
                HostKeySha256 = Setting("HOSTKEY"),
                UsernameTemplate = "{targetUser}",
                FileTransfer = FileTransferMode.Shell
            }
        };
    }

    private static string Setting(string name) => Environment.GetEnvironmentVariable("GANTRY_TEST_WIN_" + name)!;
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
