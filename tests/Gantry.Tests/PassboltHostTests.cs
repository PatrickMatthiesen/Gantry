using System.Text;
using System.Text.Json;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Testing;
using Gantry.Host;
using Gantry.Secrets.Passbolt;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

[Collection(nameof(PassboltCliFixture))]
public sealed class PassboltHostTests
{
    private const string Destination = "/etc/credential";

    [PassboltUnixFact]
    public async Task CheckAndSkipSecretsPlanNeverRunTheCli()
    {
        using var cli = new PassboltCliFixture("exit 1");
        var (transport, target) = CreateTarget();

        var check = await RunAsync(cli, transport, "check");
        var plan = await RunAsync(cli, transport, "plan", "--skip-secrets");

        Assert.True(check.ExitCode == 0, check.Output);
        Assert.True(plan.ExitCode == 0, plan.Output);
        Assert.Contains("Secret resolution was skipped.", plan.Output);
        Assert.False(File.Exists(cli.InvocationPath));
        Assert.Empty(target.Files);
    }

    [PassboltUnixFact]
    public async Task FailedLookupNeverStagesOrReplacesTheTargetFile()
    {
        using var cli = new PassboltCliFixture($"""
            printf '%s\n' '{PassboltCliFixture.PrivateText}' >&2
            exit 1
            """);
        var (transport, target) = CreateTarget();
        target.Files[Destination] = "existing"u8.ToArray();
        var staged = false;
        target.AfterFileStaging = (_, _) =>
        {
            staged = true;
            return ValueTask.CompletedTask;
        };

        var apply = await RunAsync(cli, transport, "apply", "--yes");

        Assert.Equal(1, apply.ExitCode);
        Assert.True(File.Exists(cli.InvocationPath));
        Assert.False(staged);
        Assert.Equal("existing"u8.ToArray(), Assert.Single(target.Files).Value);
        AssertDiagnosticCode(apply.Output, "SECRET_PROVIDER_ERROR");
        Assert.Contains("Check the resource UUID, access, and controller key configuration.", apply.Output);
        AssertReportRedacted(apply.Output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingCliFileHasARedactedDiagnostic(bool executableExists)
    {
        using var cli = new PassboltCliFixture();
        if (executableExists)
        {
            File.WriteAllText(cli.ExecutablePath, "An existing file");
            File.Delete(cli.ConfigPath);
        }
        var (transport, target) = CreateTarget();

        var plan = await RunAsync(cli, transport, "plan");

        Assert.Equal(1, plan.ExitCode);
        AssertDiagnosticCode(plan.Output, "PASSBOLT_CLI_MISSING");
        AssertReportRedacted(plan.Output);
        Assert.DoesNotContain(cli.ExecutablePath, plan.Output);
        Assert.DoesNotContain(cli.ConfigPath, plan.Output);
        Assert.Empty(target.Files);
    }

    [PassboltUnixFact]
    public async Task AppliesAndRedactsThePasswordFromTheConfiguredProvider()
    {
        using var cli = new PassboltCliFixture($$"""
            printf '%s\n' '{"password":"{{PassboltCliFixture.PrivateText}}"}'
            """);
        var (transport, target) = CreateTarget();

        var apply = await RunAsync(cli, transport, "apply", "--yes");

        Assert.True(apply.ExitCode == 0, apply.Output);
        Assert.True(File.Exists(cli.InvocationPath));
        Assert.Equal(Encoding.UTF8.GetBytes(PassboltCliFixture.PrivateText), target.Files[Destination]);
        Assert.Equal(UnixFileMode.UserRead, target.Modes[Destination]);
        AssertReportRedacted(apply.Output);
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(PassboltCliFixture cli,
        InMemoryTargetTransport transport, string command, params string[] options)
    {
        var manifest = Path.Combine(cli.Root, "gantry.solution.yaml");
        File.WriteAllText(manifest, "name: fixture\nenvironments: [fixture.yaml]\n");
        File.WriteAllText(Path.Combine(cli.Root, "fixture.yaml"), $$"""
            targets: [{id: node, address: node.example.test, os: linux}]
            secretProviders:
              - id: {{PassboltCliFixture.ProviderId}}
                kind: passbolt
                settings:
                  cliPath: '{{cli.ExecutablePath}}'
                  configPath: '{{cli.ConfigPath}}'
            inputs:
              credential:
                provider: {{PassboltCliFixture.ProviderId}}
                key: {{PassboltCliFixture.ResourceId}}
                version: latest
            """);
        using var terminal = new StringWriter();
        using var output = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
            Out = new AnsiConsoleOutput(terminal),
            Interactive = InteractionSupport.No
        });
        var exit = await GantryHost.CreateBuilder([command, "deploy", "--solution", manifest, "--env", "fixture", "--json", .. options])
            .AddPassboltSecretProvider()
            .DisableDefaultSshTransport()
            .AddTargetTransport(_ => transport)
            .AddPipeline("deploy", inputs => PipelineBuilder.Build("deploy", graph =>
                graph.Scope(new AllTargets(), scope =>
                    scope.WriteSecretFile(scope.Platform.Linux(Destination), (SecretRef)inputs["credential"]!,
                        scope.Platform.Linux<FileAccessSpec>(new PosixFileAccess("root", "root", UnixFileMode.UserRead))))))
            .RunAsync(console, output);
        return (exit, output.ToString());
    }

    private static (InMemoryTargetTransport Transport, InMemoryTarget Target) CreateTarget()
    {
        var transport = new InMemoryTargetTransport();
        return (transport, transport.AddHost(new TargetHost("node", "node.example.test", TargetOs.Linux)));
    }

    private static void AssertReportRedacted(string output)
    {
        Assert.DoesNotContain(PassboltCliFixture.PrivateText, output);
        Assert.DoesNotContain(PassboltCliFixture.ResourceId, output);
    }

    private static void AssertDiagnosticCode(string output, string code)
    {
        using var summary = JsonDocument.Parse(output.TrimEnd().Split('\n')[^1]);
        var diagnostic = Assert.Single(summary.RootElement.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal(code, diagnostic.GetProperty("code").GetString());
    }
}
