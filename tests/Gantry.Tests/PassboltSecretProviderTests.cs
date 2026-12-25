using System.Diagnostics;
using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Secrets.Passbolt;
using Xunit;
using static Gantry.Tests.SecretResultAssertions;

namespace Gantry.Tests;

[Collection(nameof(PassboltCliFixture))]
public sealed class PassboltSecretProviderTests
{
    [PassboltUnixFact]
    public async Task ResolvesOnlyThePasswordAndClearsTheLease()
    {
        using var cli = new PassboltCliFixture("""
            printf '%s\n' '{"username":"other","secret":{"password":"nested"},"password":"t\u00e9st\n\uD83D\uDE00\"\\"}'
            printf '%s\n' 'ignored verification warning' >&2
            """);

        var provider = new PassboltSecretProvider(cli.Config());
        using var lease = Assert.IsType<SecretResolveResult.Ok>(await provider.ResolveAsync(PassboltCliFixture.ResourceId.ToUpperInvariant(), "latest")).Lease;

        Assert.Equal(PassboltCliFixture.ProviderId, provider.Id);
        Assert.True(File.Exists(cli.InvocationPath));
        Assert.Equal("tést\n😀\"\\", Encoding.UTF8.GetString(lease.Bytes.Span));
        var bytes = lease.Bytes;
        lease.Dispose();
        Assert.Equal(new byte[bytes.Length], bytes.ToArray());
        Assert.Throws<ObjectDisposedException>(() => lease.Bytes);
    }

    [PassboltUnixTheory]
    [InlineData("access denied")]
    [InlineData("resource missing")]
    [InlineData("reading Password: EOF")]
    [InlineData("decrypting Resource")]
    public async Task FailedLookupsDisregardStdoutAndRedactStderr(string failure)
    {
        using var cli = new PassboltCliFixture($$"""
            printf '%s\n' '{"password":"{{PassboltCliFixture.PrivateText}}"}'
            printf '%s\n' '{{failure}}: {{PassboltCliFixture.PrivateText}}' "$0" "$4" "$7" >&2
            exit 1
            """);

        var error = AssertFailure(SecretFailureKind.ProviderError,
            await new PassboltSecretProvider(cli.Config()).ResolveAsync(PassboltCliFixture.ResourceId, "latest"));

        Assert.StartsWith("Passbolt could not retrieve the password.", error.SafeMessage);
        Assert.DoesNotContain(failure, FailureText(error));
        AssertRedacted(FailureText(error), cli);
    }

    [PassboltUnixTheory]
    [InlineData("""{"secret":{"password":"private-passbolt-fixture"}}""")]
    [InlineData("""{"password":""}""")]
    [InlineData("""{"password":null}""")]
    [InlineData("""{"password":"private-passbolt-fixture","passwo\u0072d":"another"}""")]
    [InlineData("""{"password":"private-passbolt-fixture"} {}""")]
    [InlineData("""{"password":"private-passbolt-fixture""")]
    public async Task RejectsInvalidPasswordOutputWithoutLeakingIt(string json)
    {
        using var cli = new PassboltCliFixture($"printf '%s\\n' '{json}'");

        var error = AssertFailure(SecretFailureKind.ProviderError,
            await new PassboltSecretProvider(cli.Config()).ResolveAsync(PassboltCliFixture.ResourceId, "latest"));

        Assert.Equal("Passbolt CLI returned an unreadable or empty password.", error.SafeMessage);
        AssertRedacted(FailureText(error), cli);
    }

    [Fact]
    public async Task MissingExecutableAndMissingConfigurationHaveFixedDiagnostics()
    {
        using var cli = new PassboltCliFixture();
        var provider = new PassboltSecretProvider(cli.Config());
        var missingExecutable = AssertFailure(SecretFailureKind.Unavailable,
            await provider.ResolveAsync(PassboltCliFixture.ResourceId, "latest"));
        Assert.Equal("PASSBOLT_CLI_MISSING", missingExecutable.Code);
        Assert.Equal("The configured Passbolt CLI executable is missing or inaccessible.", missingExecutable.SafeMessage);
        AssertRedacted(FailureText(missingExecutable), cli);

        File.WriteAllText(cli.ExecutablePath, "An existing file");
        File.Delete(cli.ConfigPath);
        var missingConfig = AssertFailure(SecretFailureKind.InvalidConfiguration,
            await provider.ResolveAsync(PassboltCliFixture.ResourceId, "latest"));
        Assert.Equal("PASSBOLT_CLI_MISSING", missingConfig.Code);
        Assert.Equal("The configured Passbolt CLI configuration file is missing or inaccessible.", missingConfig.SafeMessage);
        AssertRedacted(FailureText(missingConfig), cli);
    }

