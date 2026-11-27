using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Azure.Core;
using Azure.Core.Diagnostics;
using Azure.Core.Pipeline;
using Azure.Security.KeyVault.Secrets;
using Gantry.Secrets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Gantry.IntegrationTests;

[Trait("Category", "Secrets")]
public sealed class SecretsIntegrationTests
{
    [Fact]
    public async Task KeyVaultUsesVersionedRestRequestsAndSanitizesFailures()
    {
        const string version = "9876543210abcdef9876543210abcdef";
        const string plaintext = "fixture-secret-must-not-appear-in-diagnostics";
        const string auth = "Bearer fixture-token";
        const string secretPath = "/secrets/settings";

        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));

        var requests = new ConcurrentQueue<(string Method, string Path, string ApiVersion, string Authorization)>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        await using var app = builder.Build();
        app.Run(async context =>
        {
            var request = context.Request;
            var path = request.Path.Value!;
            var authorization = request.Headers.Authorization.ToString();
            requests.Enqueue((request.Method, path, request.Query["api-version"].ToString(), authorization));
            if (authorization != auth)
            {
                context.Response.StatusCode = 401;
                context.Response.Headers.WWWAuthenticate =
                    "Bearer authorization=\"https://login.microsoftonline.com/fixture\", resource=\"https://vault.azure.net\"";
                return;
            }

            if (path == secretPath + "/" || path == secretPath || path == $"{secretPath}/{version}")
            {
                await context.Response.WriteAsJsonAsync(new
                {
                    value = plaintext,
                    id = $"https://{request.Host}{secretPath}/{version}"
                });
                return;
            }

            context.Response.StatusCode = path.StartsWith("/secrets/forbidden", StringComparison.Ordinal) ? 403 : 404;
            await context.Response.WriteAsJsonAsync(new
            {
                error = new { code = "FixtureError", message = plaintext }
            });
        });
        await app.StartAsync();

        var diagnostics = new ConcurrentQueue<string>();
        using var listener = new AzureEventSourceListener((_, message) => diagnostics.Enqueue(message), EventLevel.Verbose);
        using var httpClient = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, remote, _, _) => certificate.Equals(remote)
        });
        var options = new SecretClientOptions
        {
            DisableChallengeResourceVerification = true,
            Transport = new HttpClientTransport(httpClient)
        };
        var client = new SecretClient(new Uri(Assert.Single(app.Urls)), new FixtureCredential(), options);
        var provider = new AzureKeyVaultSecretProvider("fixture", client);

        using var latest = await provider.ResolveAsync("settings", "latest");
        Assert.Equal(version, latest.VersionId);
        Assert.Equal(plaintext, Encoding.UTF8.GetString(latest.Bytes.Span));
        using var pinned = await provider.ResolveAsync("settings", latest.VersionId!);
        Assert.Equal(version, pinned.VersionId);
        Assert.Equal(latest.Bytes.ToArray(), pinned.Bytes.ToArray());

        var forbidden = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await provider.ResolveAsync("forbidden", "latest"));
        var missing = await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
            await provider.ResolveAsync("missing", version));
        Assert.Contains("403", forbidden.Message);
        Assert.Contains("missing", missing.Message);
        Assert.DoesNotContain(plaintext, forbidden.ToString());
        Assert.DoesNotContain(plaintext, missing.ToString());

        Assert.All(requests, request =>
        {
            Assert.Equal("GET", request.Method);
            Assert.NotEmpty(request.ApiVersion);
        });
        Assert.Contains(requests, request => request.Authorization == "" && request.Path.TrimEnd('/') == secretPath);
        Assert.Equal([secretPath, $"{secretPath}/{version}", "/secrets/forbidden", $"/secrets/missing/{version}"],
            requests.Where(request => request.Authorization == auth).Select(request => request.Path.TrimEnd('/')).ToArray());
        Assert.NotEmpty(diagnostics);
        Assert.DoesNotContain(diagnostics, message => message.Contains(plaintext, StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task FileStoreResolvesPrivateVersionsAndRejectsInsecurePaths()
    {
        if (!OperatingSystem.IsLinux())
            return;

        const UnixFileMode directoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var temporary = Directory.CreateTempSubdirectory("gantry-secrets-");
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(temporary.FullName, "store"), directoryMode).FullName;
            var versions = Directory.CreateDirectory(Path.Combine(root, ".versions"), directoryMode).FullName;
            var keyPath = Directory.CreateDirectory(Path.Combine(versions, "settings"), directoryMode).FullName;
            var versionPath = Path.Combine(keyPath, "rev1");
            await File.WriteAllTextAsync(versionPath, "versioned fixture");
            File.SetUnixFileMode(versionPath, fileMode);

            var provider = new FileSecretProvider("fixture", root);
            using var lease = await provider.ResolveAsync("settings", "rev1");
            Assert.Equal("rev1", lease.VersionId);
            Assert.Equal("versioned fixture", Encoding.UTF8.GetString(lease.Bytes.Span));

            File.SetUnixFileMode(keyPath, directoryMode | UnixFileMode.GroupWrite);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await provider.ResolveAsync("settings", "rev1"));
            File.SetUnixFileMode(keyPath, directoryMode);
            File.SetUnixFileMode(versionPath, fileMode | UnixFileMode.OtherRead);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await provider.ResolveAsync("settings", "rev1"));

            File.SetUnixFileMode(versionPath, fileMode);
            File.CreateSymbolicLink(Path.Combine(keyPath, "linked"), versionPath);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await provider.ResolveAsync("settings", "linked"));
            Directory.CreateSymbolicLink(Path.Combine(temporary.FullName, "linked-store"), root);
            Assert.Throws<UnauthorizedAccessException>(() => new FileSecretProvider("fixture", Path.Combine(temporary.FullName, "linked-store")));

            Directory.CreateDirectory(Path.Combine(temporary.FullName, ".git"));
            Assert.Throws<ArgumentException>(() => new FileSecretProvider("fixture", root));
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    private sealed class FixtureCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("fixture-token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext,
            CancellationToken cancellationToken) => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}

internal sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
            Skip = "Requires Linux filesystem permissions.";
    }
}
