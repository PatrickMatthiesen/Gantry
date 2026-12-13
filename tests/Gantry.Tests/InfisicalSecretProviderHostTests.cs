using System.Net;
using System.Text;
using System.Text.Json;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine.Testing;
using Gantry.Host;
using Gantry.Secrets.Infisical;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

public sealed partial class InfisicalSecretProviderTests
{
    private const string Destination = "/etc/example/credential";

    [Fact]
    public async Task CheckRecognizesTheOptionalKindWithoutBuildingTheProvider()
    {
        using var fixture = new HostFixture("settings: {}");

        var (exit, report) = await fixture.RunAsync("check", provider: null);

        Assert.True(exit == 0, report);
        Assert.Empty(fixture.Target.Sessions);
    }

    [Fact]
    public async Task SkipSecretsDoesNotCreateTheProviderOrReadInfisical()
    {
        using var fixture = new HostFixture();
        var handler = new FakeHandler((_, _) => throw new InvalidOperationException());
        using var client = CreateClient(handler);
        var created = 0;

        var (exit, report) = await fixture.RunAsync("plan", config =>
        {
            created++;
            return CreateProvider(client, config);
        }, "--skip-secrets");

        Assert.True(exit == 0, report);
        Assert.Contains("Secret resolution was skipped", report);
        Assert.Equal(0, created);
        Assert.Equal(0, handler.RequestCount);
        Assert.Empty(fixture.Target.Files);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ApplyPublishesOnlyWhenBothLookupsSucceedAndRedactsTheReport(int deniedRead)
    {
        const string privateValue = "infisical-private-file-fixture";
        using var fixture = new HostFixture();
        fixture.Target.Files[Destination] = "original"u8.ToArray();
        var stages = 0;
        var publications = 0;
        fixture.Target.AfterFileStaging = (_, _) =>
        {
            stages++;
            return ValueTask.CompletedTask;
        };
        fixture.Target.BeforeFilePublication = (_, _) =>
        {
            publications++;
            return ValueTask.CompletedTask;
        };
        var reads = 0;
        var handler = new FakeHandler((request, _) => Task.FromResult(request.Method == HttpMethod.Post ? Login() :
            ++reads == deniedRead ? Reply(HttpStatusCode.Forbidden, ResponseLiteral + Lookup + ClientSecret + Token) :
            Secret(privateValue)));
        using var client = CreateClient(handler);

        var (exit, report) = await fixture.RunAsync("apply", config => CreateProvider(client, config), "--yes");

        var succeeded = deniedRead == 0;
        Assert.Equal(succeeded ? 0 : 1, exit);
        Assert.Equal(succeeded ? privateValue : "original", Encoding.UTF8.GetString(fixture.Target.Files[Destination]));
        Assert.Equal(succeeded ? 1 : 0, stages);
        Assert.Equal(succeeded ? 1 : 0, publications);
        Assert.Single(fixture.Target.Files);
        Assert.Equal(deniedRead == 1 ? 1 : 2, reads);
        Assert.Equal(reads + 1, handler.RequestCount);
        foreach (var literal in new[] { privateValue, ResponseLiteral, Lookup, ClientId, ClientSecret, Token })
            Assert.DoesNotContain(literal, report);
    }

    [Fact]
    public async Task ApplyReportsLookupTimeoutWithoutLeakingSecretsOrStagingAFile()
    {
        const string privateValue = "infisical-private-file-fixture";
        using var fixture = new HostFixture("settings: {baseUrl: 'https://infisical.example.test', timeoutSeconds: 1}");
        fixture.Target.Files[Destination] = "original"u8.ToArray();
        var stages = 0;
        fixture.Target.AfterFileStaging = (_, _) =>
        {
            stages++;
            return ValueTask.CompletedTask;
        };
        using var body = new WaitingStream();
        var reads = 0;
        var handler = new FakeHandler((request, _) => Task.FromResult(request.Method == HttpMethod.Post ? Login() :
            ++reads == 1 ? Secret(privateValue) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) }));
        using var client = CreateClient(handler);

