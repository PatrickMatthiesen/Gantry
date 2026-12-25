using System.Text;
using Azure;
using Azure.Security.KeyVault.Secrets;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Model;
using Gantry.Host;
using Gantry.Secrets;
using Gantry.Secrets.AzureKeyVault;
using Spectre.Console;
using Xunit;
using static Gantry.Tests.SecretResultAssertions;

namespace Gantry.Tests;

public sealed class SecretsTests
{
    [Fact]
    public async Task CompositeRoutesProviderAndConcreteVersion()
    {
        ReadOnlyMemory<byte> value = new byte[] { 0, 255, 3 };
        var provider = new InMemorySecretProvider("memory",
            new Dictionary<(string, string), ReadOnlyMemory<byte>> { [("db", "v7")] = value });
        var resolver = new CompositeSecretResolver([provider]);

        using var lease = Assert.IsType<SecretResolveResult.Ok>(await resolver.ResolveAsync(new SecretRef("MEMORY", "db", "v7"))).Lease;

        Assert.Equal(value.ToArray(), lease.Bytes.ToArray());
        Assert.Equal("v7", lease.VersionId);
    }

    [Fact]
    public async Task CompositeReportsUnknownProviderWithoutKey()
    {
        var resolver = new CompositeSecretResolver([]);

        var error = AssertFailure(SecretFailureKind.NotFound,
            await resolver.ResolveAsync(new SecretRef("missing", "private-key-name")));

        Assert.Equal("SECRET_NOT_FOUND", error.Code);
        Assert.DoesNotContain("missing", error.SafeMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("private-key-name", error.SafeMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompositeDisposesALeaseReturnedAfterCancellation()
    {
        var completion = new TaskCompletionSource<SecretResolveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new CompositeSecretResolver([new DelayedProvider(completion.Task)]);
        using var caller = new CancellationTokenSource();
        var pending = resolver.ResolveAsync(new SecretRef("delayed", "key"), caller.Token).AsTask();
        var bytes = "secret"u8.ToArray();

        caller.Cancel();
        completion.SetResult(new SecretResolveResult.Ok(new SecretLease(bytes)));

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Equal(new byte[bytes.Length], bytes);
    }

    [Fact]
    public async Task InMemoryLeasesCanBeErasedIndependently()
    {
        var provider = new InMemorySecretProvider("memory", new Dictionary<string, string> { ["db"] = "tést" });
        var first = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync("db", "latest")).Lease;
        using var second = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync("db", "latest")).Lease;
        var bytes = first.Bytes;

        first.Dispose();

        Assert.Equal(new byte[bytes.Length], bytes.ToArray());
        Assert.Equal("tést", Encoding.UTF8.GetString(second.Bytes.Span));
        AssertFailure(SecretFailureKind.NotFound, await provider.ResolveAsync("db", "missing"));
    }

    [Fact]
    public async Task EnvironmentProviderUsesPrefix()
    {
        var prefix = $"GANTRY_TEST_{Guid.NewGuid():N}_";
        Environment.SetEnvironmentVariable(prefix + "TOKEN", "tést");
        try
        {
            var provider = new EnvironmentSecretProvider("env", prefix);
            using var lease = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync("TOKEN", "latest")).Lease;
            Assert.Equal("tést", Encoding.UTF8.GetString(lease.Bytes.Span));
            AssertFailure(SecretFailureKind.NotFound, await provider.ResolveAsync("MISSING", "latest"));
            AssertFailure(SecretFailureKind.InvalidConfiguration, await provider.ResolveAsync("TOKEN", "old"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(prefix + "TOKEN", null);
        }
    }

    [Fact]
    public async Task AzureProviderPinsTheVersionReturnedForLatest()
    {
        var client = new StubSecretClient();
        var provider = new AzureKeyVaultSecretProvider("vault", client);

        using var lease = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync("db", "latest")).Lease;

        Assert.Null(client.RequestedVersion);
        Assert.Equal("resolved-version", lease.VersionId);
    }

    [Theory]
    [InlineData(401, SecretFailureKind.AccessDenied)]
    [InlineData(403, SecretFailureKind.AccessDenied)]
    [InlineData(404, SecretFailureKind.NotFound)]
    [InlineData(408, SecretFailureKind.Timeout)]
    [InlineData(429, SecretFailureKind.Unavailable)]
    [InlineData(500, SecretFailureKind.Unavailable)]
    public async Task AzureProviderReturnsSafeHttpFailures(int status, SecretFailureKind kind)
    {
        const string privateText = "private-azure-response";
        var client = new StubSecretClient { Error = new RequestFailedException(status, privateText) };
        var provider = new AzureKeyVaultSecretProvider("vault", client);

        var failure = AssertFailure(kind, await provider.ResolveAsync("db", "latest"));

        Assert.DoesNotContain(privateText, FailureText(failure));
    }

    [Theory]
    [InlineData(false, "https://vault.example.test/", "unsupported kind")]
    [InlineData(true, "http://private-endpoint.example.test", "must be an HTTPS vault endpoint")]
    [InlineData(true, "https://vault.example.test/", null)]
    public async Task AzureProviderRequiresRegistrationAndValidatesTheEndpointOffline(
        bool register, string vaultUri, string? expectedError)
    {
        using var directory = new TemporaryDirectory();
        var manifest = Path.Combine(directory.Path, "gantry.solution.yaml");
        File.WriteAllText(manifest, "name: example\nenvironments: [dev.yaml]");
        File.WriteAllText(Path.Combine(directory.Path, "dev.yaml"), $$"""
            targets: [{id: first, address: first.example.test, os: linux}]
            secretProviders:
              - id: vault
                kind: azureKeyVault
                settings: {vaultUri: '{{vaultUri}}'}
            """);
        using var terminal = new StringWriter();
        using var output = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(terminal) });
        var builder = GantryHost.CreateBuilder(["check", "deploy", "--solution", manifest, "--json"])
            .AddPipeline("deploy", () => PipelineBuilder.Build("deploy", _ => { }));
        if (register)
            builder.AddAzureKeyVaultSecretProvider();

