using System.Text;
using Azure;
using Azure.Security.KeyVault.Secrets;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Secrets;
using Xunit;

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

        using var lease = await resolver.ResolveAsync(new SecretRef("MEMORY", "db", "v7"));

        Assert.Equal(value.ToArray(), lease.Bytes.ToArray());
        Assert.Equal("v7", lease.VersionId);
    }

    [Fact]
    public async Task CompositeReportsUnknownProviderWithoutKey()
    {
        var resolver = new CompositeSecretResolver([]);

        var error = await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
            await resolver.ResolveAsync(new SecretRef("missing", "private-key-name")));

        Assert.Contains("missing", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-key-name", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InMemoryLeasesCanBeErasedIndependently()
    {
        var provider = new InMemorySecretProvider("memory", new Dictionary<string, string> { ["db"] = "tést" });
        var first = await provider.ResolveAsync("db", "latest");
        using var second = await provider.ResolveAsync("db", "latest");
        var bytes = first.Bytes;

        first.Dispose();

        Assert.Equal(new byte[bytes.Length], bytes.ToArray());
        Assert.Equal("tést", Encoding.UTF8.GetString(second.Bytes.Span));
        await Assert.ThrowsAsync<KeyNotFoundException>(async () => await provider.ResolveAsync("db", "missing"));
    }

    [Fact]
    public async Task EnvironmentProviderUsesPrefix()
    {
        var prefix = $"GANTRY_TEST_{Guid.NewGuid():N}_";
        Environment.SetEnvironmentVariable(prefix + "TOKEN", "tést");
        try
        {
            var provider = new EnvironmentSecretProvider("env", prefix);
            using var lease = await provider.ResolveAsync("TOKEN", "latest");
            Assert.Equal("tést", Encoding.UTF8.GetString(lease.Bytes.Span));
            await Assert.ThrowsAsync<KeyNotFoundException>(async () => await provider.ResolveAsync("MISSING", "latest"));
            await Assert.ThrowsAsync<NotSupportedException>(async () => await provider.ResolveAsync("TOKEN", "old"));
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

        using var lease = await provider.ResolveAsync("db", "latest");

        Assert.Null(client.RequestedVersion);
        Assert.Equal("resolved-version", lease.VersionId);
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

        using var lease = await provider.ResolveAsync("db", "latest");

        Assert.Equal("secret", Encoding.UTF8.GetString(lease.Bytes.Span));
        await Assert.ThrowsAsync<ArgumentException>(async () => await provider.ResolveAsync("../db", "latest"));
        await Assert.ThrowsAsync<KeyNotFoundException>(async () => await provider.ResolveAsync("absent", "latest"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.GroupRead);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await provider.ResolveAsync("db", "latest"));
        }
    }

    private sealed class StubSecretClient : SecretClient
    {
        public string? RequestedVersion { get; private set; }

        public override Task<Response<KeyVaultSecret>> GetSecretAsync(
            string name, string? version = null, CancellationToken cancellationToken = default)
        {
            RequestedVersion = version;
            var properties = SecretModelFactory.SecretProperties(name: name, version: "resolved-version");
            return Task.FromResult(Response.FromValue(SecretModelFactory.KeyVaultSecret(properties, "test"), null!));
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("gantry-secrets-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
