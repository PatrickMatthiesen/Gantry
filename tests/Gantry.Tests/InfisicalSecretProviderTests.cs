using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Secrets.Infisical;
using Xunit;
using static Gantry.Tests.SecretResultAssertions;

namespace Gantry.Tests;

public sealed partial class InfisicalSecretProviderTests
{
    private const string ClientId = "fixture-machine-id";
    private const string ClientSecret = "fixture-machine-secret+\"";
    private const string Token = "fixture-bearer-token";
    private const string Lookup = "fixture-project/prod/fixture-folder/FIXTURE_SECRET";
    private const string ResponseLiteral = "private-response-fixture";

    [Fact]
    public async Task LogsInAndResolvesTheExactVersionedSecretIntoAZeroableLease()
    {
        var envReads = new List<string>();
        var handler = new FakeHandler(async (request, cancellationToken) =>
        {
            Assert.Equal("https", request.RequestUri!.Scheme);
            Assert.Equal("infisical.example.test", request.RequestUri.Host);
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("/deployment/api/v1/auth/universal-auth/login", request.RequestUri.AbsolutePath);
                Assert.Null(request.Headers.Authorization);
                Assert.Equal("application/json", request.Content!.Headers.ContentType?.MediaType);
                using var body = JsonDocument.Parse(await request.Content.ReadAsByteArrayAsync(cancellationToken));
                Assert.Equal(ClientId, body.RootElement.GetProperty("clientId").GetString());
                Assert.Equal(ClientSecret, body.RootElement.GetProperty("clientSecret").GetString());
                return Login();
            }

            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(Token, request.Headers.Authorization?.Parameter);
            Assert.Equal("/deployment/api/v4/secrets/KEY%23%25", request.RequestUri.AbsolutePath);
            Assert.Equal("?projectId=project%26id&environment=prod&secretPath=%2Fparent%2FTeam%20A" +
                "&includeImports=false&expandSecretReferences=false&version=4", request.RequestUri.Query);
            Assert.Null(request.Content);
            return Reply(HttpStatusCode.OK, """{"secret":{"secretValue":"héllo\n\uD83D\uDE00\"","secretValueHidden":false,"version":4}}""");
        });
        using var client = CreateClient(handler);
        var provider = new InfisicalSecretProvider(Config(("clientIdEnv", "FIXTURE_ID"), ("clientSecretEnv", "FIXTURE_SECRET"),
            ("baseUrl", "https://infisical.example.test/deployment/")), client, name =>
            {
                envReads.Add(name);
                return name == "FIXTURE_ID" ? ClientId : ClientSecret;
            }, TimeProvider.System);

