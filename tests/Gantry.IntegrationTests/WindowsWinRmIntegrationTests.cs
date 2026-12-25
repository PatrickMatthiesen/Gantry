using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.IntegrationTests.Fixtures;
using Gantry.Secrets;
using Gantry.Transport.WinRm;
using Xunit;
using Xunit.Abstractions;

namespace Gantry.IntegrationTests;

[Trait("Category", "WindowsWinRm")]
public sealed class WindowsWinRmIntegrationTests(ITestOutputHelper output)
{
    private const string FixturePrefix = "GANTRY_TEST_WINRM_";

    [WinGetFact(FixturePrefix, "WINGET", "USER", "PASSWORD", "DOMAIN", "CERT_SHA256")]
    [Trait("Probe", "WinGet")]
    public Task CanQueryWinGetWithoutInteraction() =>
        WinGetFixture.VerifyAsync(Transport(loadUserProfile: true), WinGetTarget(), output);

    [WinGetFact(FixturePrefix, "WINGET_LIFECYCLE", "USER", "PASSWORD", "DOMAIN", "CERT_SHA256")]
    [Trait("Probe", "WinGetLifecycle")]
    public Task CanReconcileWinGetPackageLifecycle() =>
        WinGetFixture.VerifyLifecycleAsync(Transport(loadUserProfile: true), WinGetTarget(), FixturePrefix, output);

    [WindowsWinRmFact]
    public async Task HttpsListenerCompletesTlsWithPinnedCertificate()
    {
        var hex = Setting("CERT_SHA256").Replace(":", "", StringComparison.Ordinal);
        Assert.True(hex.Length == 64 && hex.All(Uri.IsHexDigit), "Invalid fixture SHA-256 certificate pin.");
        var pin = Convert.FromHexString(hex);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var tcp = new TcpClient();
        var tcpFailure = await Record.ExceptionAsync(async () =>
            await tcp.ConnectAsync(IPAddress.Loopback, 5986, deadline.Token));
        Assert.True(tcpFailure is null, $"WinRM TCP connection failed: {FailureCategory(tcpFailure)}.");
        output.WriteLine($"WinRM TCP connection succeeded to {tcp.Client.RemoteEndPoint}.");

        SslPolicyErrors? policyErrors = null;
        X509ChainStatusFlags[]? chainStatus = null;
        bool? pinMatches = null;
        bool? accepted = null;
        using var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false,
            (_, certificate, chain, errors) =>
            {
                policyErrors = errors;
                chainStatus = chain?.ChainStatus.Select(status => status.Status).ToArray();
                using var converted = certificate is not null and not X509Certificate2
                    ? X509CertificateLoader.LoadCertificate(certificate.GetRawCertData()) : null;
                var leaf = certificate as X509Certificate2 ?? converted;
                pinMatches = leaf is not null && CryptographicOperations.FixedTimeEquals(
                    leaf.GetCertHash(HashAlgorithmName.SHA256), pin);
                accepted = WinRmTargetTransport.ValidatePinnedCertificate(leaf, chain, errors, pin);
                return accepted.Value;
            });
        var tlsFailure = await Record.ExceptionAsync(() => tls.AuthenticateAsClientAsync(
            new SslClientAuthenticationOptions { TargetHost = IPAddress.Loopback.ToString() }, deadline.Token));
        var diagnostics = $"SslPolicyErrors={policyErrors?.ToString() ?? "not observed"}; " +
            $"ChainStatus={(chainStatus is null ? "unavailable" : chainStatus.Length == 0 ? "none" : string.Join(", ", chainStatus))}; " +
            $"PinMatches={pinMatches?.ToString() ?? "not observed"}; " +
            $"CertificateAccepted={accepted?.ToString() ?? "not observed"}";
        output.WriteLine(diagnostics);
        var stage = accepted == false ? "certificate policy rejected" : "TLS handshake failed";
        Assert.True(tlsFailure is null, $"WinRM {stage}: {FailureCategory(tlsFailure)}. {diagnostics}.");
        Assert.True(accepted == true && tls.IsAuthenticated && tls.IsEncrypted,
            $"WinRM TLS did not establish a validated encrypted connection. {diagnostics}.");
        output.WriteLine("WinRM TLS handshake succeeded.");

