using System.Net;
using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Secrets.CyberArk;
using Xunit;
using static Gantry.Tests.SecretResultAssertions;

namespace Gantry.Tests;

public sealed partial class CyberArkSecretProviderTests
{
    private const string PrivateApp = "private-app-fixture";
    private const string PrivateReason = "private-reason-fixture";
    private const string PrivateKey = "private-safe-fixture/private-object-fixture";
    private const string PrivateResponse = "private-response-fixture";

    [Theory]
    [InlineData("https://ccp.example.test", "/AIMWebService/api/Accounts")]
    [InlineData("https://ccp.example.test/", "/AIMWebService/api/Accounts")]
    [InlineData("https://ccp.example.test/deployment", "/deployment/AIMWebService/api/Accounts")]
    [InlineData("https://ccp.example.test/deployment/", "/deployment/AIMWebService/api/Accounts")]
    public async Task ShortKeyUsesGetAndEncodesValues(string baseUrl, string endpoint)
    {
        var handler = new StubHandler("""{"Content":"secret"}""");
        using var provider = new CyberArkSecretProvider(Config(
            ("baseUrl", baseUrl), ("appId", "deploy & ops"), ("reason", "rotate + verify")), handler);

        using var lease = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync("Team A/Cré d&?+%", "latest")).Lease;

