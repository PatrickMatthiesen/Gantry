using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using Gantry.Core.Dsl;
using Gantry.Core.Abstractions;
using System.Text;
using System.Xml.Linq;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Host;
using Gantry.Transport.WinRm;
using PSWSMan.Lib;
using Xunit;
using static PSWSMan.Lib.WSManNamespace;

namespace Gantry.Tests;

public sealed class WinRmTests
{
    private static readonly TargetHost Target = new("test", "localhost", TargetOs.Windows);
    private static readonly Uri Endpoint = new("https://localhost:5986/wsman");

    [Theory]
    [InlineData("http://localhost:5985/wsman")]
    [InlineData("https://user:password@localhost:5986/wsman")]
    [InlineData("https://localhost:5985/wsman")]
    [InlineData("https://localhost:5986/wsman?password=secret")]
    [InlineData("https://localhost:5986/wsman#fragment")]
    [InlineData("https://localhost:443/wsman")]
    public async Task UnsupportedEndpointIsRejectedBeforeCreatingHandler(string uri)
    {
        var transport = new WinRmTargetTransport(_ => new Uri(uri),
            (Func<TargetHost, HttpMessageHandler>)(_ => throw new InvalidOperationException("Unexpected connection.")));
        await Assert.ThrowsAsync<NotSupportedException>(() => transport.OpenSessionAsync(Target).AsTask());
    }

    [WinRmPowerShellFact]
    public async Task RootAndChildUseIndependentPersistentInterpreters()
    {
        // The mock dispatches Send/Receive to a local pwsh process, never to a Windows host.
        var handlers = new List<LocalWinRs>();
        var transport = new WinRmTargetTransport(_ => Endpoint, _ =>
        {
            var server = new LocalWinRs();
            handlers.Add(server);
            return server;
        });

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        await using (var session = await transport.OpenSessionAsync(Target, token))
        {
            var assignment = await session.ExecuteAsync(new ShellCommand("$gantryTestValue = 'persistent'"), token);
            Assert.Equal(0, assignment.ExitCode);
            var read = await session.ExecuteAsync(new ShellCommand("$gantryTestValue"), token);
            Assert.Equal("persistent", read.StandardOutput.Trim());
            var error = await session.ExecuteAsync(new ShellCommand("throw 'expected error'"), token);
            Assert.NotEqual(0, error.ExitCode);
            Assert.Contains("expected error", error.StandardError);

            await using (var child = await session.OpenChildSessionAsync("child", cancellationToken: token))
            {
                var isolated = await child.ExecuteAsync(new ShellCommand("$null -eq $gantryTestValue"), token);
                Assert.Equal("True", isolated.StandardOutput.Trim());
                await child.ExecuteAsync(new ShellCommand("$gantryTestValue = 'child'"), token);
                Assert.Equal("child", (await child.ExecuteAsync(new ShellCommand("$gantryTestValue"), token)).StandardOutput.Trim());
            }
            var stillPresent = await session.ExecuteAsync(new ShellCommand("$gantryTestValue"), token);
            Assert.Equal("persistent", stillPresent.StandardOutput.Trim());
        }
        Assert.Equal(2, handlers.Count);
        foreach (var h in handlers)
        {
            Assert.Equal(1, h.Actions.Count(a => a == WSManAction.Create));
            Assert.Equal("TRUE", Assert.Single(h.NoProfileOptions));
            Assert.Equal(1, h.Actions.Count(a => a == WSManAction.Command));
            Assert.Equal(1, h.Actions.Count(a => a == WSManAction.Delete));
            Assert.Contains(WSManAction.Send, h.Actions);
            Assert.Contains(WSManAction.Receive, h.Actions);
        }
    }

    [WinRmPowerShellFact]
    public async Task CaseInsensitiveDuplicateEnvironmentNamesAreRejectedBeforeDispatch()
    {
        var handler = new LocalWinRs();
        var transport = new WinRmTargetTransport(_ => Endpoint, _ => handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        await using var session = await transport.OpenSessionAsync(Target, token);
        var setup = await session.ExecuteAsync(new ShellCommand("$env:GANTRY_DUPLICATE = 'original'"), token);
        Assert.Equal(0, setup.ExitCode);
        var actions = handler.Actions.ToArray();

        await Assert.ThrowsAsync<ArgumentException>(() => session.ExecuteAsync(new ShellCommand(
            "$env:GANTRY_DUPLICATE", new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["GANTRY_DUPLICATE"] = "temporary",
                ["gantry_duplicate"] = "different"
            }), token).AsTask());
        Assert.Equal(actions, handler.Actions.ToArray());

        var read = await session.ExecuteAsync(new ShellCommand("$env:GANTRY_DUPLICATE"), token);
        Assert.Equal(0, read.ExitCode);
        Assert.Equal("original", read.StandardOutput.Trim());
    }

    [WinRmPowerShellFact]
    public async Task FramedPowerShellPreservesUnicodeLineSeparators()
    {
        var transport = new WinRmTargetTransport(_ => Endpoint, _ => new LocalWinRs());
        const string value = "a\u0085b\u2028c\u2029d\r\ne\vf\fg";
        const string path = "C:\\fixture\u2028path\u2029name.txt";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var session = await transport.OpenSessionAsync(Target, deadline.Token);
        var result = await Assert.IsType<WinRmTargetSession>(session).ExecuteFileAsync(new ShellCommand(
            $"[Console]::Write({ShellProtocol.QuotePowerShell(value)}); " +
            "[Console]::Write($env:GANTRY_UNICODE); " +
            $"[Console]::Write({ShellProtocol.QuotePowerShell(path)})",
            new Dictionary<string, string> { ["GANTRY_UNICODE"] = value }), deadline.Token);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(value + value + path, result.StandardOutput);
    }

    [WinRmPowerShellFact]
    public Task FramedPowerShellSeparatesErrorsAndPreservesFormattingAndStatus() =>
        AssertPowerShellFramingAsync("pwsh");