        string FailureCategory(Exception? failure) => failure switch
        {
            null => "none",
            OperationCanceledException => "timeout",
            SocketException socket => socket.SocketErrorCode.ToString(),
            _ => failure.GetType().Name
        };
    }

    [WindowsWinRmFact]
    public async Task RootAndChildStateFileTransferStagingBackupAndValidation()
    {
        var target = Target();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        await using var session = await Transport().OpenSessionAsync(target, token);
        Assert.True(await session.CheckElevationAsync(token));
        await Run("$gantryTestValue = 'root'");
        await using (var child = await session.OpenChildSessionAsync("child", cancellationToken: token))
        {
            var isolated = await child.ExecuteAsync(new ShellCommand("$null -eq $gantryTestValue"), token);
            Assert.Equal("True", isolated.StandardOutput.Trim());
            await child.ExecuteAsync(new ShellCommand("$gantryTestValue = 'child'"), token);
            Assert.Equal("child", (await child.ExecuteAsync(new ShellCommand("$gantryTestValue"), token)).StandardOutput.Trim());
        }
        Assert.Equal("root", (await Run("$gantryTestValue")).StandardOutput.Trim());
        var probe = await Run("[Console]::Error.Write('stderr-probe'); 'stdout-probe'");
        Assert.Equal("stdout-probe", probe.StandardOutput.Trim());
        Assert.Equal("stderr-probe", probe.StandardError.Trim());
        var powerShellError = await session.ExecuteAsync(new ShellCommand(
            "Write-Error 'powershell-diagnostic' -ErrorAction Continue; 'stdout-probe'"), token);
        Assert.Equal(1, powerShellError.ExitCode);
        Assert.Equal("stdout-probe", powerShellError.StandardOutput.Trim());
        Assert.Contains("powershell-diagnostic", powerShellError.StandardError);
        var nativeError = await session.ExecuteAsync(new ShellCommand(
            """cmd.exe /d /c "echo native-out& echo native-diagnostic 1>&2& exit /b 23" """), token);
        Assert.Equal(23, nativeError.ExitCode);
        Assert.Equal("native-out", nativeError.StandardOutput.Trim());
        Assert.Contains("native-diagnostic", nativeError.StandardError);

        var directory = (await Run("""
            $testDirectory = New-Item -ItemType Directory -Path (Join-Path $env:ProgramData ('Gantry-winrm-' + [Guid]::NewGuid().ToString('N')))
            $testDirectory.FullName
            """)).StandardOutput.Trim();
        var path = directory + @"\binary [test].bin";
        try
        {
            await Run($$"""
                $folderAcl = Get-Acl -LiteralPath {{Literal(directory)}}
                $sid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
                $rule = [Security.AccessControl.FileSystemAccessRule]::new(
                    $sid, 'ReadAndExecute', 'ObjectInherit', 'None', 'Allow')
                $folderAcl.AddAccessRule($rule)
                Set-Acl -LiteralPath {{Literal(directory)}} -AclObject $folderAcl
                """);
            Assert.Null(await session.ReadFileAsync(path, token));
            var original = "original"u8.ToArray();
            await session.WriteFileAsync(path, original, token);
            Assert.Equal(original, (await session.ReadFileAsync(path, token))!.Value.ToArray());

            // Exceeds a single WSMan envelope even before base64/XML encoding.
            var payload = new byte[350_017];
            new Random(731).NextBytes(payload);
            var stage = await session.GetFileStagePathAsync(path, Guid.NewGuid(), token);
            try
            {
                await session.StageFileAsync(stage, payload, token);
                Assert.Equal("False", await HasInheritedUsersRule(stage));
                var valid = await session.ValidateStagedFileAsync(stage,
                    "Get-Item -LiteralPath %s | ForEach-Object { if ($_.Length -ne 350017) { exit 9 } }", token);
                Assert.Equal(0, valid.ExitCode);
                var invalid = await session.ValidateStagedFileAsync(stage, "Get-Item -LiteralPath %s | Out-Null; exit 12", token);
                Assert.Equal(12, invalid.ExitCode);
                Assert.Equal(original, (await session.ReadFileAsync(path, token))!.Value.ToArray());
                Assert.Equal(payload, (await session.ReadFileAsync(stage, token))!.Value.ToArray());
                var revision = new FileRevision(Convert.ToHexString(SHA256.HashData(original)));
                Assert.True(await session.PublishStagedFileAsync(stage, path, revision, cancellationToken: token, backup: true));
            }
            finally
            {
                await session.DeleteStagedFileAsync(stage, token);
            }
            Assert.Null(await session.StatAsync(stage, token));
            Assert.Null(await session.StatAsync(stage[..stage.LastIndexOf('\\')], token));
            Assert.Equal("0", (await Run($$"""
                @(Get-ChildItem -LiteralPath {{Literal(directory)}} -Force -Filter '.gantry-*').Count
                """)).StandardOutput.Trim());
            Assert.Equal("True", await HasInheritedUsersRule(path));
            Assert.Equal(payload, (await session.ReadFileAsync(path, token))!.Value.ToArray());
            Assert.Equal(original, (await session.ReadFileAsync(path + ".bak", token))!.Value.ToArray());
            Assert.Equal(payload.LongLength, (await session.StatAsync(path, token))!.Length);

            // Model a leftover backup copy in the controller-known stage after an interrupted publication.
            var interruptedStage = await session.GetFileStagePathAsync(path, Guid.NewGuid(), token);
            var interruptedDirectory = interruptedStage[..interruptedStage.LastIndexOf('\\')];
            var backupStage = interruptedDirectory + @"\backup";
            await session.StageFileAsync(interruptedStage, original, token);
            try
            {
                await Run($$"""
                    [IO.File]::Copy({{Literal(path)}}, {{Literal(backupStage)}}, $false)
                    (Get-Item -LiteralPath {{Literal(backupStage)}}).IsReadOnly = $true
                    (Get-Item -LiteralPath {{Literal(interruptedStage)}}).IsReadOnly = $true
                    """);
                Assert.Equal(payload, (await session.ReadFileAsync(backupStage, token))!.Value.ToArray());
            }
            finally
            {
                await session.DeleteStagedFileAsync(interruptedStage, token);
            }
            Assert.Null(await session.StatAsync(interruptedDirectory, token));
            await session.DeleteStagedFileAsync(interruptedStage, token);
            Assert.Equal(original, (await session.ReadFileAsync(path + ".bak", token))!.Value.ToArray());

            using (var secret = await session.ReadSecretFileAsync(path, token))
            {
                Assert.NotNull(secret);
                Assert.Equal(payload, secret.Bytes.ToArray());
                var buffer = secret.Bytes;
                secret.Dispose();
                Assert.Equal(new byte[payload.Length], buffer.ToArray());
            }

            var directory2 = directory + @"\subfolder";
            Assert.True(await session.EnsureDirectoryAsync(directory2, false, token));
            Assert.Null(await session.StatAsync(directory2, token));
            Assert.True(await session.EnsureDirectoryAsync(directory2, true, token));
            Assert.False(await session.EnsureDirectoryAsync(directory2, true, token));
            var link = directory + @"\link";
            Assert.True(await session.EnsureSymlinkAsync(link, path, false, token));
            Assert.Null(await session.StatAsync(link, token));
            Assert.True(await session.EnsureSymlinkAsync(link, path, true, token));
            Assert.Equal(RemoteFileKind.SymbolicLink, (await session.StatAsync(link, token))!.Kind);
            Assert.False(await session.EnsureSymlinkAsync(link, path, true, token));
            Assert.True(await session.DeleteFileAsync(link, apply: false, token));
            Assert.True(await session.DeleteFileAsync(link, apply: true, token));
            Assert.False(await session.DeleteFileAsync(link, apply: true, token));
            Assert.Equal(payload, (await session.ReadFileAsync(path, token))!.Value.ToArray());

            var directoryLink = directory + @"\directory-link";
            Assert.True(await session.EnsureSymlinkAsync(directoryLink, directory2, true, token));
            await Assert.ThrowsAsync<IOException>(() => session.DeleteFileAsync(directory2, apply: true, token).AsTask());
            await Assert.ThrowsAsync<IOException>(() =>
                session.DeleteFileAsync(directoryLink + @"\child", apply: true, token).AsTask());
            Assert.True(await session.DeleteFileAsync(directoryLink, apply: true, token));
            Assert.Equal(RemoteFileKind.Directory, (await session.StatAsync(directory2, token))!.Kind);
            var replacement = payload.AsMemory(0, 170_003);
            await session.WriteFileAsync(path, replacement, token);
            Assert.Equal(replacement.ToArray(), (await session.ReadFileAsync(path, token))!.Value.ToArray());
            Assert.True(await session.DeleteFileAsync(path, apply: true, token));
            Assert.Null(await session.ReadFileAsync(path, token));
        }
        finally
        {
            await SshFixture.RunAsync(session, $"Remove-Item -LiteralPath {Literal(directory)} -Recurse -Force");
        }

        async Task<string> HasInheritedUsersRule(string file) =>
            (await Run($$"""
                $rules = (Get-Acl -LiteralPath {{Literal(file)}}).GetAccessRules($false, $true, [Security.Principal.SecurityIdentifier])
                [bool]($rules | Where-Object { $_.IdentityReference.Value -eq 'S-1-5-32-545' -and $_.AccessControlType -eq 'Allow' })
                """)).StandardOutput.Trim();

        async Task<CommandResult> Run(string script)
        {
            var result = await session.ExecuteAsync(new ShellCommand(script), token);
            Assert.True(result.ExitCode == 0, result.StandardError);
            return result;
        }
    }

    [WindowsWinRmFact]
    public async Task EngineWritesSecretWithProtectedAclAndRedactedDiagnostics()
    {
        const string secretKey = "fixture-reference";
        const string value = "fixture-private-content";
        var target = Target();
        var transport = Transport();
        await using var session = await transport.OpenSessionAsync(target);
        var account = (await SshFixture.RunAsync(session, "[Security.Principal.WindowsIdentity]::GetCurrent().Name")).StandardOutput.Trim();
        var sid = (await SshFixture.RunAsync(session, "[Security.Principal.WindowsIdentity]::GetCurrent().User.Value")).StandardOutput.Trim();
        var directory = (await SshFixture.RunAsync(session,
            "(New-Item -ItemType Directory -Path (Join-Path $env:ProgramData ('Gantry-secret-' + [Guid]::NewGuid().ToString('N')))).FullName"))
            .StandardOutput.Trim();
        var path = directory + @"\credential";
        try
        {
            var access = new NtfsFileAccess([], [], [account, "SYSTEM"]);
            await DiagnoseStagedNtfsAccess(session, directory + @"\acl-probe", access);
            var provider = new InMemorySecretProvider("fixture", new Dictionary<string, string> { [secretKey] = value });
            var engine = new GantryEngine(transport, new CompositeSecretResolver([provider]));
            var request = SshFixture.Request(target, "Write fixture secret", graph =>
                graph.WriteSecretFile(graph.Platform.Windows(path), new SecretRef("fixture", secretKey),
                    graph.Platform.Windows(access), "Write credentials"));
            request = request with
            {
                Environment = request.Environment with { SecretProviders = [new SecretProviderConfig("fixture", "custom")] }
            };

            var first = await engine.ApplyAsync(request);
            SshFixture.AssertSuccess(first);
            Assert.Equal(StepOutcome.Changed, Assert.Single(first.Steps, step => step.Path[^1] == "Write credentials").Outcome);
            using (var secret = await session.ReadSecretFileAsync(path))
            {
                Assert.NotNull(secret);
                Assert.Equal(Encoding.UTF8.GetBytes(value), secret.Bytes.ToArray());
            }

            var acl = (await SshFixture.RunAsync(session, $$"""
                $acl = Get-Acl -LiteralPath {{Literal(path)}}
                $acl.AreAccessRulesProtected
                $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) |
                    Sort-Object { $_.IdentityReference.Value } |
                    ForEach-Object { $_.IdentityReference.Value + ':' + $_.FileSystemRights + ':' + $_.AccessControlType }
                """)).StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal("True", acl[0]);
            Assert.Equal(3, acl.Length);
            Assert.Contains("S-1-5-18:FullControl:Allow", acl);
            Assert.Contains(sid + ":FullControl:Allow", acl);

            var second = await engine.ApplyAsync(request);
            SshFixture.AssertSuccess(second);
            Assert.Equal(StepOutcome.Unchanged, Assert.Single(second.Steps, step => step.Path[^1] == "Write credentials").Outcome);
            var report = JsonSerializer.Serialize(new { first, second });
            Assert.DoesNotContain(value, report, StringComparison.Ordinal);
            Assert.DoesNotContain(secretKey, report, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))), report, StringComparison.Ordinal);
        }
        finally
        {
            await SshFixture.RunAsync(session, $"Remove-Item -LiteralPath {Literal(directory)} -Recurse -Force");
        }
    }

    private async Task DiagnoseStagedNtfsAccess(ITargetSession session, string path, NtfsFileAccess access)
    {
        var stage = await session.GetFileStagePathAsync(path, Guid.NewGuid());
        try
        {
            await session.StageFileAsync(stage, "ordinary ACL probe"u8.ToArray());
            var command = TargetCommands.SetNtfs(stage, access);
            var result = await session.ExecuteAsync(command with
            {
                Script = $$"""
                    try {
                    {{command.Script}}
                    } catch {
                        $exception = $_.Exception
                        $cause = $exception.GetBaseException()
                        # Subtract the opening try line to report a line in the original command.
                        $line = [Math]::Max(0, $_.InvocationInfo.ScriptLineNumber - 1)
                        'category={0}; type={1}; HResult={2}; cause={3}; causeHResult={4}; scriptLine={5}' -f `
                            $_.CategoryInfo.Category, $exception.GetType().FullName, $exception.HResult, `
                            $cause.GetType().FullName, $cause.HResult, $line
                        $global:LASTEXITCODE = 1
                    }
                    """
            });
            // Never include the raw remote output or error in the assertion.
            var diagnostics = result.StandardOutput.Trim();
            if (!Regex.IsMatch(diagnostics, @"\Acategory=[A-Za-z]+; type=[A-Za-z0-9_.]+; HResult=-?[0-9]+; cause=[A-Za-z0-9_.]+; causeHResult=-?[0-9]+; scriptLine=[0-9]+\z"))
                diagnostics = "no structured exception diagnostic";
            var failure = $"Staged NTFS access probe failed (exit {result.ExitCode}): {diagnostics}.";
            if (result.ExitCode != 0)
                output.WriteLine(failure);
            Assert.True(result.ExitCode == 0, failure);
            output.WriteLine("Staged NTFS access probe succeeded.");
        }
        finally
        {
            await session.DeleteStagedFileAsync(stage);
        }
    }

    [WindowsWinRmFact]
    public async Task Win32ServiceEnsureUpdatesStartupTypeAndIsIdempotent()
    {
        var target = Target();
        var transport = Transport();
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
                graph.ServiceAction(service, ServiceAction.Stop, "Stop service");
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

    private static TargetHost WinGetTarget() =>
        Target(Environment.GetEnvironmentVariable(FixturePrefix + "HOST")?.Trim() is { Length: > 0 } host
            ? host
            : "127.0.0.1");

    private static TargetHost Target(string host = "127.0.0.1") =>
        new("windows-winrm", host, TargetOs.Windows)
        {
            User = Setting("USER"),
            Elevate = true
        };

    private static WinRmTargetTransport Transport(bool loadUserProfile = false) => new(
        target => new UriBuilder(Uri.UriSchemeHttps, target.Address, 5986, "wsman").Uri,
        _ => new NetworkCredential(Setting("USER"), Setting("PASSWORD"), Setting("DOMAIN")),
        certificateSha256: _ => Setting("CERT_SHA256"))
    {
        LoadUserProfile = loadUserProfile
    };

    private static string Setting(string name) =>
        Environment.GetEnvironmentVariable(FixturePrefix + name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException("Missing " + FixturePrefix + name + ".");
}

internal sealed class WindowsWinRmFactAttribute : FactAttribute
{
    public WindowsWinRmFactAttribute()
    {
        // In the dedicated CI job, missing setup must fail tests rather than skip them.
        if (Environment.GetEnvironmentVariable("GANTRY_TEST_WINRM_REQUIRED") != "1" &&
            new[] { "USER", "PASSWORD", "DOMAIN", "CERT_SHA256" }.Any(name =>
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GANTRY_TEST_WINRM_" + name))))
            Skip = "Set GANTRY_TEST_WINRM_USER, PASSWORD, DOMAIN and CERT_SHA256 for an authenticated local HTTPS WinRM listener.";
    }
}