        Assert.Equal("ccp", provider.Id);
        Assert.Equal(HttpMethod.Get, handler.Method);
        var uri = Assert.IsType<Uri>(handler.Uri);
        Assert.Equal(endpoint, uri.AbsolutePath);
        var query = ParseQuery(uri);
        Assert.Equal(4, query.Count);
        Assert.Equal("deploy & ops", query["AppID"]);
        Assert.Equal("Team A", query["Safe"]);
        Assert.Equal("Cré d&?+%", query["Object"]);
        Assert.Equal("rotate + verify", query["Reason"]);
        Assert.Equal("secret", Encoding.UTF8.GetString(lease.Bytes.Span));
    }

    [Theory]
    [InlineData("Safe=Team%20A&Folder=Root%5CSub&Object=app%26db&Reason=override%2Breason&field=UserName")]
    [InlineData("?Safe=Team%20A&Folder=Root%5CSub&Object=app%26db&Reason=override%2Breason&field=UserName")]
    public async Task QueryKeySupportsFolderReasonOverrideAndFieldSelection(string key)
    {
        var handler = new StubHandler("""{"Content":"wrong field","UserName":"t\u00e9st"}""");
        using var provider = new CyberArkSecretProvider(Config(("reason", "default")), handler);

        using var lease = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync(key, "latest")).Lease;

        var query = ParseQuery(Assert.IsType<Uri>(handler.Uri));
        Assert.Equal(5, query.Count);
        Assert.Equal(PrivateApp, query["AppID"]);
        Assert.Equal("Team A", query["Safe"]);
        Assert.Equal("Root\\Sub", query["Folder"]);
        Assert.Equal("app&db", query["Object"]);
        Assert.Equal("override+reason", query["Reason"]);
        Assert.Equal("tést", Encoding.UTF8.GetString(lease.Bytes.Span));
    }

    [Fact]
    public async Task QuerySelectorPreservesDecodedValueAndUsesDefaultField()
    {
        var handler = new StubHandler("""{"Content":"t\u00e9st\uD83D\uDE00\n\"\\"}""");
        using var provider = new CyberArkSecretProvider(Config(), handler);

        using var lease = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync("Query=Safe%3DTeam%3BObject%3Dapp%26db", "latest")).Lease;

        var query = ParseQuery(Assert.IsType<Uri>(handler.Uri));
        Assert.Equal(2, query.Count);
        Assert.Equal(PrivateApp, query["AppID"]);
        Assert.Equal("Safe=Team;Object=app&db", query["Query"]);
        Assert.Equal("tést😀\n\"\\", Encoding.UTF8.GetString(lease.Bytes.Span));
        var bytes = lease.Bytes;
        lease.Dispose();
        Assert.Equal(new byte[bytes.Length], bytes.ToArray());
        Assert.Throws<ObjectDisposedException>(() => lease.Bytes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("only-safe")]
    [InlineData("safe/")]
    [InlineData("/object")]
    [InlineData("Safe=team")]
    [InlineData("Object=app")]
    [InlineData("Safe=&Object=app")]
    [InlineData("Safe=team&Object=")]
    [InlineData("Query=")]
    [InlineData("Query=selector&Safe=team&Object=app")]
    [InlineData("Query=selector&Folder=Root")]
    [InlineData("Safe=team&Object=app&Unknown=fixture")]
    [InlineData("Safe=team&Object=app&AppID=fixture")]
    [InlineData("Safe=team&Safe=other&Object=app")]
    [InlineData("Safe=team&safe=other&Object=app")]
    [InlineData("Safe=team&Object=app&field=Content&field=UserName")]
    [InlineData("Safe=team&Object=app&field=")]
    [InlineData("Safe=team&Object=bad%2")]
    [InlineData("Safe=team&Object=bad%GX")]
    public async Task RejectsInvalidKeyWithoutSendingRequest(string key)
    {
        var handler = new StubHandler("""{"Content":"fixture"}""");
        using var provider = new CyberArkSecretProvider(Config(), handler);

        AssertFailure(SecretFailureKind.InvalidConfiguration, await provider.ResolveAsync(key, "latest"));

        Assert.Null(handler.Uri);
    }

    [Fact]
    public async Task RejectsConcreteVersionWithoutSendingRequest()
    {
        var handler = new StubHandler("""{"Content":"fixture"}""");
        using var provider = new CyberArkSecretProvider(Config(), handler);

        var error = AssertFailure(SecretFailureKind.InvalidConfiguration,
            await provider.ResolveAsync(PrivateKey, "private-version-fixture"));

        AssertRedacted(FailureText(error));
        Assert.DoesNotContain("private-version-fixture", FailureText(error));
        Assert.Null(handler.Uri);
    }

    [Fact]
    public async Task NotFoundIsRedacted()
    {
        var handler = new StubHandler(PrivateResponse, HttpStatusCode.NotFound);
        using var provider = new CyberArkSecretProvider(Config(("reason", PrivateReason)), handler);

        var error = AssertFailure(SecretFailureKind.NotFound,
            await provider.ResolveAsync(PrivateKey, "latest"));

        AssertRedacted(FailureText(error));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, SecretFailureKind.AccessDenied)]
    [InlineData(HttpStatusCode.InternalServerError, SecretFailureKind.Unavailable)]
    public async Task HttpErrorsAreRedacted(HttpStatusCode status, SecretFailureKind kind)
    {
        var handler = new StubHandler(PrivateResponse, status);
        using var provider = new CyberArkSecretProvider(Config(("reason", PrivateReason)), handler);

        var error = AssertFailure(kind,
            await provider.ResolveAsync(PrivateKey, "latest"));

        AssertRedacted(FailureText(error));
    }

    [Theory]
    [InlineData("private-response-fixture")]
    [InlineData("{\"Content\":\"private-response-fixture\"")]
    [InlineData("{\"Content\":null,\"Other\":\"private-response-fixture\"}")]
    [InlineData("{\"Content\":{\"Other\":\"private-response-fixture\"}}")]
    [InlineData("{\"Content\":\"private-response-fixture\",\"Content\":\"other\"}")]
    [InlineData("[\"private-response-fixture\"]")]
    public async Task InvalidJsonResponsesAreRedacted(string body)
    {
        var handler = new StubHandler(body);
        using var provider = new CyberArkSecretProvider(Config(("reason", PrivateReason)), handler);

        var error = AssertFailure(SecretFailureKind.ProviderError,
            await provider.ResolveAsync(PrivateKey, "latest"));

        AssertRedacted(FailureText(error));
    }

    [Fact]
    public async Task MissingFieldReturnsNotFound()
    {
        var handler = new StubHandler("""{"UserName":"private-response-fixture"}""");
        using var provider = new CyberArkSecretProvider(Config(), handler);

        var error = AssertFailure(SecretFailureKind.NotFound, await provider.ResolveAsync(PrivateKey, "latest"));

        AssertRedacted(FailureText(error));
    }

    [Fact]
    public async Task TransportFailureDoesNotExposeInnerExceptionOrRequestUri()
    {
        var handler = new StubHandler((request, _) => throw new HttpRequestException(
            $"{request.RequestUri} {PrivateResponse}", new IOException("private-inner-fixture")));
        using var provider = new CyberArkSecretProvider(Config(("reason", PrivateReason)), handler);

        var error = AssertFailure(SecretFailureKind.Unavailable,
            await provider.ResolveAsync(PrivateKey, "latest"));

        AssertRedacted(FailureText(error));
        Assert.DoesNotContain("private-inner-fixture", FailureText(error));
    }

    [Fact]
    public async Task CallerCancellationInterruptsRequest()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (_, cancellationToken) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unexpected completion");
        });
        using var provider = new CyberArkSecretProvider(Config(), handler);
        using var cancellation = new CancellationTokenSource();
        var resolving = provider.ResolveAsync(PrivateKey, "latest", cancellation.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await resolving.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ConfiguredTimeoutIsRedacted()
    {
        var handler = new StubHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unexpected completion");
        });
        using var provider = new CyberArkSecretProvider(Config(("timeoutSeconds", 1L)), handler);

        var error = AssertFailure(SecretFailureKind.Timeout,
            await provider.ResolveAsync(PrivateKey, "latest").AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

        AssertRedacted(FailureText(error));
    }

    [Theory]
    [InlineData("baseUrl", null)]
    [InlineData("baseUrl", "ccp.example.test")]
    [InlineData("baseUrl", "http://ccp.example.test")]
    [InlineData("baseUrl", "ftp://ccp.example.test")]
    [InlineData("baseUrl", "https://user:password@ccp.example.test")]
    [InlineData("baseUrl", "https://ccp.example.test?key=value")]
    [InlineData("baseUrl", "https://ccp.example.test#fragment")]
    [InlineData("baseUrl", "https://ccp.example.test/deploy\u0001ment")]
    [InlineData("baseUrl", "https://ccp.example.test/deploy\u007fment")]
    [InlineData("baseUrl", "https://ccp.example.test/deploy\r\nment")]
    [InlineData("appId", null)]
    [InlineData("appId", " ")]
    [InlineData("appId", 42)]
    [InlineData("timeoutSeconds", 0)]
    [InlineData("timeoutSeconds", -1)]
    [InlineData("timeoutSeconds", "invalid")]
    [InlineData("timeoutSeconds", true)]
    [InlineData("allowInsecureHttp", "invalid")]
    [InlineData("reason", 42)]
    [InlineData("clientCertificateKeyPath", "fixture.pem")]
    [InlineData("clientCertificatePassphrase", "fixture")]
    [InlineData("clientCertificatePassphraseEnv", "GANTRY_CCP_TEST_PASSPHRASE")]
    public void InvalidConfigurationIsRejected(string setting, object? value)
    {
        var handler = new StubHandler("{}");
        Assert.ThrowsAny<ArgumentException>(() =>
        {
            using var provider = new CyberArkSecretProvider(Config((setting, value)), handler);
        });
        Assert.Null(handler.Uri);
    }

    [Fact]
    public async Task HttpRequiresExplicitOptIn()
    {
        var handler = new StubHandler("""{"Content":"fixture"}""");
        using var provider = new CyberArkSecretProvider(Config(("baseUrl", "http://ccp.example.test"),
            ("allowInsecureHttp", true)), handler);

        using var lease = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync(PrivateKey, "latest")).Lease;

        Assert.Equal("http", handler.Uri?.Scheme);
    }

    [Fact]
    public void HttpRejectsClientCertificatesEvenWithOptIn()
    {
        var handler = new StubHandler("{}");
        Assert.ThrowsAny<ArgumentException>(() =>
        {
            using var provider = new CyberArkSecretProvider(Config(("baseUrl", "http://ccp.example.test"),
                ("allowInsecureHttp", true), ("clientCertificatePath", "fixture.pfx")), handler);
        });
    }

    [Fact]
    public void ClientCertificatePassphraseSettingsAreMutuallyExclusive()
    {
        var handler = new StubHandler("{}");
        var error = Assert.ThrowsAny<ArgumentException>(() =>
        {
            using var provider = new CyberArkSecretProvider(Config(("clientCertificatePath", "fixture.pfx"),
                ("clientCertificatePassphrase", "private-passphrase-fixture"),
                ("clientCertificatePassphraseEnv", "GANTRY_CCP_TEST_PASSPHRASE")), handler);
        });
        Assert.DoesNotContain("private-passphrase-fixture", error.ToString());
    }

    [Fact]
    public async Task UnreadableClientCertificateFailsBeforeRequestWithoutLeakingPathOrPassphrase()
    {
        var handler = new StubHandler("{}");
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "private-certificate-fixture.pfx");
        using var provider = new CyberArkSecretProvider(Config(("clientCertificatePath", path),
            ("clientCertificatePassphrase", "private-passphrase-fixture")), handler);

        var error = AssertFailure(SecretFailureKind.InvalidConfiguration,
            await provider.ResolveAsync(PrivateKey, "latest"));

        AssertRedacted(FailureText(error));
        Assert.DoesNotContain("private-certificate-fixture", FailureText(error));
        Assert.DoesNotContain("private-passphrase-fixture", FailureText(error));
        Assert.Null(handler.Uri);
    }

    private static SecretProviderConfig Config(params (string Key, object? Value)[] overrides)
    {
        var settings = new Dictionary<string, object?>
        {
            ["baseUrl"] = "https://ccp.example.test",
            ["appId"] = PrivateApp
        };
        foreach (var (key, value) in overrides)
            settings[key] = value;
        return new SecretProviderConfig("ccp", "cyberark") { Settings = settings };
    }

    private static Dictionary<string, string> ParseQuery(Uri uri) =>
        uri.Query.TrimStart('?').Split('&').Select(pair => pair.Split('=', 2))
            .ToDictionary(pair => Decode(pair[0]), pair => Decode(pair[1]), StringComparer.Ordinal);

    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));

    private static void AssertRedacted(Exception error)
    {
        Assert.Null(error.InnerException);
        AssertRedacted(error.ToString());
    }

    private static void AssertRedacted(string text)
    {
        Assert.DoesNotContain(PrivateApp, text);
        Assert.DoesNotContain(PrivateReason, text);
        Assert.DoesNotContain("private-safe-fixture", text);
        Assert.DoesNotContain("private-object-fixture", text);
        Assert.DoesNotContain(PrivateResponse, text);
        Assert.DoesNotContain("ccp.example.test", text);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        public StubHandler(string body, HttpStatusCode status = HttpStatusCode.OK)
            : this((_, _) => Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            })) { }

        public Uri? Uri { get; private set; }
        public HttpMethod? Method { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Uri = request.RequestUri;
            Method = request.Method;
            return send(request, cancellationToken);
        }
    }
}
