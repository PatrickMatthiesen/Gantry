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