    [Fact]
    public async Task UnlaunchableExecutableHasAFixedDiagnostic()
    {
        using var cli = new PassboltCliFixture();
        File.WriteAllText(cli.ExecutablePath, "An invalid executable.");

        var error = AssertFailure(SecretFailureKind.Unavailable,
            await new PassboltSecretProvider(cli.Config()).ResolveAsync(PassboltCliFixture.ResourceId, "latest"));

        Assert.Equal("The configured Passbolt CLI could not start.", error.SafeMessage);
        AssertRedacted(FailureText(error), cli);
    }

    [PassboltUnixFact]
    public async Task CallerCancellationTerminatesTheCli()
    {
        using var cli = new PassboltCliFixture("exec sleep 30");
        using var cancellation = new CancellationTokenSource();
        var resolving = new PassboltSecretProvider(cli.Config())
            .ResolveAsync(PassboltCliFixture.ResourceId, "latest", cancellation.Token).AsTask();
        using var process = Process.GetProcessById(await cli.WaitForInvocationAsync());

        cancellation.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolving.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [PassboltUnixFact]
    public async Task TimeoutTerminatesTheCli()
    {
        using var cli = new PassboltCliFixture("exec sleep 30");
        var resolving = new PassboltSecretProvider(cli.Config(("timeoutSeconds", 1)))
            .ResolveAsync(PassboltCliFixture.ResourceId, "latest").AsTask();
        using var process = Process.GetProcessById(await cli.WaitForInvocationAsync());

        var error = AssertFailure(SecretFailureKind.Timeout, await resolving.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal("Passbolt CLI lookup timed out.", error.SafeMessage);
        AssertRedacted(FailureText(error), cli);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [PassboltUnixTheory]
    [InlineData("head -c 1048577 /dev/zero")]
    [InlineData("head -c 65537 /dev/zero >&2")]
    public async Task OutputLimitStopsTheCliWithoutWaitingForItsDeadline(string output)
    {
        using var cli = new PassboltCliFixture($"""
            {output}
            exec sleep 30
            """);

        var error = AssertFailure(SecretFailureKind.ProviderError,
            await new PassboltSecretProvider(cli.Config())
            .ResolveAsync(PassboltCliFixture.ResourceId, "latest").AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal("Passbolt CLI output exceeded its size limit.", error.SafeMessage);
        AssertRedacted(FailureText(error), cli);
    }

    [Theory]
    [InlineData("cliPath", "passbolt")]
    [InlineData("configPath", "./passbolt.toml")]
    [InlineData("timeoutSeconds", 0)]
    [InlineData("timeoutSeconds", "30")]
    [InlineData("timeoutSeconds", double.PositiveInfinity)]
    [InlineData("credentials", PassboltCliFixture.PrivateText)]
    public void RejectsInvalidSettingsWithoutLeakingValues(string setting, object value)
    {
        using var cli = new PassboltCliFixture();

        var error = Assert.Throws<ArgumentException>(() => new PassboltSecretProvider(cli.Config((setting, value))));

        AssertRedacted(error, cli);
    }

    [Theory]
    [InlineData("--private-passbolt-fixture")]
    [InlineData(" 621cc263-8811-4347-b8f6-dda68770ef03")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task RejectsInvalidUuidBeforeLaunchingTheCli(string resource)
    {
        using var cli = new PassboltCliFixture();

        var error = AssertFailure(SecretFailureKind.InvalidConfiguration,
            await new PassboltSecretProvider(cli.Config()).ResolveAsync(resource, "latest"));

        Assert.Equal("A Passbolt secret key must be a resource UUID.", error.SafeMessage);
        AssertRedacted(FailureText(error), cli);
    }

    [Fact]
    public async Task RejectsVersionsBeforeLaunchingTheCli()
    {
        using var cli = new PassboltCliFixture();

        var error = AssertFailure(SecretFailureKind.InvalidConfiguration,
            await new PassboltSecretProvider(cli.Config()).ResolveAsync(PassboltCliFixture.ResourceId, PassboltCliFixture.PrivateText));

        AssertRedacted(FailureText(error), cli);
    }

    private static void AssertRedacted(Exception error, PassboltCliFixture cli)
    {
        Assert.Null(error.InnerException);
        AssertRedacted(error.ToString(), cli);
    }

    private static void AssertRedacted(string diagnostic, PassboltCliFixture cli)
    {
        Assert.DoesNotContain(PassboltCliFixture.PrivateText, diagnostic);
        Assert.DoesNotContain(PassboltCliFixture.ResourceId, diagnostic);
        Assert.DoesNotContain(cli.ExecutablePath, diagnostic);
        Assert.DoesNotContain(cli.ConfigPath, diagnostic);
    }
}
