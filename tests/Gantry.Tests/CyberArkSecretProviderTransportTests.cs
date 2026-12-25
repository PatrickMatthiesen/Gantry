using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Secrets.CyberArk;
using Xunit;
using static Gantry.Tests.SecretResultAssertions;

namespace Gantry.Tests;

public sealed partial class CyberArkSecretProviderTests
{
    private const string CertificatePassphrase = "private-passphrase-fixture";
    private const int ResponseLimit = 1024 * 1024;

    [Theory]
    [InlineData("pfx", "config")]
    [InlineData("pfx", "env")]
    [InlineData("pfx", "none")]
    [InlineData("pfx", "empty-config")]
    [InlineData("pfx", "empty-env")]
    [InlineData("pem-combined", "none")]
    [InlineData("pem-separate", "none")]
    [InlineData("pem-combined", "config")]
    [InlineData("pem-separate", "env")]
    public async Task DefaultTransportPresentsGeneratedClientCertificate(string format, string passphraseSource)
    {
        using var clientCertificate = CreateCertificate(server: false);
        using var serverCertificate = CreateCertificate(server: true);
        using var files = new CertificateFiles(clientCertificate, format, passphraseSource);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = ServeMutualTlsAsync(listener, serverCertificate, clientCertificate, cancellation.Token);

        try
        {
            using var provider = new CyberArkSecretProvider(Config(
                [("baseUrl", ListenerUrl(listener, "https")), ("timeoutSeconds", 5), .. files.Settings]),
                handler: null, configureHandler: handler =>
                {
                    handler.UseProxy = false;
                    // Pin this generated server certificate only in this test's actual HTTPS handler.
                    handler.ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                        cert is not null && cert.RawData.AsSpan().SequenceEqual(serverCertificate.RawData);
                });
            using var lease = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync(PrivateKey, "latest", cancellation.Token)).Lease;
            Assert.Equal("fixture", Encoding.UTF8.GetString(lease.Bytes.Span));
            await server.WaitAsync(cancellation.Token);
        }
        finally
        {
            cancellation.Cancel();
            // Observe the server task even if certificate loading or the request failed.
            try { await server; }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (IOException) when (server.IsFaulted) { }
            catch (AuthenticationException) when (server.IsFaulted) { }
        }
    }

    [Theory]
    [InlineData("pfx", "wrong")]
    [InlineData("pfx", "missing")]
    [InlineData("pfx", "absent")]
    [InlineData("pem-combined", "wrong")]
    [InlineData("pem-combined", "missing")]
    [InlineData("pem-combined", "absent")]
    [InlineData("pem-separate", "wrong")]
    [InlineData("pem-separate", "missing")]
    [InlineData("pem-separate", "absent")]
    [InlineData("pfx-public-only", "none")]
    [InlineData("pem-public-only", "none")]
    public async Task InvalidGeneratedCertificateFailsBeforeRequest(string format, string passphraseSource)
    {
        using var certificate = CreateCertificate(server: false);
        using var files = new CertificateFiles(certificate, format, passphraseSource);
        var handler = new StubHandler("""{"Content":"fixture"}""");
        using var provider = new CyberArkSecretProvider(Config([.. files.Settings]), handler);

        var error = AssertFailure(SecretFailureKind.InvalidConfiguration,
            await provider.ResolveAsync(PrivateKey, "latest"));

        AssertRedacted(FailureText(error));
        Assert.DoesNotContain(CertificatePassphrase, FailureText(error));
        Assert.DoesNotContain("private-wrong-passphrase-fixture", FailureText(error));
        Assert.DoesNotContain(files.DirectoryPath, FailureText(error));
        Assert.DoesNotContain(files.EnvironmentName, FailureText(error));
        Assert.Null(handler.Uri);
    }

    [Fact]
    public async Task DefaultTransportRejectsUntrustedServerCertificate()
    {
        using var certificate = CreateCertificate(server: true);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = ServeUntrustedTlsAsync(listener, certificate, cancellation.Token);
        using var provider = new CyberArkSecretProvider(Config(
            ("baseUrl", ListenerUrl(listener, "https")), ("timeoutSeconds", 5)));

        try
        {
            var error = AssertFailure(SecretFailureKind.Unavailable,
            await provider.ResolveAsync(PrivateKey, "latest", cancellation.Token));
            AssertRedacted(FailureText(error));
            Assert.False(await server.WaitAsync(cancellation.Token));
        }
        finally
        {
            cancellation.Cancel();
            try { await server; }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
    }

    [Fact]
    public async Task DefaultTransportDoesNotFollowRedirect()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var redirected = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        redirected.Start();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = ServeRedirectAsync(listener, ListenerUrl(redirected, "http"), cancellation.Token);
        using var provider = new CyberArkSecretProvider(Config(("baseUrl", ListenerUrl(listener, "http")),
            ("allowInsecureHttp", true), ("timeoutSeconds", 5)));

        try
        {
            var error = AssertFailure(SecretFailureKind.ProviderError,
            await provider.ResolveAsync(PrivateKey, "latest", cancellation.Token));
            AssertRedacted(FailureText(error));
            await server.WaitAsync(cancellation.Token);
            Assert.False(redirected.Pending());
        }
        finally
        {
            cancellation.Cancel();
            try { await server; }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
    }

    [Fact]
    public async Task CallerCancellationInterruptsResponseBodyRead()
    {
        using var body = new BlockingBody();
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(body)
        }));
        using var provider = new CyberArkSecretProvider(Config(), handler);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var resolving = provider.ResolveAsync(PrivateKey, "latest", cancellation.Token).AsTask();
        await body.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await resolving.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ConfiguredTimeoutInterruptsResponseBodyReadWithRedactedError()
    {
        using var body = new BlockingBody();
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(body)
        }));
        using var provider = new CyberArkSecretProvider(Config(("timeoutSeconds", 1)), handler);
        var resolving = provider.ResolveAsync(PrivateKey, "latest").AsTask();
        await body.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var error = AssertFailure(SecretFailureKind.Timeout,
            await resolving.WaitAsync(TimeSpan.FromSeconds(5)));
        AssertRedacted(FailureText(error));
        Assert.Equal("The CyberArk CCP request timed out.", error.SafeMessage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResponseAtByteLimitIsAccepted(bool declareLength)
    {
        var bytes = ResponseBody(ResponseLimit);
        using var body = new CountingBody(bytes);
        var handler = BodyHandler(body, declareLength ? bytes.Length : null);
        using var provider = new CyberArkSecretProvider(Config(), handler);

        using var lease = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync(PrivateKey, "latest")).Lease;

        Assert.Equal(bytes.Length, body.BytesRead);
        Assert.Equal(ResponseLimit - 14, lease.Bytes.Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OversizedResponseIsRejectedByByteLength(bool declareLength)
    {
        var bytes = ResponseBody(ResponseLimit + 4097);
        Assert.True(Encoding.UTF8.GetCharCount(bytes) < ResponseLimit);
        using var body = new CountingBody(bytes);
        var handler = BodyHandler(body, declareLength ? bytes.Length : null);
        using var provider = new CyberArkSecretProvider(Config(), handler);

        var error = AssertFailure(SecretFailureKind.ProviderError,
            await provider.ResolveAsync(PrivateKey, "latest"));

        AssertRedacted(FailureText(error));
        Assert.Equal(declareLength ? 0 : ResponseLimit + 1, body.BytesRead);
    }

    [Fact]
    public void UnknownSettingIsRejectedWithoutLeakingNameOrValue()
    {
        var handler = new StubHandler("{}");
        var error = Assert.ThrowsAny<ArgumentException>(() =>
        {
            using var provider = new CyberArkSecretProvider(
                Config(("clientCertficatePath-private-typo-fixture", "private-certificate-value")), handler);
        });

        AssertRedacted(error);
        Assert.DoesNotContain("private-typo-fixture", error.ToString());
        Assert.DoesNotContain("private-certificate-value", error.ToString());
        Assert.Null(handler.Uri);
    }

    private static StubHandler BodyHandler(Stream body, long? declaredLength)
    {
        return new StubHandler((_, _) =>
        {
            var content = new StreamContent(body);
            content.Headers.ContentLength = declaredLength;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
    }

    private static byte[] ResponseBody(int length)
    {
        const string prefix = "{\"Content\":\"";
        const string suffix = "\"}";
        var payloadLength = length - prefix.Length - suffix.Length;
        return Encoding.UTF8.GetBytes(prefix + new string('é', payloadLength / 2) +
            new string('a', payloadLength % 2) + suffix);
    }

    private static X509Certificate2 CreateCertificate(bool server)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN=gantry-test-{Guid.NewGuid():N}", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") }, true));
        if (server)
        {
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
        }
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        // Import the generated key for Schannel without changing an OS trust store.
        // Client fixtures export the key again to create test PFX and PEM files.
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), (string?)null,
            X509KeyStorageFlags.Exportable);
    }

    private static string ListenerUrl(TcpListener listener, string scheme) =>
        $"{scheme}://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";

    private static async Task ServeMutualTlsAsync(TcpListener listener, X509Certificate2 serverCertificate,
        X509Certificate2 clientCertificate, CancellationToken cancellation)
    {
        using var connection = await listener.AcceptTcpClientAsync(cancellation);
        using var tls = new SslStream(connection.GetStream(), leaveInnerStreamOpen: false,
            (_, cert, _, _) => cert is not null && cert.GetRawCertData().AsSpan().SequenceEqual(clientCertificate.RawData));

        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = serverCertificate,
            ClientCertificateRequired = true,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            EnabledSslProtocols = SslProtocols.Tls12
        }, cancellation);

        Assert.NotNull(tls.RemoteCertificate);
        Assert.Equal(clientCertificate.RawData, tls.RemoteCertificate.GetRawCertData());
        await ReadRequestAsync(tls, cancellation);
        const string body = """{"Content":"fixture"}""";
        await tls.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"), cancellation);
    }

    private static async Task<bool> ServeUntrustedTlsAsync(TcpListener listener, X509Certificate2 certificate,
        CancellationToken cancellation)
    {
        using var connection = await listener.AcceptTcpClientAsync(cancellation);
        using var tls = new SslStream(connection.GetStream());
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls12
            }, cancellation);
            // Some platforms complete the server handshake before the client rejects the certificate.
            return await tls.ReadAsync(new byte[1], cancellation) != 0;
        }
        catch (AuthenticationException) { return false; }
        catch (IOException) { return false; }
    }

    private static async Task ServeRedirectAsync(TcpListener listener, string destination, CancellationToken cancellation)
    {
        using var connection = await listener.AcceptTcpClientAsync(cancellation);
        using var stream = connection.GetStream();
        await ReadRequestAsync(stream, cancellation);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 302 Found\r\nLocation: {destination}/redirect\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), cancellation);
    }

    private static async Task ReadRequestAsync(Stream stream, CancellationToken cancellation)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var firstLine = await reader.ReadLineAsync(cancellation);
        Assert.StartsWith("GET /AIMWebService/api/Accounts?", firstLine);
        string? line;
        do
        {
            line = await reader.ReadLineAsync(cancellation);
            Assert.NotNull(line);
        } while (line.Length != 0);
    }

    private sealed class CertificateFiles : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("gantry-ccp-");
        public string DirectoryPath => _directory.FullName;
        public string EnvironmentName { get; } = $"GANTRY_CCP_TEST_{Guid.NewGuid():N}";
        public List<(string Key, object? Value)> Settings { get; } = [];

        public CertificateFiles(X509Certificate2 certificate, string format, string passphraseSource)
        {
            var passphrase = passphraseSource switch
            {
                "none" => null,
                "empty-config" or "empty-env" => "",
                _ => CertificatePassphrase
            };
            var path = Path.Combine(DirectoryPath, format.StartsWith("pfx") ? "client.pfx" : "client.pem");
            Settings.Add(("clientCertificatePath", path));
            if (format.StartsWith("pfx"))
            {
                if (format == "pfx-public-only")
                {
                    using var publicOnly = X509CertificateLoader.LoadCertificate(certificate.RawData);
                    File.WriteAllBytes(path, publicOnly.Export(X509ContentType.Pfx, passphrase));
                }
                else
                {
                    File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, passphrase));
                }
            }
            else
            {
                File.WriteAllText(path, certificate.ExportCertificatePem() + "\n");
                if (format != "pem-public-only")
                {
                    using var key = certificate.GetRSAPrivateKey()!;
                    var pem = passphrase is null ? key.ExportPkcs8PrivateKeyPem() :
                        key.ExportEncryptedPkcs8PrivateKeyPem(passphrase,
                            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 2000));
                    if (format == "pem-combined")
                        File.AppendAllText(path, pem);
                    else
                    {
                        var keyPath = Path.Combine(DirectoryPath, "key.pem");
                        File.WriteAllText(keyPath, pem);
                        Settings.Add(("clientCertificateKeyPath", keyPath));
                    }
                }
            }

            switch (passphraseSource)
            {
                case "env":
                case "empty-env":
                    Environment.SetEnvironmentVariable(EnvironmentName, passphrase);
                    Settings.Add(("clientCertificatePassphraseEnv", EnvironmentName));
                    break;
                case "missing":
                    Settings.Add(("clientCertificatePassphraseEnv", EnvironmentName));
                    break;
                case "wrong":
                    Settings.Add(("clientCertificatePassphrase", "private-wrong-passphrase-fixture"));
                    break;
                case "config":
                case "empty-config":
                    Settings.Add(("clientCertificatePassphrase", passphrase));
                    break;
            }
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(EnvironmentName, null);
            _directory.Delete(recursive: true);
        }
    }

    private sealed class CountingBody(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public int BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await base.ReadAsync(buffer, cancellationToken);
            BytesRead += count;
            return count;
        }
    }

    private sealed class BlockingBody : MemoryStream
    {
        public override bool CanSeek => false;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