        var exitCode = await builder.RunAsync(console, output);

        Assert.Equal(expectedError is null ? 0 : 1, exitCode);
        if (expectedError is not null)
            Assert.Contains(expectedError, output.ToString());
        Assert.DoesNotContain(vaultUri, output.ToString());
    }

    [Fact]
    public void DriftDetectorUsesIndependentPerRunKeys()
    {
        using var lease = new SecretLease("secret"u8.ToArray());
        using var first = new SecretDriftDetector();
        using var second = new SecretDriftDetector();

        var digest = first.ComputeDigest("secret"u8);
        Assert.True(first.MatchesDigest(lease, digest));
        Assert.False(second.MatchesDigest(lease, digest));
        Assert.True(first.Matches(lease, "secret"u8));
        Assert.False(first.Matches(lease, "different"u8));
        first.Dispose();
        Assert.Throws<ObjectDisposedException>(() => first.ComputeDigest("secret"u8));
    }

    [Theory]
    [InlineData("key:\n-----BEGIN RSA PRIVATE KEY-----\nfixture\n-----END RSA PRIVATE KEY-----", "key:\n[redacted]")]
    [InlineData("-----BEGIN PRIVATE KEY-----\nfixture\n-----END PRIVATE KEY-----", "[redacted]")]
    [InlineData("Authorization: Bearer a.b_c-42", "Authorization: Bearer [redacted]")]
    [InlineData("authorization: basic Zml4dHVyZQ==", "authorization: basic [redacted]")]
    [InlineData("GitHub ghp_fixture01 gho_fixture02 ghu_fixture03 ghs_fixture04 ghr_fixture05 github_pat_fixture06",
        "GitHub [redacted] [redacted] [redacted] [redacted] [redacted] [redacted]")]
    [InlineData("AWS AKIA1234567890ABCDEF", "AWS [redacted]")]
    [InlineData("Slack xoxb-fixture xoxa-fixture xoxp-fixture xoxr-fixture xoxs-fixture",
        "Slack [redacted] [redacted] [redacted] [redacted] [redacted]")]
    [InlineData("Stripe sk_live_fixture1 rk_live_fixture2", "Stripe [redacted] [redacted]")]
    [InlineData("JWT eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJmaXh0dXJlIn0.signature_1", "JWT [redacted]")]
    [InlineData("https://blob.example/?sv=1&sig=abc%2Bdef%3D&sp=r", "https://blob.example/?sv=1&sig=[redacted]&sp=r")]
    [InlineData("https://blob.example/?sig=abc#fragment", "https://blob.example/?sig=[redacted]#fragment")]
    [InlineData("Server=local;Password=two words;AccountKey=abc==;SharedAccessKey=xyz==;",
        "Server=local;Password=[redacted];AccountKey=[redacted];SharedAccessKey=[redacted];")]
    [InlineData("api_key=abc password=def secret='two words' token=ghi", "api_key=[redacted] password=[redacted] secret='[redacted]' token=[redacted]")]
    [InlineData("sig=abc&sv=1", "sig=[redacted]&sv=1")]
    [InlineData("Password='two; words';Server=local", "Password='[redacted]';Server=local")]
    [InlineData("200 OK PHP 8.4.3 192.168.1.150", "200 OK PHP 8.4.3 192.168.1.150")]
    public void RedactorScrubsKnownPatternsAndPreservesOtherText(string input, string expected)
    {
        var redactor = new SecretRedactor();
        Assert.Equal(expected, redactor.Redact(input));
        Assert.Equal(expected, redactor.Redact(expected));
    }

    [Fact]
    public void RedactorMasksTheEntirePatternWhenAnActiveValueOverlapsIt()
    {
        var redactor = new SecretRedactor();
        using var lease = new SecretLease("fixture"u8.ToArray());
        using var registration = redactor.Register(lease);

        Assert.Equal("GitHub [redacted]", redactor.Redact("GitHub ghp_fixture1234"));
    }

    [Fact]
    public void RedactorPreservesLineEndingsInMultilineMatchesWhenRequested()
    {
        var redactor = new SecretRedactor();
        using var lease = new SecretLease("first\r\nsecond\n"u8.ToArray());
        using var registration = redactor.Register(lease);
        const string text = "prefix first\r\nsecond\n-----BEGIN PRIVATE KEY-----\nfixture\n-----END PRIVATE KEY-----\ntail";

        Assert.Equal("prefix [REDACTED][redacted]\ntail", redactor.Redact(text));
        Assert.Equal("prefix [REDACTED]\r\n[REDACTED]\n[redacted]\n[redacted]\n[redacted]\ntail",
            redactor.RedactFileText(text));
    }

    [Fact]
    public void RedactorBoundsFileTextMatchesAcrossDuplicateRegistrations()
    {
        var redactor = new SecretRedactor();
        using var first = new SecretLease("z"u8.ToArray());
        using var second = new SecretLease("z"u8.ToArray());
        using var firstRegistration = redactor.Register(first);
        var text = string.Concat(Enumerable.Repeat("z\n", 40_000));

        var redacted = Assert.IsType<string>(redactor.RedactFileText(text));
        Assert.DoesNotContain("z", redacted);
        using var secondRegistration = redactor.Register(second);
        Assert.Null(redactor.RedactFileText(text));
    }

    [Fact]
    public void RedactorFindsLongOverlappingFileTextMatchesWithinWorkLimits()
    {
        var redactor = new SecretRedactor();
        using var lease = new SecretLease(System.Text.Encoding.UTF8.GetBytes(new string('q', 150_000)));
        using var registration = redactor.Register(lease);
        var text = "before " + new string('q', 200_000) + " after";

        Assert.Equal("before [REDACTED] after", redactor.RedactFileText(text));
    }

    [Fact]
    public void RedactorRemovesUnicodeRepeatsAndOverlappingActiveValues()
    {
        var redactor = new SecretRedactor();
        using var first = new SecretLease("abc"u8.ToArray());
        using var second = new SecretLease("bcdé"u8.ToArray());
        using var empty = new SecretLease([]);
        using var firstRegistration = redactor.Register(first);
        using var secondRegistration = redactor.Register(second);
        using var emptyRegistration = redactor.Register(empty);

        Assert.Equal("[REDACTED] and [REDACTED]", redactor.Redact("abcdé and abc"));
        Assert.Equal("something else", redactor.Redact("something else"));
        secondRegistration.Dispose();
        Assert.Equal("[REDACTED]dé", redactor.Redact("abcdé"));
    }

    [Fact]
    public async Task FileProviderReadsOwnerOnlyFileAndRejectsTraversal()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "db");
        await File.WriteAllBytesAsync(path, "secret"u8.ToArray());
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var provider = new FileSecretProvider("file", directory.Path);

        using var lease = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync("db", "latest")).Lease;

        Assert.Equal("secret", Encoding.UTF8.GetString(lease.Bytes.Span));
        AssertFailure(SecretFailureKind.InvalidConfiguration, await provider.ResolveAsync("../db", "latest"));
        AssertFailure(SecretFailureKind.NotFound, await provider.ResolveAsync("absent", "latest"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.GroupRead);
            AssertFailure(SecretFailureKind.AccessDenied, await provider.ResolveAsync("db", "latest"));
        }
    }

    [Fact]
    public void SecretFailureValidatesDiagnosticFieldsUpFront()
    {
        var failure = new SecretResolveResult.Failure(SecretFailureKind.Unavailable, "PASSBOLT_CLI_MISSING",
            "The Passbolt CLI is unavailable.", "Install passbolt-cli on the controller.");
        Assert.Equal(SecretFailureKind.Unavailable, failure.Kind);
        Assert.Equal("PASSBOLT_CLI_MISSING", failure.Code);
        Assert.Equal("The Passbolt CLI is unavailable.", failure.SafeMessage);
        Assert.Equal("Install passbolt-cli on the controller.", failure.Suggestion);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SecretResolveResult.Failure((SecretFailureKind)999, "CODE", "Message."));
        Assert.Throws<ArgumentException>(() =>
            new SecretResolveResult.Failure(SecretFailureKind.NotFound, "BAD CODE", "Message."));
        Assert.Throws<ArgumentException>(() =>
            new SecretResolveResult.Failure(SecretFailureKind.NotFound, "CODE", "Line 1\nLine 2"));
        Assert.Throws<ArgumentException>(() =>
            new SecretResolveResult.Failure(SecretFailureKind.NotFound, "CODE", "Message.", "Bad\tsuggestion"));
    }

    private sealed class StubSecretClient : SecretClient
    {
        public string? RequestedVersion { get; private set; }
        public RequestFailedException? Error { get; init; }

        public override Task<Response<KeyVaultSecret>> GetSecretAsync(
            string name, string? version = null, CancellationToken cancellationToken = default)
        {
            if (Error is { } error)
                throw error;
            RequestedVersion = version;
            var properties = SecretModelFactory.SecretProperties(name: name, version: "resolved-version");
            return Task.FromResult(Response.FromValue(SecretModelFactory.KeyVaultSecret(properties, "test"), null!));
        }
    }

    private sealed class DelayedProvider(Task<SecretResolveResult> completion) : ISecretProvider
    {
        public string Id => "delayed";

        public ValueTask<SecretResolveResult> ResolveAsync(string key, string version, CancellationToken cancellationToken) =>
            new(completion);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("gantry-secrets-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