        var (exit, report) = await fixture.RunAsync("apply", config => CreateProvider(client, config), "--yes");

        Assert.True(exit == 1, report);
        Assert.True(body.ReadStarted.Task.IsCompletedSuccessfully);
        Assert.Equal(3, handler.RequestCount);
        using var summary = JsonDocument.Parse(report.TrimEnd().Split('\n')[^1]);
        var diagnostic = Assert.Single(summary.RootElement.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("SECRET_LOOKUP_TIMEOUT", diagnostic.GetProperty("code").GetString());
        foreach (var literal in new[] { privateValue, Lookup, ClientId, ClientSecret, Token })
            Assert.DoesNotContain(literal, report);
        Assert.Equal(0, stages);
        Assert.Equal("original"u8.ToArray(), fixture.Target.Files[Destination]);
        Assert.Single(fixture.Target.Files);
    }

    [Fact]
    public async Task ApplyDoesNotStageAnEmptyPinnedValueWithoutRedactionMetadata()
    {
        using var fixture = new HostFixture(version: "4");
        fixture.Target.Files[Destination] = "original"u8.ToArray();
        var stages = 0;
        fixture.Target.AfterFileStaging = (_, _) =>
        {
            stages++;
            return ValueTask.CompletedTask;
        };
        const string response = """{"secret":{"secretValue":"","version":4}}""";
        var handler = new FakeHandler((request, _) => Task.FromResult(request.Method == HttpMethod.Post ?
            Login() : Reply(HttpStatusCode.OK, response)));
        using var client = CreateClient(handler);

        var (exit, report) = await fixture.RunAsync("apply", config => CreateProvider(client, config), "--yes");

        Assert.Equal(0, stages);
        Assert.True(exit == 1, report);
        Assert.Equal("original"u8.ToArray(), fixture.Target.Files[Destination]);
        Assert.Single(fixture.Target.Files);
        Assert.Equal(2, handler.RequestCount);
    }

    private sealed class HostFixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("gantry-infisical-");
        private readonly InMemoryTargetTransport _transport = new();
        private readonly string _manifest;

        public InMemoryTarget Target { get; }

        public HostFixture(string settings = "settings: {baseUrl: 'https://infisical.example.test'}", string version = "latest")
        {
            _manifest = Path.Combine(_directory.FullName, "gantry.solution.yaml");
            File.WriteAllText(_manifest, "name: example\nenvironments: [stage.yaml]");
            File.WriteAllText(Path.Combine(_directory.FullName, "stage.yaml"), $$"""
                secretProviders:
                  - id: vault
                    kind: infisical
                    {{settings}}
                inputs:
                  credential: !secret
                    provider: vault
                    key: {{Lookup}}
                    version: '{{version}}'
                targets: [{id: node, address: node.example.test, os: linux}]
                """);
            Target = _transport.AddHost(new TargetHost("node", "node.example.test", TargetOs.Linux));
        }

        public async Task<(int Exit, string Report)> RunAsync(string command,
            Func<SecretProviderConfig, ISecretProvider>? provider, params string[] options)
        {
            using var terminal = new StringWriter();
            using var output = new StringWriter();
            var console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Out = new AnsiConsoleOutput(terminal)
            });
            var builder = GantryHost.CreateBuilder([command, "deploy", "--solution", _manifest, "--env", "stage", "--json", .. options])
                .DisableDefaultSshTransport()
                .AddTargetTransport(_ => _transport)
                .AddPipeline("deploy", inputs => PipelineBuilder.Build("deploy", pipeline =>
                    pipeline.Scope(new AllTargets(), scope =>
                        scope.WriteSecretFile(scope.Platform.Linux(Destination), (SecretRef)inputs["credential"]!,
                            scope.Platform.Linux<FileAccessSpec>(new PosixFileAccess("root", "root", UnixFileMode.UserRead))))));
            if (provider is null)
                builder.AddInfisicalSecretProvider();
            else
                builder.AddSecretProvider("infisical", provider);

            var exit = await builder.RunAsync(console, output);
            return (exit, terminal.ToString() + output);
        }

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