        Assert.Empty(envReads);
        using var lease = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync("project%26id/prod/parent/Team%20A/KEY%23%25", "004")).Lease;
        var bytes = lease.Bytes;
        Assert.Equal("héllo\n😀\"", Encoding.UTF8.GetString(bytes.Span));
        lease.Dispose();
        Assert.All(bytes.ToArray(), value => Assert.Equal(0, value));
        Assert.Equal(["FIXTURE_ID", "FIXTURE_SECRET"], envReads);
        Assert.Equal("vault", provider.Id);
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task ReusesAnUnexpiredTokenAndLogsInAgainAfterExpiry()
    {
        var clock = new ManualClock();
        var tokens = new List<string?>();
        var logins = 0;
        using var client = CreateClient(new FakeHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
                return Task.FromResult(Login($"token-{++logins}", ttl: 10));

            tokens.Add(request.Headers.Authorization?.Parameter);
            Assert.Equal("?projectId=project&environment=prod&secretPath=%2F&includeImports=false&expandSecretReferences=false",
                request.RequestUri!.Query);
            return Task.FromResult(Secret(""));
        }));
        var provider = CreateProvider(client, clock: clock);

        using var first = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync("project/prod/NAME", "latest")).Lease;
        clock.Advance(TimeSpan.FromSeconds(8));
        using var second = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync("project/prod/NAME", "latest")).Lease;
        clock.Advance(TimeSpan.FromSeconds(3));
        using var third = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync("project/prod/NAME", "latest")).Lease;

        Assert.Equal(["token-1", "token-1", "token-2"], tokens);
        Assert.Empty(third.Bytes.ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnauthorizedLookupRefreshesOnce(bool acceptRefreshedToken)
    {
        var logins = 0;
        var tokens = new List<string?>();
        var handler = new FakeHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
                return Task.FromResult(Login($"token-{++logins}"));
            tokens.Add(request.Headers.Authorization?.Parameter);
            return Task.FromResult(acceptRefreshedToken && tokens.Count == 2 ? Secret("new") :
                Reply(HttpStatusCode.Unauthorized, ResponseLiteral));
        });
        using var client = CreateClient(handler);
        var provider = CreateProvider(client);

        if (acceptRefreshedToken)
        {
            using var lease = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync(Lookup, "latest")).Lease;
            Assert.Equal("new"u8.ToArray(), lease.Bytes.ToArray());
        }
        else
        {
            var error = AssertFailure(SecretFailureKind.AccessDenied,
            await provider.ResolveAsync(Lookup, "latest"));
            AssertSafeError(error, "Infisical secret access was denied.");
        }
        Assert.Equal(["token-1", "token-2"], tokens);
        Assert.Equal(4, handler.RequestCount);
    }

    [Fact]
    public async Task SharesOneLoginAcrossConcurrentLookups()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokens = new ConcurrentQueue<string?>();
        var handler = new FakeHandler(async (request, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                entered.SetResult();
                await release.Task.WaitAsync(cancellationToken);
                return Login();
            }
            tokens.Enqueue(request.Headers.Authorization?.Parameter);
            return Secret("value");
        });
        using var client = CreateClient(handler);
        var provider = CreateProvider(client);
        var firstLookup = provider.ResolveAsync(Lookup, "latest").AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondLookup = provider.ResolveAsync(Lookup, "latest").AsTask();
        release.SetResult();

        using var first = Assert.IsType<SecretResolveResult.Ok>(await firstLookup).Lease;
        using var second = Assert.IsType<SecretResolveResult.Ok>(await secondLookup).Lease;
        Assert.Equal([Token, Token], tokens);
        Assert.Equal(3, handler.RequestCount);
    }

    [Theory]
    [InlineData(true, HttpStatusCode.Forbidden, "Infisical Universal Auth was denied.", SecretFailureKind.AccessDenied, 1)]
    [InlineData(false, HttpStatusCode.Forbidden, "Infisical secret access was denied.", SecretFailureKind.AccessDenied, 2)]
    [InlineData(false, HttpStatusCode.NotFound, "The Infisical secret is missing.", SecretFailureKind.NotFound, 2)]
    [InlineData(true, HttpStatusCode.TemporaryRedirect, "Infisical Universal Auth failed.", SecretFailureKind.ProviderError, 1)]
    [InlineData(false, HttpStatusCode.TemporaryRedirect, "Infisical secret lookup failed.", SecretFailureKind.ProviderError, 2)]
    public async Task RejectsDeniedMissingAndRedirectResponsesWithoutReadingTheirBodies(bool duringLogin, HttpStatusCode status,
        string message, SecretFailureKind kind, int requests)
    {
        using var faultBody = new WaitingStream();
        var handler = new FakeHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Post && !duringLogin)
                return Task.FromResult(Login());
            var response = new HttpResponseMessage(status)
            {
                ReasonPhrase = ResponseLiteral,
                Content = new StreamContent(faultBody)
            };
            response.Headers.Location = new Uri("https://redirect.example.test/" + ResponseLiteral);
            return Task.FromResult(response);
        });
        using var client = CreateClient(handler);
        var provider = CreateProvider(client);

        var error = AssertFailure(kind, await provider.ResolveAsync(Lookup, "latest"));
        AssertSafeError(error, message);
        Assert.Equal(requests, handler.RequestCount);
        Assert.False(faultBody.ReadStarted.Task.IsCompleted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationDuringBodyReadKeepsTheCallerTokenAndClearsTheResponse(bool duringLogin)
    {
        using var body = new WaitingStream();
        using var client = CreateClient(new FakeHandler((request, _) => Task.FromResult(
            request.Method == HttpMethod.Post && !duringLogin ? Login() :
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) })));
        var provider = CreateProvider(client);
        using var caller = new CancellationTokenSource();

        var lookup = provider.ResolveAsync(Lookup, "latest", caller.Token).AsTask();
        await body.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup);
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.DoesNotContain(ResponseLiteral, error.ToString());
        Assert.True(body.Disposed);
    }

    [Fact]
    public async Task BoundsTimeSpentReadingTheResponseBody()
    {
        using var body = new WaitingStream();
        using var client = CreateClient(new FakeHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) })));
        var provider = CreateProvider(client, Config(("timeoutSeconds", 0.1)));

        var error = AssertFailure(SecretFailureKind.Timeout, await provider.ResolveAsync(Lookup, "latest"));

        AssertSafeError(error, "The Infisical request timed out.");
        Assert.True(body.Disposed);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task BoundsBothResponseBodiesWithOrWithoutContentLength(bool duringLogin, bool declaredLength)
    {
        var json = duringLogin
            ? JsonSerializer.Serialize(new { accessToken = Token, expiresIn = 120 })
            : JsonSerializer.Serialize(new { secret = new { secretValue = "value" } });
        var bytes = Encoding.UTF8.GetBytes(json.PadRight(1024 * 1024 + 1));
        using var client = CreateClient(new FakeHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Post && !duringLogin)
                return Task.FromResult(Login());

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = declaredLength ? new ByteArrayContent(bytes) : new StreamContent(new UnseekableMemoryStream(bytes))
            });
        }));
        var provider = CreateProvider(client);

        var error = AssertFailure(SecretFailureKind.ProviderError, await provider.ResolveAsync(Lookup, "latest"));

        AssertSafeError(error, duringLogin ? "Infisical returned an unreadable Universal Auth response." :
            "Infisical returned an unreadable secret response.");
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"version\":5")]
    [InlineData(",\"version\":\"4\"")]
    [InlineData(",\"version\":null")]
    [InlineData(",\"version\":4.5")]
    [InlineData(",\"version\":2147483648")]
    [InlineData(",\"version\":4,\"version\":4")]
    public async Task RejectsPinnedResponseWithoutOneMatchingNumericVersion(string versionFields)
    {
        var response = $$"""{"secret":{"secretValue":"{{ResponseLiteral}}"{{versionFields}}} }""";
        using var client = CreateClient(new FakeHandler((request, _) => Task.FromResult(request.Method == HttpMethod.Post ?
            Login() : Reply(HttpStatusCode.OK, response))));
        var provider = CreateProvider(client);

        var error = AssertFailure(SecretFailureKind.ProviderError, await provider.ResolveAsync(Lookup, "4"));

        AssertSafeError(error, "Infisical returned an unreadable secret response.");
    }

    [Fact]
    public async Task LatestIgnoresVersionMetadata()
    {
        const string response = """{"secret":{"secretValue":"value","version":"unknown","version":null}}""";
        using var client = CreateClient(new FakeHandler((request, _) => Task.FromResult(request.Method == HttpMethod.Post ?
            Login() : Reply(HttpStatusCode.OK, response))));
        var provider = CreateProvider(client);

        using var lease = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync(Lookup, "latest")).Lease;

        Assert.Equal("value"u8.ToArray(), lease.Bytes.ToArray());
    }

    [Fact]
    public async Task LatestAcceptsAnEmptyValueWithRedactionExplicitlyFalse()
    {
        const string response = """{"secret":{"secretValue":"","isRedacted":false}}""";
        using var client = CreateClient(new FakeHandler((request, _) => Task.FromResult(request.Method == HttpMethod.Post ?
            Login() : Reply(HttpStatusCode.OK, response))));
        var provider = CreateProvider(client);

        using var lease = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync(Lookup, "latest")).Lease;

        Assert.True(lease.Bytes.IsEmpty);
    }

    [Theory]
    [InlineData("""{"secret":{"secretValue":"private-response-fixture","secretValueHidden":true}}""", "latest", true)]
    [InlineData("""{"secret":{"secretValue":"private-response-fixture","secretValueHidden":true,"version":4}}""", "4", true)]
    [InlineData("""{"secret":{"secretValue":"private-response-fixture","isRedacted":true}}""", "latest", true)]
    [InlineData("""{"secret":{"secretValue":"private-response-fixture","isRedacted":true,"version":4}}""", "4", true)]
    [InlineData("""{"secret":{"secretValue":"","isRedacted":true}}""", "latest", true)]
    [InlineData("""{"secret":{"secretValue":"","version":4}}""", "4", true)]
    [InlineData("""{"secret":{"secretValue":"","isRedacted":false,"version":4}}""", "4", true)]
    [InlineData("""{"secret":{"secretValue":"private-response-fixture","secretValue":"duplicate"}}""", "latest", false)]
    [InlineData("""{"secret":{"secretValue":"private-response-fixture"}} garbage""", "latest", false)]
    [InlineData("""{"secret":{"secretValue":7}}""", "latest", false)]
    public async Task RefusesHiddenRedactedAndMalformedSecretValues(string response, string version, bool accessDenied)
    {
        using var client = CreateClient(new FakeHandler((request, _) => Task.FromResult(request.Method == HttpMethod.Post ?
            Login() : Reply(HttpStatusCode.OK, response))));
        var provider = CreateProvider(client);

        var error = AssertFailure(accessDenied ? SecretFailureKind.AccessDenied : SecretFailureKind.ProviderError,
            await provider.ResolveAsync(Lookup, version));

        if (accessDenied)
            AssertSafeError(error, "Infisical secret access was denied.");
        else
            AssertSafeError(error, "Infisical returned an unreadable secret response.");
    }

    [Fact]
    public async Task SanitizesTransportErrors()
    {
        using var client = CreateClient(new FakeHandler((_, _) =>
            throw new HttpRequestException(ResponseLiteral, new InvalidOperationException(ClientSecret + Token + Lookup))));
        var provider = CreateProvider(client);

        var error = AssertFailure(SecretFailureKind.Unavailable, await provider.ResolveAsync(Lookup, "latest"));

        AssertSafeError(error, "Infisical request failed.");
    }

    [Theory]
    [InlineData("http://infisical.example.test")]
    [InlineData("https://private-response-fixture@infisical.example.test")]
    [InlineData("https://@infisical.example.test")]
    [InlineData("https:///private-response-fixture/infisical.example.test")]
    [InlineData("https://infisical.example.test/private-response-fixture?")]
    [InlineData("https://infisical.example.test/#private-response-fixture")]
    [InlineData("https://infisical.example.test\\@private-response-fixture")]
    public void RejectsUnsafeEndpoints(string endpoint)
    {
        var error = Assert.Throws<ArgumentException>(() => new InfisicalSecretProvider(Config(("baseUrl", endpoint))));
        AssertSafeError(error, "Infisical setting 'baseUrl' is missing or invalid.");
    }

    [Theory]
    [InlineData("project/SECRET", "latest")]
    [InlineData("project/prod//SECRET", "latest")]
    [InlineData("project/prod/../SECRET", "latest")]
    [InlineData("project/prod/%2e%2e", "latest")]
    [InlineData("project/prod/%2F", "latest")]
    [InlineData("project/prod/%FF%", "latest")]
    [InlineData("project/prod/%00", "latest")]
    [InlineData(Lookup, "0")]
    [InlineData(Lookup, "-1")]
    public async Task RejectsInvalidSelectorsBeforeSendingRequests(string key, string version)
    {
        var handler = new FakeHandler((_, _) => throw new InvalidOperationException());
        using var client = CreateClient(handler);
        var provider = CreateProvider(client);

        AssertFailure(SecretFailureKind.InvalidConfiguration, await provider.ResolveAsync(key, version));
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task DoesNotSendRequestsWhenCredentialsAreMissing()
    {
        var handler = new FakeHandler((_, _) => throw new InvalidOperationException());
        using var client = CreateClient(handler);
        var provider = new InfisicalSecretProvider(Config(), client, _ => null, TimeProvider.System);

        var error = AssertFailure(SecretFailureKind.InvalidConfiguration, await provider.ResolveAsync(Lookup, "latest"));

        AssertSafeError(error, "Infisical Universal Auth credentials are missing from the controller environment.");
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public void ProductionHandlerRejectsRedirectsAndUsesPlatformCertificateValidation()
    {
        using var handler = InfisicalSecretProvider.CreateHandler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
    }

    private static InfisicalSecretProvider CreateProvider(HttpClient client, SecretProviderConfig? config = null,
        TimeProvider? clock = null) =>
        new(config ?? Config(), client, name => name switch
        {
            "INFISICAL_CLIENT_ID" => ClientId,
            "INFISICAL_CLIENT_SECRET" => ClientSecret,
            _ => null
        }, clock ?? TimeProvider.System);

    private static HttpClient CreateClient(HttpMessageHandler handler) => new(handler) { Timeout = Timeout.InfiniteTimeSpan };

    private static SecretProviderConfig Config(params (string Name, object Value)[] overrides)
    {
        var settings = new Dictionary<string, object?> { ["baseUrl"] = "https://infisical.example.test" };
        foreach (var (name, value) in overrides)
            settings[name] = value;
        return new SecretProviderConfig("vault", "infisical") { Settings = settings };
    }

    private static HttpResponseMessage Login(string token = Token, int ttl = 120) =>
        Reply(HttpStatusCode.OK, JsonSerializer.Serialize(new { accessToken = token, expiresIn = ttl, tokenType = "Bearer" }));

    private static HttpResponseMessage Secret(string value) =>
        Reply(HttpStatusCode.OK, JsonSerializer.Serialize(new { secret = new { secretValue = value, secretValueHidden = false } }));

    private static HttpResponseMessage Reply(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static void AssertSafeError(Exception error, string expectedMessage)
    {
        Assert.Equal(expectedMessage, error.Message);
        Assert.Null(error.InnerException);
        AssertRedacted(error.ToString());
    }

    private static void AssertSafeError(SecretResolveResult.Failure failure, string expectedMessage)
    {
        Assert.Equal(expectedMessage, failure.SafeMessage);
        AssertRedacted(FailureText(failure));
    }

    private static void AssertRedacted(string diagnostic)
    {
        foreach (var value in new[] { ClientId, ClientSecret, Token, Lookup, ResponseLiteral })
            Assert.DoesNotContain(value, diagnostic);
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        private int _requests;
        public int RequestCount => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return send(request, cancellationToken);
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan span) => _timestamp += span.Ticks;
    }

    private sealed class UnseekableMemoryStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }

    private sealed class WaitingStream : MemoryStream
    {
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