    private static async Task AssertPowerShellFramingAsync(string interpreter)
    {
        var transport = new WinRmTargetTransport(_ => Endpoint, _ => new LocalWinRs { Interpreter = interpreter });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        await using var session = await transport.OpenSessionAsync(Target, token);

        const string rows = "[pscustomobject]@{ Name = 'first'; Count = 1 }; [pscustomobject]@{ Name = 'second'; Count = 2 }";
        var expected = await session.ExecuteAsync(new ShellCommand($"& {{ {rows} }} | Format-Table"), token);
        Assert.Equal(0, expected.ExitCode);
        Assert.Contains("first", expected.StandardOutput);
        Assert.Contains("second", expected.StandardOutput);
        Assert.Contains("Count", expected.StandardOutput);
        var direct = await session.ExecuteAsync(new ShellCommand(
            "[Console]::Error.Write('direct-only'); 'success'"), token);
        Assert.Equal(0, direct.ExitCode);
        Assert.Equal("success", direct.StandardOutput.Trim());
        Assert.Equal("direct-only", direct.StandardError);

        var nonTerminating = await session.ExecuteAsync(new ShellCommand(
            $"Write-Error 'nonterminating-error'; & {{ {rows} }} | Format-Table"), token);
        Assert.Equal(1, nonTerminating.ExitCode);
        Assert.Equal(expected.StandardOutput, nonTerminating.StandardOutput);
        Assert.Contains("nonterminating-error", nonTerminating.StandardError);

        var terminating = await session.ExecuteAsync(new ShellCommand(
            "'before-throw'; Write-Error 'terminating-error' -ErrorAction Stop; 'unreachable'"), token);
        Assert.Equal(1, terminating.ExitCode);
        Assert.Equal("before-throw", terminating.StandardOutput.Trim());
        Assert.Contains("terminating-error", terminating.StandardError);

        var native = OperatingSystem.IsWindows()
            ? """cmd.exe /d /c "echo native-out& echo native-error 1>&2& exit /b 23" """
            : """sh -c 'echo native-out; echo native-error >&2; exit 23' """;
        var nativeFailure = await session.ExecuteAsync(new ShellCommand(
            $"'pipeline-out'; [Console]::Error.WriteLine('direct-error'); {native}"), token);
        Assert.Equal(23, nativeFailure.ExitCode);
        Assert.Contains("pipeline-out", nativeFailure.StandardOutput);
        Assert.Contains("native-out", nativeFailure.StandardOutput);
        Assert.DoesNotContain("native-error", nativeFailure.StandardOutput);
        Assert.DoesNotContain("direct-error", nativeFailure.StandardOutput);
        Assert.Contains("native-error", nativeFailure.StandardError);
        Assert.Contains("direct-error", nativeFailure.StandardError);

        var nativeSuccess = await session.ExecuteAsync(new ShellCommand(
            native.Replace("23", "0", StringComparison.Ordinal)), token);
        Assert.Equal(1, nativeSuccess.ExitCode);
        Assert.Equal("native-out", nativeSuccess.StandardOutput.Trim());
        Assert.Contains("native-error", nativeSuccess.StandardError);

        Assert.Equal(0, (await session.ExecuteAsync(new ShellCommand(
            "$env:GANTRY_FRAMING_TEST = 'original'"), token)).ExitCode);
        var scoped = await session.ExecuteAsync(new ShellCommand(
            "$gantryFramingState = 'retained'; [Console]::Error.Write('scoped-error'); $env:GANTRY_FRAMING_TEST",
            new Dictionary<string, string> { ["GANTRY_FRAMING_TEST"] = "temporary" }), token);
        Assert.Equal(0, scoped.ExitCode);
        Assert.Equal("temporary", scoped.StandardOutput.Trim());
        Assert.Equal("scoped-error", scoped.StandardError);
        var restored = await session.ExecuteAsync(new ShellCommand(
            "$gantryFramingState; $env:GANTRY_FRAMING_TEST"), token);
        Assert.Equal(0, restored.ExitCode);
        Assert.Equal(new[] { "retained", "original" }, restored.StandardOutput.Trim().Split(
            ['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        Assert.Empty(restored.StandardError);
    }

    [WinRmPowerShellFact]
    public Task WinRmBoundsDiagnosticCapture() => AssertBoundedDiagnosticsAsync("pwsh");

    [Fact]
    public async Task WindowsPowerShell51PreservesFramingAndBoundsDiagnosticCapture()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var interpreter = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        await AssertPowerShellFramingAsync(interpreter);
        await AssertBoundedDiagnosticsAsync(interpreter);
    }

    private static async Task AssertBoundedDiagnosticsAsync(string interpreter)
    {
        var handler = new LocalWinRs { Interpreter = interpreter, ReceiveChunkSize = 8192 };
        var transport = new WinRmTargetTransport(_ => Endpoint, _ => handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        await using var session = await transport.OpenSessionAsync(Target, token);
        const int limit = ShellProtocol.WinRmDiagnosticLimit;
        var exact = await session.ExecuteAsync(new ShellCommand(
            $"[Console]::Error.Write('x' * {limit - 4}); [Console]::Error.Write([char[]]'abc', 1, 2); " +
            "[Console]::Error.Write([char]'!'); " +
            "[Console]::Error.Write('{0}', 'a', [Text.StringBuilder]::new('bc')); 'success'"), token);
        Assert.Equal(0, exact.ExitCode);
        Assert.Equal("success", exact.StandardOutput.Trim());
        Assert.Equal(limit, exact.StandardError.Length);
        Assert.EndsWith("bc!a", exact.StandardError);

        var formatted = await session.ExecuteAsync(new ShellCommand("""
            [Console]::Error.Write('{0}:{1:D2}', 'part', 7)
            try { [Console]::Error.Write('partial {2}', 'missing') } catch {}
            [Console]::Error.Write([object][Text.StringBuilder]::new('-'))
            [Console]::Error.WriteLine(' {0}', [Text.StringBuilder]::new('done'))
            """), token);
        Assert.Equal(0, formatted.ExitCode);
        Assert.Equal("part:07- done" + Environment.NewLine, formatted.StandardError);

        // A worker must be able to write while the interpreter waits for it.
        var worker = await session.ExecuteAsync(new ShellCommand("""
            $write = [Action[object]]::CreateDelegate([Action[object]], [Console]::Error, 'WriteLine')
            $task = [Threading.Tasks.Task]::Factory.StartNew($write, [object]'async')
            if (!$task.Wait(5000)) { throw 'Worker blocked' }
            [Console]::Error.Write('done')
            """), token);
        Assert.Equal(0, worker.ExitCode);
        Assert.Equal("async" + Environment.NewLine + "done", worker.StandardError);

        // Windows PowerShell's normal formatter expands the calling script and
        // repeatedly copies a long error ID even when the message is short.
        var context = await session.ExecuteAsync(new ShellCommand("""
            $longId = 'id-' + ('x' * 1048577)
            $source = 'Write-Error short -ErrorId $longId -Category InvalidData -RecommendedAction retry; # script-context'
            . ([scriptblock]::Create($source + ('y' * 1048577)))
            """), token);
        Assert.Equal(1, context.ExitCode);
        Assert.Empty(context.StandardOutput);
        Assert.Contains("short", context.StandardError);
        Assert.Contains("InvalidData", context.StandardError);
        Assert.DoesNotContain("id-", context.StandardError);
        Assert.Contains("retry", context.StandardError);
        Assert.DoesNotContain("script-context", context.StandardError);

        foreach (var script in new[]
        {
            $"[Console]::Error.Write('x' * {limit + 1}); Write-Error 'secret-record'",
            $"[Console]::Error.WriteLine('x' * {limit})",
            $"[Console]::Error.WriteLine('prefix {{0}}', ('x' * {limit + 1}))",
            $"[Console]::Error.WriteLine(('{{0:' + ('x' * {limit}) + '}}'), 'short')",
            $"[Console]::Error.WriteLine([object][Text.StringBuilder]::new('x' * {limit + 1}))",
            $"[Console]::Error.Write('{{0}}', [object][Text.StringBuilder]::new('x' * {limit + 1}))",
            $"[Console]::Error.Write('{{0}}{{0}}{{0}}', ('x' * {limit / 2}))",
            $"[Console]::Error.Write('x' * {limit}); [Console]::Error.Write([char]'!')",
            $"[Console]::Error.WriteLine('secret-direct'); Write-Error ('y' * {limit + 1})",
            "1..17 | ForEach-Object { Write-Error ('y' * 65536) -ErrorAction Continue }"
        })
        {
            var before = handler.ReceivedBytes;
            var error = await Assert.ThrowsAsync<IOException>(() => session.ExecuteAsync(new ShellCommand(
                $"'secret-stdout'; {script}; $afterOverflow = 'retained'",
                new Dictionary<string, string> { ["GANTRY_LIMIT_TEST"] = "secret-env" }), token).AsTask());
            Assert.Equal("WinRM diagnostic output exceeds the configured limit.", error.Message);
            Assert.Null(error.InnerException);
            // The framed stream should contain only the markers and normal stdout.
            Assert.InRange(handler.ReceivedBytes - before, 1, 256);
            var next = await session.ExecuteAsync(new ShellCommand(
                "$afterOverflow; $env:GANTRY_LIMIT_TEST; [Console]::Error.Write('direct'); Write-Error 'normal-error'"), token);
            Assert.Equal(1, next.ExitCode);
            Assert.Equal("retained", next.StandardOutput.Trim());
            Assert.StartsWith("direct", next.StandardError);
            Assert.Contains("normal-error", next.StandardError);
            Assert.DoesNotContain("secret", next.StandardError);
        }
        Assert.Single(handler.ShellIds);
    }

    [WinRmPowerShellFact]
    public async Task ForcedCancellationLeavesNoDiagnosticFileAfterAnError()
    {
        var directory = Directory.CreateTempSubdirectory("gantry-winrm-cancel-");
        try
        {
            var temp = directory.CreateSubdirectory("temp");
            var marker = Path.Combine(directory.FullName, "error-emitted");
            var handler = new LocalWinRs { TempDirectory = temp.FullName };
            var transport = new WinRmTargetTransport(_ => Endpoint, _ => handler);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var token = deadline.Token;
            await using var session = await transport.OpenSessionAsync(Target, token);
            var tempProbe = await session.ExecuteAsync(new ShellCommand("[IO.Path]::GetTempPath()"), token);
            Assert.Equal(temp.FullName, Path.TrimEndingDirectorySeparator(tempProbe.StandardOutput.Trim()));
            // pwsh can create a host IPC socket at startup, unrelated to stderr.
            var initialFiles = temp.GetFiles().Select(file => file.Name).ToHashSet();

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var execution = session.ExecuteAsync(new ShellCommand(
                $"[Console]::Error.Write('x' * {ShellProtocol.WinRmDiagnosticLimit + 1}); " +
                "Write-Error 'diagnostic-before-cancel' -ErrorAction Continue; " +
                $"[void][IO.Directory]::CreateDirectory({ShellProtocol.QuotePowerShell(marker)}); " +
                "Start-Sleep -Seconds 60"), cancellation.Token).AsTask();
            // The interpreter creates the marker only after emitting an error.
            // Cancel while it is still running rather than allowing finally to run.
            while (!Directory.Exists(marker))
            {
                Assert.False(execution.IsCompleted);
                await Task.Delay(25, token);
            }
            Assert.False(execution.IsCompleted);
            var inFlightFiles = temp.GetFiles();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution.WaitAsync(token));
            Assert.Contains(WSManAction.Signal, handler.Actions);
            Assert.True(handler.Disposed);
            Assert.DoesNotContain(inFlightFiles, file => !initialFiles.Contains(file.Name));
            Assert.DoesNotContain(temp.GetFiles(), file => !initialFiles.Contains(file.Name));
        }
        finally { directory.Delete(recursive: true); }
    }

    [WinRmPowerShellFact]
    public async Task LargeFileChannelPayloadSurvivesFragmentedResponsesAndBuffersAreZeroed()
    {
        var handlers = new List<LocalWinRs>();
        var transport = new WinRmTargetTransport(_ => Endpoint, _ =>
        {
            var handler = new LocalWinRs { ReceiveChunkSize = 1021 };
            handlers.Add(handler);
            return handler;
        });

        var payload = new byte[180_031];
        new Random(731).NextBytes(payload);
        const string secret = "fixture-secret-output-must-not-leak";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        await using (var session = await transport.OpenSessionAsync(Target, token))
        {
            // Exercise the same stdin handshake and frame decoder as StageFileAsync,
            // without Windows ACLs or NTFS dependencies.
            var implementation = Assert.IsType<WinRmTargetSession>(session);
            var write = await implementation.ExecuteFileAsync(new ShellCommand($$"""
                $global:mockPayload = [IO.MemoryStream]::new()
                $remaining = {{payload.Length}}
                [Console]::Write($__gantryPayloadReady)
                [Console]::Out.Flush()
                while ($remaining -gt 0) {
                    $count = [Math]::Min($remaining, {{ShellProtocol.PowerShellPayloadChunkSize}})
                    $width = 4 * [int][Math]::Ceiling($count / 3.0)
                    $encoded = [char[]]::new($width)
                    if ([Console]::In.ReadBlock($encoded, 0, $width) -ne $width) { throw 'Incomplete transfer' }
                    $bytes = [Convert]::FromBase64CharArray($encoded, 0, $width)
                    $global:mockPayload.Write($bytes, 0, $bytes.Length)
                    $remaining -= $count
                }
                [Console]::Write('{{secret}}')
                """), token, payload);
            Assert.Equal(0, write.ExitCode);
            Assert.Empty(write.StandardOutput);
            Assert.Empty(write.StandardError);

            using var content = await implementation.ReadFilePayloadAsync(new ShellCommand(
                "[Console]::Write([Convert]::ToBase64String($global:mockPayload.ToArray()))"), token);
            Assert.NotNull(content);
            Assert.Equal(payload, content.Bytes.ToArray());
            var buffer = content.Bytes;
            content.Dispose();
            Assert.Equal(new byte[payload.Length], buffer.ToArray());
            var fileChannel = Assert.Single(handlers.Skip(1));
            Assert.True(fileChannel.Actions.Count(a => a == WSManAction.Send) > 10);
            Assert.True(fileChannel.Actions.Count(a => a == WSManAction.Receive) > 10);

            var malformed = await Assert.ThrowsAsync<InvalidDataException>(() =>
                implementation.ReadFilePayloadAsync(new ShellCommand($"[Console]::Write('{secret}')"), token).AsTask());
            Assert.DoesNotContain(secret, malformed.ToString());
            Assert.True(fileChannel.Disposed);
            Assert.Equal(0, (await session.ExecuteAsync(new ShellCommand("'root remains available'"), token)).ExitCode);
        }
        Assert.All(handlers, handler =>
        {
            Assert.Equal(1, handler.Actions.Count(a => a == WSManAction.Delete));
            Assert.True(handler.Disposed);
        });
    }

    [Theory]
    [InlineData(null, "localhost", false)]
    [InlineData("mismatch", "localhost", false)]
    [InlineData("match", "localhost", true)]
    [InlineData("match", "not-localhost.example", false)]
    public async Task TlsRequiresTrustOrMatchingSha256Pin(string? pinMode, string dnsName, bool accepted)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={dnsName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(dnsName);
        request.CertificateExtensions.Add(san.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5));
        // Schannel cannot consistently use ephemeral private keys. Import the
        // generated test certificate with the ordinary, dispose-owned key storage.
        var pkcs12 = generated.Export(X509ContentType.Pkcs12);
        using var certificate = ImportTestCertificate(pkcs12);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Assert.NotEqual(Endpoint.Port, port);
        var server = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
            using var ssl = new SslStream(connection.GetStream());
            try
            {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate
                }, timeout.Token);
                // Only a certificate accepted by the client permits an HTTP request.
                // Return a fixed HTTP failure instead of simulating the entire WinRM service.
                using var reader = new StreamReader(ssl, Encoding.ASCII, leaveOpen: true);
                var line = await reader.ReadLineAsync(timeout.Token);
                if (line is null)
                    return false;
                Assert.StartsWith("POST /wsman HTTP/", line);
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(timeout.Token))) { }
                await ssl.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), timeout.Token);
                await ssl.FlushAsync(timeout.Token);
                return true;
            }
            catch (AuthenticationException) when (!accepted) { return false; }
            catch (IOException) when (!accepted) { return false; }
        });
        const string username = "gantry-fake-user";
        const string password = "gantry-fake-secret";
        var pin = pinMode switch
        {
            "match" => certificate.GetCertHashString(HashAlgorithmName.SHA256),
            "mismatch" => new string('0', 64),
            _ => null
        };
        // Configure the real handler against the production endpoint. The loopback
        // request tests TLS only, and credentials must not match the ephemeral URI.
        using var handler = WinRmTargetTransport.CreateHandler(Endpoint,
            new NetworkCredential(username, password), WinRmAuthentication.Integrated, pin);
        var testUri = new Uri($"https://localhost:{port}/wsman");
        Assert.NotNull(handler.Credentials);
        Assert.Null(handler.Credentials.GetCredential(testUri, "NTLM"));
        Assert.Null(handler.Credentials.GetCredential(testUri, "Negotiate"));
        using var client = new HttpClient(handler);
        if (accepted)
        {
            try
            {
                using var response = await client.PostAsync(testUri, null, timeout.Token);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            }
            catch
            {
                // Report the server-side authentication failure rather than only
                // the client's EOF when Schannel cannot establish TLS.
                await server;
                throw;
            }
        }
        else
        {
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.PostAsync(testUri, null, timeout.Token));
            Assert.Equal(HttpRequestError.SecureConnectionError, error.HttpRequestError);
            Assert.DoesNotContain(username, error.ToString());
            Assert.DoesNotContain(password, error.ToString());
        }
        Assert.False(timeout.IsCancellationRequested);
        Assert.Equal(accepted, await server);

        static X509Certificate2 ImportTestCertificate(byte[] encoded)
        {
            try { return X509CertificateLoader.LoadPkcs12(encoded, (string?)null, X509KeyStorageFlags.UserKeySet); }
            finally { CryptographicOperations.ZeroMemory(encoded); }
        }
    }

    [Theory]
    [InlineData(WinRmAuthentication.Integrated, true, true)]
    [InlineData(WinRmAuthentication.Ntlm, true, false)]
    [InlineData(WinRmAuthentication.Negotiate, false, true)]
    public void AuthenticationDoesNotAllowPlaintextFallbackOrRedirects(WinRmAuthentication mode, bool ntlm, bool negotiate)
    {
        using var handler = WinRmTargetTransport.CreateHandler(Endpoint,
            new NetworkCredential("fixture-user", "fixture-password", "fixture-domain"), mode, null);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.False(handler.UseCookies);
        Assert.False(handler.PreAuthenticate);
        Assert.Null(handler.Credentials!.GetCredential(Endpoint, "Basic"));
        Assert.Null(handler.Credentials.GetCredential(Endpoint, "Digest"));
        Assert.Null(handler.Credentials.GetCredential(new Uri("https://different.example:5986/wsman"), "Negotiate"));
        Assert.Equal(ntlm, handler.Credentials.GetCredential(Endpoint, "NTLM") is not null);
        Assert.Equal(negotiate, handler.Credentials.GetCredential(Endpoint, "Negotiate") is not null);
        Assert.Null(handler.Credentials.GetCredential(new Uri("https://different.example:5986/wsman"), "NTLM"));
        if (OperatingSystem.IsLinux())
            Assert.True(AppContext.TryGetSwitch("System.Net.Security.UseManagedNtlm", out var enabled) && enabled);
    }

    [Fact]
    public void BasicIsExplicitAndOnlyForValidatedHttpsEndpoint()
    {
        var credentials = new NetworkCredential("fixture-user", "fixture-password");
        using var handler = WinRmTargetTransport.CreateHandler(Endpoint, credentials, WinRmAuthentication.Basic, null);
        Assert.NotNull(handler.Credentials!.GetCredential(Endpoint, "Basic"));
        Assert.Null(handler.Credentials.GetCredential(Endpoint, "NTLM"));
        Assert.Null(handler.Credentials.GetCredential(Endpoint, "Negotiate"));
        Assert.Null(handler.Credentials.GetCredential(new Uri("http://localhost:5985/wsman"), "Basic"));
        Assert.Null(handler.Credentials.GetCredential(new Uri("https://different.example:5986/wsman"), "Basic"));
        Assert.Null(handler.Credentials.GetCredential(new Uri("https://localhost:5986/wsman/other"), "Basic"));
        Assert.Throws<NotSupportedException>(() =>
            WinRmTargetTransport.CreateHandler(new Uri("http://localhost:5985/wsman"), credentials, WinRmAuthentication.Basic, null));
    }

    [Fact]
    public void PinDoesNotWaiveMissingChainStatusOrCertificateValidity()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5));
        using var chain = new X509Chain();
        var pin = certificate.GetCertHash(HashAlgorithmName.SHA256);
        Assert.True(WinRmTargetTransport.ValidatePinnedCertificate(certificate, chain, SslPolicyErrors.None, pin));
        Assert.False(WinRmTargetTransport.ValidatePinnedCertificate(certificate, chain, SslPolicyErrors.RemoteCertificateChainErrors, pin));
        Assert.False(WinRmTargetTransport.ValidatePinnedCertificate(certificate, null, SslPolicyErrors.RemoteCertificateChainErrors, pin));
        using var expired = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.False(WinRmTargetTransport.ValidatePinnedCertificate(expired, null, SslPolicyErrors.None,
            expired.GetCertHash(HashAlgorithmName.SHA256)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-pin")]
    public void MalformedCertificatePinIsRejected(string pin)
    {
        Assert.Throws<ArgumentException>(() => WinRmTargetTransport.CreateHandler(Endpoint,
            new NetworkCredential("fixture-user", "fixture-password"), WinRmAuthentication.Basic, pin));
    }

    [Fact]
    public void ExplicitCredentialsAreRequired()
    {
        Assert.Throws<ArgumentException>(() => WinRmTargetTransport.CreateHandler(Endpoint,
            CredentialCache.DefaultNetworkCredentials, WinRmAuthentication.Ntlm, null));
        Assert.Throws<ArgumentException>(() => WinRmTargetTransport.CreateHandler(Endpoint,
            new NetworkCredential("", "fixture-password"), WinRmAuthentication.Basic, null));
    }

    [Theory]
    [InlineData(WinRmAuthentication.Integrated, null)]
    [InlineData(WinRmAuthentication.Integrated, "")]
    [InlineData(WinRmAuthentication.Integrated, " \t\r\n")]
    [InlineData(WinRmAuthentication.Ntlm, null)]
    [InlineData(WinRmAuthentication.Ntlm, "")]
    [InlineData(WinRmAuthentication.Ntlm, " \t\r\n")]
    [InlineData(WinRmAuthentication.Negotiate, null)]
    [InlineData(WinRmAuthentication.Negotiate, "")]
    [InlineData(WinRmAuthentication.Negotiate, " \t\r\n")]
    public void IntegratedAuthenticationRequiresExplicitPassword(WinRmAuthentication mode, string? password)
    {
        Assert.Throws<ArgumentException>(() => WinRmTargetTransport.CreateHandler(Endpoint,
            new NetworkCredential("fixture-user", password), mode, null));
        using var basic = WinRmTargetTransport.CreateHandler(Endpoint,
            new NetworkCredential("fixture-user", password), WinRmAuthentication.Basic, null);
        Assert.NotNull(basic.Credentials!.GetCredential(Endpoint, "Basic"));
        Assert.Null(basic.Credentials.GetCredential(Endpoint, "Negotiate"));
        Assert.Null(basic.Credentials.GetCredential(Endpoint, "NTLM"));
    }

    [Fact]
    public async Task CredentialProviderFailureDoesNotExposeProviderException()
    {
        var transport = new WinRmTargetTransport(_ => Endpoint,
            (Func<TargetHost, NetworkCredential>)(_ => throw new InvalidOperationException("private-credential-value")));
        var error = await Record.ExceptionAsync(() => transport.OpenSessionAsync(Target).AsTask());
        Assert.NotNull(error);
        Assert.DoesNotContain("private-credential-value", error.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DtdAndMalformedXmlAreRejectedWithoutExposingResponse(bool useDtd)
    {
        // For the DTD case, prefix an otherwise valid CreateResponse.
        var handler = new LocalWinRs
        {
            TransformCreateResponse = xml => useDtd
                ? "<!DOCTYPE Envelope [<!ENTITY value 'private-soap-value'>]>" + xml
                : "<data>private-soap-value"
        };
        var transport = new WinRmTargetTransport(_ => Endpoint, _ => handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var error = await Record.ExceptionAsync(() => transport.OpenSessionAsync(Target, deadline.Token).AsTask());
        Assert.NotNull(error);
        Assert.DoesNotContain("private-soap-value", error.ToString());
        Assert.DoesNotContain(WSManAction.Command, handler.Actions);
        Assert.True(handler.Disposed);
    }

    [WinRmPowerShellFact]
    public async Task ReceiveHttpErrorRetainsStatusButNotResponseDetails()
    {
        var handler = new LocalWinRs();
        var transport = new WinRmTargetTransport(_ => Endpoint, _ => handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var session = await transport.OpenSessionAsync(Target, deadline.Token);
        handler.OverrideResponse = (action, _) => action == WSManAction.Receive
            ? new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new StringContent("private-response-value")
            }
            : null;
        var error = await Assert.ThrowsAsync<IOException>(() =>
            session.ExecuteAsync(new ShellCommand("'unused'"), deadline.Token).AsTask());
        Assert.Equal("Unexpected WinRM HTTP response status 502.", error.Message);
        Assert.DoesNotContain("private-response-value", error.ToString());
        Assert.True(handler.Disposed);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task HttpAuthenticationFailuresAreNotRetried(HttpStatusCode status)
    {
        var handler = new LocalWinRs
        {
            OverrideResponse = (_, _) => new HttpResponseMessage(status)
            {
                Content = new StringContent("private-auth-response")
            }
        };
        var transport = new WinRmTargetTransport(_ => Endpoint, _ => handler);
        var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => transport.OpenSessionAsync(Target).AsTask());
        Assert.Equal("WinRM authentication or authorization failed.", error.Message);
        Assert.DoesNotContain("private-auth-response", error.ToString());
        Assert.Equal(new[] { WSManAction.Create }, handler.Actions);
        Assert.True(handler.Disposed);
    }

    [Fact]
    public async Task RawIoErrorDoesNotExposeTransportDetails()
    {
        var handler = new LocalWinRs
        {
            OverrideResponse = (_, _) => throw new IOException("private-io-value")
        };
        var transport = new WinRmTargetTransport(_ => Endpoint, _ => handler);
        var error = await Assert.ThrowsAsync<IOException>(() => transport.OpenSessionAsync(Target).AsTask());
        Assert.Equal("WinRM received an invalid or incomplete response.", error.Message);
        Assert.DoesNotContain("private-io-value", error.ToString());
    }

    [Fact]
    public async Task HttpsErrorReportsOnlySafeCategory()
    {
        var handler = new LocalWinRs
        {
            OverrideResponse = (_, _) => throw new HttpRequestException(HttpRequestError.SecureConnectionError,
                "private-http-value", new IOException("private-inner-value"))
        };
        var transport = new WinRmTargetTransport(_ => Endpoint, _ => handler);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => transport.OpenSessionAsync(Target).AsTask());
        Assert.Equal(HttpRequestError.SecureConnectionError, error.HttpRequestError);
        Assert.Equal("WinRM HTTPS request failed (SecureConnectionError).", error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("private-", error.ToString());
    }

    [Fact]
    public async Task OperationTimeoutSoapFaultIsNotRetriedForCreate()
    {
        var handler = new LocalWinRs { OverrideResponse = (_, related) => OperationTimeoutFault(related) };
        var transport = new WinRmTargetTransport(_ => Endpoint, _ => handler);
        var error = await Assert.ThrowsAsync<IOException>(() => transport.OpenSessionAsync(Target).AsTask());
        Assert.Equal("WinRM returned SOAP fault 0x80338029.", error.Message);
        Assert.Equal(new[] { WSManAction.Create }, handler.Actions);
        Assert.True(handler.Disposed);
    }

    [Theory]
    [InlineData(150 * 1024, "WinRM returned SOAP fault 0x80338029.")]
    [InlineData(150 * 1024 + 1, "WinRM response exceeds the envelope limit.")]
    public async Task ResponseStreamEnforcesEnvelopeLimitWithoutContentLength(int size, string message)
    {
        var handler = new LocalWinRs
        {
            OverrideResponse = (_, related) =>
            {
                using var fault = OperationTimeoutFault(related);
                var bytes = Encoding.UTF8.GetBytes(fault.Content.ReadAsStringAsync().GetAwaiter().GetResult().PadRight(size));
                Assert.Equal(size, bytes.Length);
                var content = new StreamContent(new NonSeekableMemoryStream(bytes));
                content.Headers.ContentType = new("application/soap+xml");
                Assert.Null(content.Headers.ContentLength);
                return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = content };
            }
        };
        var transport = new WinRmTargetTransport(_ => Endpoint, _ => handler);
        var error = await Assert.ThrowsAsync<IOException>(() => transport.OpenSessionAsync(Target).AsTask());
        Assert.Equal(message, error.Message);
        Assert.Equal(new[] { WSManAction.Create }, handler.Actions);
        Assert.True(handler.Disposed);
    }

    private sealed class NonSeekableMemoryStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    [WinRmPowerShellFact]
    public async Task OperationTimeoutSoapFaultIsRetriedForReceive()
    {
        var handler = new LocalWinRs();
        var transport = new WinRmTargetTransport(_ => Endpoint, _ => handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var session = await transport.OpenSessionAsync(Target, deadline.Token);
        var faultCount = 0;
        handler.OverrideResponse = (action, related) => action == WSManAction.Receive && faultCount++ == 0
            ? OperationTimeoutFault(related)
            : null;
        var result = await session.ExecuteAsync(new ShellCommand("'receive retry worked'"), deadline.Token);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("receive retry worked", result.StandardOutput.Trim());
        Assert.True(faultCount >= 2);
    }

    private static HttpResponseMessage OperationTimeoutFault(string relatesTo)
    {
        var fault = new XElement(s + "Envelope",
            new XElement(s + "Header", new XElement(wsa + "Action", WSManAction.Fault),
                new XElement(wsa + "RelatesTo", relatesTo)),
            new XElement(s + "Body", new XElement(s + "Fault",
                new XElement(s + "Code", new XElement(s + "Value", "Receiver")),
                new XElement(s + "Reason", new XElement(s + "Text", new XAttribute(xml + "lang", "en-US"), "Operation timeout")),
                new XElement(s + "Detail", new XElement(wsmanfault + "WSManFault",
                    new XAttribute("Code", 0x80338029u))))));
        return new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent(fault.ToString(), Encoding.UTF8, "application/soap+xml")
        };
    }

    [WinRmPowerShellFact]
    public async Task CancellationDuringReceiveClosesAndDisposesShell()
        => await AssertInterruptedReceiveClosesShell(externalCancellation: true);

    [WinRmPowerShellFact]
    public async Task CommandTimeoutDuringReceiveClosesAndDisposesShell()
        => await AssertInterruptedReceiveClosesShell(externalCancellation: false);

    private static async Task AssertInterruptedReceiveClosesShell(bool externalCancellation)
    {
        var handler = new LocalWinRs();
        var transport = new WinRmTargetTransport(_ => Endpoint, _ => handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var session = await transport.OpenSessionAsync(Target, deadline.Token);
        handler.StallReceive = true;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var execute = session.ExecuteAsync(new ShellCommand("'unused'",
            Timeout: externalCancellation ? TimeSpan.FromSeconds(20) : TimeSpan.FromSeconds(1)), cancellation.Token).AsTask();
        await handler.ReceiveStalled.Task.WaitAsync(deadline.Token);
        if (externalCancellation)
            cancellation.Cancel();
        var error = await Record.ExceptionAsync(async () => await execute.WaitAsync(deadline.Token));
        Assert.NotNull(error);
        if (externalCancellation)
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        else
            Assert.True(error is TimeoutException or OperationCanceledException, error.GetType().Name);
        Assert.Equal(1, handler.Actions.Count(a => a == WSManAction.Delete));
        Assert.True(handler.Disposed);
        await Assert.ThrowsAnyAsync<Exception>(() => session.ExecuteAsync(new ShellCommand("'unreachable'"), deadline.Token).AsTask());
        await session.DisposeAsync();
        Assert.Equal(1, handler.Actions.Count(a => a == WSManAction.Delete));
    }

    [WinRmPowerShellFact]
    public async Task RebootRequiresChangedBootIdentityAndRejectsChildSessions()
    {
        var handlers = new List<LocalWinRs>();
        var credentials = new NetworkCredential("fixture-user", "fixture-password");
        IPreflightTargetTransport transport = new WinRmTargetTransport(_ => Endpoint, _ => credentials,
            WinRmAuthentication.Basic, null, configured =>
        {
            configured.Dispose();
            var handler = new LocalWinRs { BootTicks = handlers.Count < 3 ? 100 : 200 };
            handlers.Add(handler);
            return handler;
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var preflight = await transport.OpenPreflightSessionAsync(Target, token);
        await using var handoff = Assert.IsAssignableFrom<IAsyncDisposable>(preflight.Connection);
        await preflight.Session.DisposeAsync();
        await using var root = await transport.OpenApplySessionAsync(Target, handoff, token);
        Assert.Equal(2, Assert.Single(handlers).ShellIds.Count);
        await using (var child = await root.OpenChildSessionAsync("child", cancellationToken: token))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => child.RebootAsync(TimeSpan.FromSeconds(10), token).AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() => root.RebootAsync(TimeSpan.FromSeconds(10), token).AsTask());
            Assert.All(handlers, handler => Assert.Equal(0, handler.RebootRequests));
        }

        // Handler 1 belongs to the disposed child. Handler 2 reports the old
        // boot identity; handler 3 reports the new identity.
        await using var replacement = await root.RebootAsync(TimeSpan.FromSeconds(15), token);
        Assert.Equal(4, handlers.Count);
        Assert.Equal(1, handlers[0].RebootRequests);
        Assert.Equal(0, handlers[2].RebootRequests);
        Assert.True(handlers[0].Disposed);
        Assert.True(handlers[2].Disposed);
        Assert.False(handlers[3].Disposed);
        Assert.Equal("replacement", (await replacement.ExecuteAsync(new ShellCommand("'replacement'"), token)).StandardOutput.Trim());
    }

    [WinRmPowerShellFact]
    public async Task RootRetainsResolvedEndpointCredentialsAndPinAcrossChannelsAndReboot()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5));
        var credential = new NetworkCredential("fixture-user", "fixture-password", "fixture-domain");
        var selectedEndpoint = Endpoint;
        string? pin = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        int endpointResolutions = 0, credentialResolutions = 0, pinResolutions = 0;
        var handlers = new List<LocalWinRs>();
        var transport = new WinRmTargetTransport(
            _ => { endpointResolutions++; return selectedEndpoint; },
            _ => { credentialResolutions++; return credential; },
            WinRmAuthentication.Negotiate,
            _ => { pinResolutions++; return pin; },
            configured =>
            {
                using (configured)
                {
                    var selected = configured.Credentials!.GetCredential(Endpoint, "Negotiate");
                    Assert.NotNull(selected);
                    Assert.Equal("fixture-user", selected.UserName);
                    Assert.Equal("fixture-password", selected.Password);
                    Assert.Equal("fixture-domain", selected.Domain);
                    Assert.Null(configured.Credentials.GetCredential(new Uri("https://different.example:5986/wsman"), "Negotiate"));
                    var validate = configured.ServerCertificateCustomValidationCallback;
                    Assert.NotNull(validate);
                    using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint);
                    Assert.True(validate(message, certificate, null, SslPolicyErrors.None));
                    Assert.False(validate(message, certificate, null, SslPolicyErrors.RemoteCertificateNameMismatch));
                }
                var handler = new LocalWinRs { BootTicks = handlers.Count < 4 ? 100 : 200 };
                handlers.Add(handler);
                return handler;
            })
        {
            LoadUserProfile = true
        };

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        await using var root = await transport.OpenSessionAsync(Target, token);
        selectedEndpoint = new Uri("https://different.example:5986/wsman");
        credential.UserName = "changed-user";
        credential.Password = "changed-password";
        credential.Domain = "changed-domain";
        pin = null;

        var file = await Assert.IsType<WinRmTargetSession>(root).ExecuteFileAsync(new ShellCommand("'file'"), token);
        Assert.Equal("file", file.StandardOutput.Trim());
        await using (var child = await root.OpenChildSessionAsync("child", cancellationToken: token))
        {
            Assert.Equal("child", (await child.ExecuteAsync(new ShellCommand("'child'"), token)).StandardOutput.Trim());
        }
        await using var replacement = await root.RebootAsync(TimeSpan.FromSeconds(15), token);
        Assert.Equal("replacement", (await replacement.ExecuteAsync(new ShellCommand("'replacement'"), token)).StandardOutput.Trim());
        Assert.Equal(1, endpointResolutions);
        Assert.Equal(1, credentialResolutions);
        Assert.Equal(1, pinResolutions);
        Assert.Equal(5, handlers.Count);
        Assert.All(handlers, handler => Assert.Equal("FALSE", Assert.Single(handler.NoProfileOptions)));
        Assert.Equal(1, handlers[0].RebootRequests);
        Assert.All(handlers.Take(4), handler => Assert.True(handler.Disposed));
    }

    [WinRmPowerShellFact]
    public async Task RebootRejectsChangedMachineIdentityEvenWithDifferentBootTime()
    {
        var handlers = new List<LocalWinRs>();
        var transport = new WinRmTargetTransport(_ => Endpoint, _ =>
        {
            var handler = new LocalWinRs
            {
                BootTicks = handlers.Count == 0 ? 100 : 200,
                MachineId = handlers.Count == 0 ? Guid.Parse("00000000-0000-0000-0000-000000000001") : Guid.Parse("00000000-0000-0000-0000-000000000002")
            };
            handlers.Add(handler);
            return handler;
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var root = await transport.OpenSessionAsync(Target, deadline.Token);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            root.RebootAsync(TimeSpan.FromSeconds(10), deadline.Token).AsTask());
        Assert.Contains("different machine identity", error.Message);
        Assert.Equal(2, handlers.Count);
        Assert.Equal(1, handlers[0].RebootRequests);
        Assert.Equal(0, handlers[1].RebootRequests);
        Assert.All(handlers, handler => Assert.True(handler.Disposed));
    }

    [WinRmPowerShellFact]
    public async Task InvalidBootIdentityPreventsDispatch()
    {
        var handler = new LocalWinRs { BootTicks = 0 };
        var transport = new WinRmTargetTransport(_ => Endpoint, _ => handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var root = await transport.OpenSessionAsync(Target, deadline.Token);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => root.RebootAsync(TimeSpan.FromSeconds(10), deadline.Token).AsTask());
        Assert.Equal(0, handler.RebootRequests);
        Assert.Equal("still alive", (await root.ExecuteAsync(new ShellCommand("'still alive'"), deadline.Token)).StandardOutput.Trim());
    }

    [WinRmPowerShellFact]
    public async Task HostBuilderRoutesSessionNodeToPersistentInterpreter()
    {
        var handlers = new List<LocalWinRs>();
        var pinResolutions = 0;
        var transport = new WinRmTargetTransport(_ => Endpoint, _ => new NetworkCredential("fixture-user", "fixture-password"),
            WinRmAuthentication.Basic, _ => ++pinResolutions == 1 ? new string('A', 64) : string.Join(":", Enumerable.Repeat("aa", 32)),
            configured =>
        {
            configured.Dispose();
            var server = new LocalWinRs();
            handlers.Add(server);
            return server;
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var directory = Directory.CreateTempSubdirectory("gantry-winrm-spike");
        try
        {
            var manifest = Path.Combine(directory.FullName, "gantry.solution.yaml");
            File.WriteAllText(manifest, """
                name: winrm
                projects: [External.csproj]
                defaultEnvironment: home
                environments: [home]
                """);
            File.WriteAllText(Path.Combine(directory.FullName, "External.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            var home = directory.CreateSubdirectory("home");
            File.WriteAllText(Path.Combine(home.FullName, "env.yaml"), """
                targets:
                  - {id: mock, address: localhost, os: windows}
                """);
            var result = await GantryHost.CreateBuilder(["apply", "winrm", "--solution", manifest, "--yes"])
                .AddTargetTransport(t => t.Os == TargetOs.Windows ? transport : null)
                .AddPipeline("winrm", () => PipelineBuilder.Build("winrm", pipeline =>
                    pipeline.Scope(new AllTargets(), scope =>
                        scope.Session("state",
                            init: session => session.Exec("$gantryNodeValue = 'node-state'"),
                            body: session => session.Exec("if ($gantryNodeValue -ne 'node-state') { throw 'state disappeared' }"),
                            shell: ShellKind.Pwsh))))
                .RunAsync(deadline.Token);
            Assert.Equal(0, result);
            Assert.Equal(2, pinResolutions);
            Assert.Equal([2, 1, 1], handlers.Select(handler => handler.ShellIds.Count));
            Assert.Equal(4, handlers.SelectMany(handler => handler.ShellIds).Distinct().Count());
            Assert.All(handlers, handler =>
            {
                Assert.Equal(handler.ShellIds.Count, handler.Actions.Count(action => action == WSManAction.Delete));
                Assert.True(handler.Disposed);
            });
        }
        finally { directory.Delete(recursive: true); }
    }

    [WinRmPowerShellFact]
    public async Task ChangedEndpointCredentialOrPinDiscardsThePreflightClient()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        foreach (var change in new Action<NetworkCredential>[]
        {
            credential => credential.UserName = "changed-user",
            credential => credential.Password = "changed-password",
            credential => credential.Domain = "changed-domain"
        })
        {
            var credential = new NetworkCredential("fixture-user", "fixture-password", "fixture-domain");
            await CheckBindingChange(() => Endpoint, credential, () => null, () => change(credential));
        }

        var selectedEndpoint = Endpoint;
        string? pin = new string('A', 64);
        var login = new NetworkCredential("fixture-user", "fixture-password");
        await CheckBindingChange(() => selectedEndpoint, login, () => null,
            () => selectedEndpoint = new Uri("https://localhost:5986/other"));
        await CheckBindingChange(() => Endpoint, login, () => pin, () => pin = null);

        async Task CheckBindingChange(Func<Uri> endpoint, NetworkCredential credential, Func<string?> certificatePin, Action change)
        {
            var handlers = new List<LocalWinRs>();
            IPreflightTargetTransport transport = new WinRmTargetTransport(_ => endpoint(), _ => credential,
                WinRmAuthentication.Basic, _ => certificatePin(), configured =>
                {
                    configured.Dispose();
                    var handler = new LocalWinRs { RequestUri = endpoint() };
                    handlers.Add(handler);
                    return handler;
                });
            var preflight = await transport.OpenPreflightSessionAsync(Target, token);
            await using var handoff = Assert.IsAssignableFrom<IAsyncDisposable>(preflight.Connection);
            await preflight.Session.DisposeAsync();
            Assert.False(Assert.Single(handlers).Disposed);

            change();
            await using var apply = await transport.OpenApplySessionAsync(Target, handoff, token);
            Assert.Equal(2, handlers.Count);
            Assert.True(handlers[0].Disposed);
            Assert.All(handlers, handler => Assert.Single(handler.ShellIds));
        }
    }

    [WinRmPowerShellFact]
    public async Task ReusedClientOpensFreshShellAndDoesNotReplayFailedSend()
    {
        var handlers = new List<LocalWinRs>();
        var transport = CreateReusableTransport(handlers);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var preflight = await transport.OpenPreflightSessionAsync(Target, token);
        await using var handoff = Assert.IsAssignableFrom<IAsyncDisposable>(preflight.Connection);
        await using (var session = preflight.Session)
            Assert.Equal(0, (await session.ExecuteAsync(new ShellCommand("$phaseValue = 'preflight'"), token)).ExitCode);

        await using var apply = await transport.OpenApplySessionAsync(Target, handoff, token);
        await handoff.DisposeAsync();
        var handler = Assert.Single(handlers);
        Assert.Equal("True", (await apply.ExecuteAsync(new ShellCommand("$null -eq $phaseValue"), token)).StandardOutput.Trim());

        var start = handler.Actions.Count;
        handler.OverrideResponse = (action, _) => action == WSManAction.Send
            ? throw new HttpRequestException(HttpRequestError.ResponseEnded, "simulated lost response")
            : null;
        await Assert.ThrowsAsync<HttpRequestException>(() => apply.ExecuteAsync(new ShellCommand("$phaseValue = 'apply'"), token).AsTask());
        Assert.Equal([WSManAction.Send, WSManAction.Signal, WSManAction.Delete], handler.Actions.Skip(start));
        Assert.Same(handler, Assert.Single(handlers));
        Assert.True(handler.Disposed);
    }

    [WinRmPowerShellFact]
    public async Task DisposesPreflightClientOnCancellationOrFailedShellCleanup()
    {
        var handlers = new List<LocalWinRs>();
        var transport = CreateReusableTransport(handlers);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var preflight = await transport.OpenPreflightSessionAsync(Target, token);
        await using var unused = Assert.IsAssignableFrom<IAsyncDisposable>(preflight.Connection);
        await preflight.Session.DisposeAsync();
        Assert.False(Assert.Single(handlers).Disposed);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            transport.OpenApplySessionAsync(Target, unused, cancellation.Token).AsTask());
        await unused.DisposeAsync();
        Assert.True(Assert.Single(handlers).Disposed);

        preflight = await transport.OpenPreflightSessionAsync(Target, token);
        await using var discarded = Assert.IsAssignableFrom<IAsyncDisposable>(preflight.Connection);
        var failedCleanup = handlers[1];
        failedCleanup.OverrideResponse = (action, _) => action == WSManAction.Delete
            ? throw new IOException("simulated shell cleanup failure")
            : null;
        await preflight.Session.DisposeAsync();
        Assert.True(failedCleanup.Disposed);
        Assert.Equal(1, failedCleanup.Actions.Count(action => action == WSManAction.Delete));

        await using var apply = await transport.OpenApplySessionAsync(Target, discarded, token);
        Assert.Equal(3, handlers.Count);
        Assert.False(handlers[2].Disposed);
    }

    private static IPreflightTargetTransport CreateReusableTransport(List<LocalWinRs> handlers) => new WinRmTargetTransport(
        _ => Endpoint, _ => new NetworkCredential("fixture-user", "fixture-password"), WinRmAuthentication.Basic,
        null, configured =>
        {
            configured.Dispose();
            var server = new LocalWinRs();
            handlers.Add(server);
            return server;
        });

    private sealed class LocalWinRs : HttpMessageHandler
    {
        private const string ShellUri = "http://schemas.microsoft.com/wbem/wsman/1/windows/shell/cmd";
        private Guid _shellId;
        private Guid _commandId;
        private Process? _process;
        public List<string> Actions { get; } = [];
        public List<Guid> ShellIds { get; } = [];
        public List<string> NoProfileOptions { get; } = [];
        public Uri RequestUri { get; init; } = Endpoint;
        public Func<string, string>? TransformCreateResponse { get; init; }
        public Func<string, string, HttpResponseMessage?>? OverrideResponse { get; set; }
        public bool StallReceive { get; set; }
        public string? TempDirectory { get; init; }
        public string Interpreter { get; init; } = "pwsh";
        public long ReceivedBytes { get; private set; }
        public int ReceiveChunkSize { get; init; } = 97;
        public long? BootTicks { get; init; }
        public Guid MachineId { get; init; } = Guid.Parse("00000000-0000-0000-0000-000000000001");
        public int RebootRequests { get; private set; }
        public bool Disposed { get; private set; }
        public TaskCompletionSource ReceiveStalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.False(Disposed);
            Assert.Equal(RequestUri, request.RequestUri);
            Assert.Equal("application/soap+xml", request.Content!.Headers.ContentType!.MediaType);
            var envelope = XElement.Parse(await request.Content.ReadAsStringAsync(token));
            var header = envelope.Element(s + "Header")!;
            var body = envelope.Element(s + "Body")!;
            var action = header.Element(wsa + "Action")!.Value;
            var relatesTo = header.Element(wsa + "MessageID")!.Value;
            Actions.Add(action);
            if (action != WSManAction.Create)
                Assert.Equal(_shellId.ToString(), header.Element(wsman + "SelectorSet")!
                    .Element(wsman + "Selector")!.Value, ignoreCase: true);

            if (OverrideResponse?.Invoke(action, relatesTo) is { } overridden)
                return overridden;

            string responseAction;
            XElement? response;
            switch (action)
            {
                case WSManAction.Create:
                    Assert.Null(_process);
                    NoProfileOptions.AddRange(header.Descendants(wsman + "Option")
                        .Where(option => (string?)option.Attribute("Name") == "WINRS_NOPROFILE")
                        .Select(option => option.Value));
                    _shellId = Guid.NewGuid();
                    _commandId = Guid.NewGuid();
                    ShellIds.Add(_shellId);
                    responseAction = WSManAction.CreateResponse;
                    response = new XElement("data",
                        new XElement(wst + "ResourceCreated",
                            new XElement(wsa + "Address", RequestUri),
                            new XElement(wsa + "ReferenceParameters",
                                new XElement(wsman + "ResourceURI", ShellUri),
                                new XElement(wsman + "SelectorSet",
                                    new XElement(wsman + "Selector", new XAttribute("Name", "ShellId"), _shellId)))),
                        new XElement(rsp + "Shell",
                            new XElement(rsp + "ShellId", _shellId),
                            new XElement(rsp + "ResourceUri", ShellUri)));
                    break;
                case WSManAction.Command:
                    Assert.Equal("powershell.exe", body.Element(rsp + "CommandLine")!.Element(rsp + "Command")!.Value);
                    Assert.Contains("-NoProfile", body.Element(rsp + "CommandLine")!.Element(rsp + "Arguments")!.Value);
                    Assert.Null(_process);
                    var start = new ProcessStartInfo(Interpreter, "-NoLogo -NoProfile -NonInteractive -Command -")
                    {
                        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                        UseShellExecute = false
                    };
                    if (TempDirectory is not null)
                    {
                        start.Environment["TMP"] = TempDirectory;
                        start.Environment["TEMP"] = TempDirectory;
                        start.Environment["TMPDIR"] = TempDirectory;
                        // Avoid unrelated .NET diagnostic socket files in the isolated temp folder.
                        start.Environment["DOTNET_EnableDiagnostics"] = "0";
                    }
                    _process = Process.Start(start)!;
                    _process.BeginErrorReadLine();
                    responseAction = WSManAction.CommandResponse;
                    response = new XElement("data", new XElement(rsp + "CommandResponse", new XElement(rsp + "CommandId", _commandId)));
                    break;
                case WSManAction.Send:
                    var stream = body.Descendants(rsp + "Stream").Single();
                    Assert.Equal(_commandId, Guid.Parse(stream.Attribute("CommandId")!.Value));
                    var input = Convert.FromBase64String(stream.Value);
                    var script = Encoding.UTF8.GetString(input);
                    const string bootProbe = "(Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction Stop).LastBootUpTime";
                    if (script.Contains(bootProbe, StringComparison.Ordinal))
                    {
                        Assert.NotNull(BootTicks);
                        const string machineProbe = "Get-ItemPropertyValue -LiteralPath ''HKLM:\\SOFTWARE\\Microsoft\\Cryptography'' -Name MachineGuid -ErrorAction Stop";
                        Assert.Contains(machineProbe, script, StringComparison.Ordinal);
                        script = script.Replace(machineProbe, $"''{MachineId:D}''", StringComparison.Ordinal)
                            .Replace(bootProbe, $"[DateTime]::new({BootTicks}, [DateTimeKind]::Utc)", StringComparison.Ordinal);
                        input = Encoding.UTF8.GetBytes(script);
                    }
                    // Never issue a real reboot, including when this mock runs on Windows.
                    const string reboot = "Restart-Computer -Force -ErrorAction Stop";
                    if (script.Contains("Restart-Computer", StringComparison.OrdinalIgnoreCase))
                    {
                        RebootRequests++;
                        Assert.Contains(reboot, script, StringComparison.Ordinal);
                        input = Encoding.UTF8.GetBytes(script.Replace(reboot, "Write-Output simulated-reboot", StringComparison.Ordinal));
                    }
                    await _process!.StandardInput.BaseStream.WriteAsync(input, token);
                    await _process.StandardInput.BaseStream.FlushAsync(token);
                    responseAction = WSManAction.SendResponse;
                    response = new XElement("data", new XElement(rsp + "SendResponse"));
                    break;
                case WSManAction.Receive:
                    if (StallReceive)
                    {
                        ReceiveStalled.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                    Assert.Equal(_commandId, Guid.Parse(body.Descendants(rsp + "DesiredStream").Single().Attribute("CommandId")!.Value));
                    var buffer = new byte[ReceiveChunkSize];
                    var count = await _process!.StandardOutput.BaseStream.ReadAsync(buffer, token);
                    ReceivedBytes += count;
                    responseAction = WSManAction.ReceiveResponse;
                    response = new XElement("data",
                        new XElement(rsp + "ReceiveResponse",
                            new XElement(rsp + "Stream", new XAttribute("Name", "stdout"), new XAttribute("CommandId", _commandId),
                                Convert.ToBase64String(buffer, 0, count)),
                            new XElement(rsp + "CommandState", new XAttribute("CommandId", _commandId),
                                new XAttribute("State", count == 0 ? CommandState.Done : CommandState.Running),
                                count == 0 ? new XElement(rsp + "ExitCode", "0") : null)));
                    break;
                case WSManAction.Signal:
                    responseAction = WSManAction.SignalResponse;
                    response = new XElement("data", new XElement(rsp + "SignalResponse"));
                    break;
                case WSManAction.Delete:
                    CloseProcess();
                    responseAction = WSManAction.DeleteResponse;
                    response = null;
                    break;
                default:
                    throw new InvalidOperationException(action);
            }

            var reply = new XElement(s + "Envelope",
                new XElement(s + "Header", new XElement(wsa + "Action", responseAction), new XElement(wsa + "RelatesTo", relatesTo)),
                new XElement(s + "Body", response?.Elements()));
            var xml = reply.ToString();
            if (action == WSManAction.Create && TransformCreateResponse is not null)
                xml = TransformCreateResponse(xml);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(xml, Encoding.UTF8, "application/soap+xml")
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Disposed = true;
                CloseProcess();
            }
            base.Dispose(disposing);
        }

        private void CloseProcess()
        {
            if (_process is null) return;
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            _process.WaitForExit();
            _process.Dispose();
            _process = null;
        }
    }
}

internal sealed class WinRmPowerShellFactAttribute : FactAttribute
{
    public WinRmPowerShellFactAttribute()
    {
        var available = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Any(path => File.Exists(Path.Combine(path, OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh")));
        if (!available && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
            Skip = "Install PowerShell (pwsh) to exercise the mock interpreter.";
    }
}
