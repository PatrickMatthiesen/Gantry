using System.Net;
using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Secrets.OpenBao;
using Xunit;
using static Gantry.Tests.SecretResultAssertions;

namespace Gantry.Tests;

public sealed partial class OpenBaoSecretProviderTests
{
    private const string BaseUrl = "https://openbao.example.test/proxy";
    private const string Mount = "private-mount-fixture/team";
    private const string Key = "apps/private-path-fixture#private-field-fixture";
    private const string Token = "private-token-fixture";
    private const string Secret = "private-response-fixture";
    private const string Body = """{"data":{"data":{"private-field-fixture":"private-response-fixture"},"metadata":{"version":17}}}""";

    [Theory]
    [InlineData("latest", "")]
    [InlineData("17", "?version=17")]
    public async Task ReadsTheSelectedKvV2StringWithTheControllerToken(string version, string query)
    {
        using var token = new TokenEnvironment();
        using var handler = new StubHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https", request.RequestUri?.Scheme);
            Assert.Equal("/proxy/v1/" + Mount + "/data/apps/cr%C3%A9d%3F%26", request.RequestUri?.AbsolutePath);
            Assert.Equal(query, request.RequestUri?.Query);
            Assert.Equal(Token, Assert.Single(request.Headers.GetValues("X-Vault-Token")));
            return Task.FromResult(Response(
                """{"data":{"metadata":{"version":17},"data":{"other":"unused","p\u0061ss":"t\u00e9st\n\uD83D\uDE00"}}}"""));
        });
        var provider = new OpenBaoSecretProvider(Config(token), handler);

        using var lease = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync("apps/créd?&#pass", version)).Lease;

        Assert.Equal("ops", provider.Id);
        Assert.Equal("tést\n😀", Encoding.UTF8.GetString(lease.Bytes.Span));
        var bytes = lease.Bytes;
        lease.Dispose();
        Assert.Equal(new byte[bytes.Length], bytes.ToArray());
        Assert.Throws<ObjectDisposedException>(() => lease.Bytes);
        Assert.Equal(1, handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, SecretFailureKind.AccessDenied)]
    [InlineData(HttpStatusCode.Forbidden, SecretFailureKind.AccessDenied)]
    [InlineData(HttpStatusCode.TemporaryRedirect, SecretFailureKind.ProviderError)]
    [InlineData(HttpStatusCode.InternalServerError, SecretFailureKind.Unavailable)]
    public async Task HttpFailureIsRedactedAndDoesNotTriggerAnotherRequest(HttpStatusCode status, SecretFailureKind kind)
    {
        using var token = new TokenEnvironment();
        using var handler = new StubHandler((_, _) =>
        {
            var response = Response(Secret, status);
            response.Headers.Location = new Uri("https://redirect.example.test/" + Secret);
            return Task.FromResult(response);
        });
        var provider = new OpenBaoSecretProvider(Config(token), handler);

        var error = AssertFailure(kind, await provider.ResolveAsync(Key, "latest"));

        AssertRedacted(FailureText(error));
        Assert.Equal(1, handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, Secret)]
    [InlineData(HttpStatusCode.OK, """{"data":{"data":{"other":"private-response-fixture"}}}""")]
    [InlineData(HttpStatusCode.OK, """{"data":{"data":{"private-field-fixture":null,"other":"private-response-fixture"}}}""")]
    [InlineData(HttpStatusCode.OK, """{"data":{"data":null,"metadata":{"version":17}}}""")]
    public async Task MissingPathOrFieldProducesARedactedError(HttpStatusCode status, string body)
    {
        using var token = new TokenEnvironment();
        using var handler = new StubHandler(body, status);
        var provider = new OpenBaoSecretProvider(Config(token), handler);

        var error = AssertFailure(SecretFailureKind.NotFound, await provider.ResolveAsync(Key, "17"));

        AssertRedacted(FailureText(error));
    }

    [Theory]
    [InlineData(Secret, "latest")]
    [InlineData(Body + Secret, "latest")]
    [InlineData(Body, "18")]
    [InlineData("""{"data":{"data":{"private-field-fixture":"private-response-fixture"}}}""", "17")]
    [InlineData("""{"data":{"data":{"private-field-fixture":42,"other":"private-response-fixture"}}}""", "latest")]
    [InlineData("""{"data":{"data":{"private-field-fixture":"private-response-fixture","private-field-fixture":"duplicate"}}}""", "latest")]
    public async Task InvalidResponseIsRedacted(string body, string version)
    {
        using var token = new TokenEnvironment();
        using var handler = new StubHandler(body);
        var provider = new OpenBaoSecretProvider(Config(token), handler);

        var error = AssertFailure(SecretFailureKind.ProviderError, await provider.ResolveAsync(Key, version));

        AssertRedacted(FailureText(error));
    }

    [Fact]
    public async Task TransportExceptionsDoNotExposeTheUriHeaderOrInnerError()
    {
        using var token = new TokenEnvironment();
        using var handler = new StubHandler((request, _) => throw new HttpRequestException(
            request.RequestUri + " " + Assert.Single(request.Headers.GetValues("X-Vault-Token")),
            new IOException(Secret)));
        var provider = new OpenBaoSecretProvider(Config(token), handler);

        var error = AssertFailure(SecretFailureKind.Unavailable, await provider.ResolveAsync(Key, "latest"));

        AssertRedacted(FailureText(error));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCancellationInterruptsHeadersAndBody(bool readingBody)
    {
        using var token = new TokenEnvironment();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new StubHandler(async (_, cancellationToken) =>
        {
            if (readingBody)
                return new HttpResponseMessage { Content = new StreamContent(new ReadGate(entered)) };
            await WaitForCancellation(entered, cancellationToken);
            return Response(Body);
        });
        var provider = new OpenBaoSecretProvider(Config(token), handler);
        using var cancellation = new CancellationTokenSource();
        var resolving = provider.ResolveAsync(Key, "latest", cancellation.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await resolving.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        AssertRedacted(error);
    }

    [Fact]
    public async Task TimeoutAlsoBoundsTheBodyRead()
    {
        using var token = new TokenEnvironment();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage
        {
            Content = new StreamContent(new ReadGate(entered))
        }));
        var provider = new OpenBaoSecretProvider(Config(token, ("timeoutSeconds", 1L)), handler);

        var error = AssertFailure(SecretFailureKind.Timeout,
            await provider.ResolveAsync(Key, "latest").AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.True(entered.Task.IsCompletedSuccessfully);
        AssertRedacted(FailureText(error));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResponseLimitAppliesWithAndWithoutContentLength(bool knownLength)
    {
        using var token = new TokenEnvironment();
        const int maxResponseBytes = 1024 * 1024;
        using var handler = new StubHandler((_, _) =>
        {
            var body = Body.PadRight(maxResponseBytes + 1);
            var response = knownLength
                ? Response(body)
                : new HttpResponseMessage { Content = new StreamContent(new UnboundedLengthStream(Encoding.UTF8.GetBytes(body))) };
            return Task.FromResult(response);
        });
        var provider = new OpenBaoSecretProvider(Config(token), handler);

        var error = AssertFailure(SecretFailureKind.ProviderError, await provider.ResolveAsync(Key, "latest"));

        AssertRedacted(FailureText(error));
    }

    [Fact]
    public async Task ResponseAtTheLimitIsAccepted()
    {
        using var token = new TokenEnvironment();
        using var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage
        {
            Content = new StreamContent(new UnboundedLengthStream(Encoding.UTF8.GetBytes(Body.PadRight(1024 * 1024))))
        }));
        var provider = new OpenBaoSecretProvider(Config(token), handler);

        using var lease = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync(Key, "latest")).Lease;

        Assert.Equal(Secret, Encoding.UTF8.GetString(lease.Bytes.Span));
    }

    [Theory]
    [InlineData("baseUrl", "http://openbao.example.test")]
    [InlineData("baseUrl", "https://user:private-token-fixture@openbao.example.test")]
    [InlineData("baseUrl", "https://@openbao.example.test")]
    [InlineData("baseUrl", BaseUrl + "?private-response-fixture")]
    [InlineData("baseUrl", "https:///openbao.example.test")]
    [InlineData("mount", "private-mount-fixture/../other")]
    [InlineData("mount", "private-mount-fixture//team")]
    [InlineData("tokenEnv", "private-token-fixture")]
    [InlineData("timeoutSeconds", 0)]
    [InlineData("timeoutSeconds", 301)]
    [InlineData("token", Token)]
    public void InvalidConfigurationIsRedacted(string name, object value)
    {
        using var token = new TokenEnvironment();
        var error = Assert.ThrowsAny<ArgumentException>(() => new OpenBaoSecretProvider(Config(token, (name, value))));

        AssertRedacted(error);
    }

    [Theory]
    [InlineData("private-path-fixture", "latest")]
    [InlineData("private-path-fixture#", "latest")]
    [InlineData("/private-path-fixture#private-field-fixture", "latest")]
    [InlineData("private-path-fixture/./secret#private-field-fixture", "latest")]
    [InlineData("private-path-fixture/../secret#private-field-fixture", "latest")]
    [InlineData("private-path-fixture/%2e%2e#private-field-fixture", "latest")]
    [InlineData(Key, "0")]
    [InlineData(Key, "+1")]
    [InlineData(Key, "1&secret=private-response-fixture")]
    public async Task InvalidReferenceIsRejectedBeforeSending(string key, string version)
    {
        using var token = new TokenEnvironment();
        using var handler = new StubHandler(Body);
        var provider = new OpenBaoSecretProvider(Config(token), handler);

        var error = AssertFailure(SecretFailureKind.InvalidConfiguration, await provider.ResolveAsync(key, version));

        AssertRedacted(FailureText(error));
        Assert.Equal(0, handler.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Token + "\r\nX-Unwanted: value")]
    public async Task MissingOrInvalidControllerTokenStopsTheRequest(string? value)
    {
        using var token = new TokenEnvironment(value);
        using var handler = new StubHandler(Body);
        var provider = new OpenBaoSecretProvider(Config(token), handler);

        var error = AssertFailure(SecretFailureKind.InvalidConfiguration, await provider.ResolveAsync(Key, "latest"));

        AssertRedacted(FailureText(error));
        Assert.Equal(0, handler.Requests);
    }

    private static SecretProviderConfig Config(TokenEnvironment token, params (string Name, object Value)[] overrides)
    {
        var settings = new Dictionary<string, object?>
        {
            ["baseUrl"] = BaseUrl,
            ["mount"] = Mount,
            ["tokenEnv"] = token.Name
        };
        foreach (var (name, value) in overrides)
            settings[name] = value;
        return new SecretProviderConfig("ops", "openbao") { Settings = settings };
    }

    private static HttpResponseMessage Response(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static void AssertRedacted(Exception error)
    {
        Assert.Null(error.InnerException);
        AssertRedacted(error.ToString());
    }

    private static void AssertRedacted(string output)
    {
        foreach (var value in new[] { "openbao.example.test", "private-mount-fixture", "private-path-fixture",
                     "private-field-fixture", Token, Secret })
            Assert.DoesNotContain(value, output, StringComparison.Ordinal);
    }

    private static async Task WaitForCancellation(TaskCompletionSource entered, CancellationToken cancellationToken)
    {
        entered.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    private sealed class TokenEnvironment : IDisposable
    {
        public string Name { get; } = $"GANTRY_TEST_BAO_{Guid.NewGuid():N}";

        public TokenEnvironment(string? value = Token) => Environment.SetEnvironmentVariable(Name, value);

        public void Dispose() => Environment.SetEnvironmentVariable(Name, null);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        public StubHandler(string body, HttpStatusCode status = HttpStatusCode.OK)
            : this((_, _) => Task.FromResult(Response(body, status))) { }

        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return send(request, cancellationToken);
        }
    }

    private class UnboundedLengthStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }

    private sealed class ReadGate(TaskCompletionSource entered) : UnboundedLengthStream([])
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await WaitForCancellation(entered, cancellationToken);
            return 0;
        }
    }
}
