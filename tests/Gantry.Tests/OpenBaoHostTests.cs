using System.Net;
using System.Text;
using System.Text.Json;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Testing;
using Gantry.Host;
using Gantry.Secrets.OpenBao;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

public sealed partial class OpenBaoSecretProviderTests
{
    [Theory]
    [InlineData("check")]
    [InlineData("plan", "--skip-secrets")]
    public async Task OfflineCommandsRecognizeTheRegisteredKindWithoutConstructingTheProvider(params string[] args)
    {
        using var fixture = new HostFixture("settings: {}");

        var result = await fixture.RunAsync(args, builder => builder.AddOpenBaoSecretProvider());

        Assert.True(result.ExitCode == 0, result.Output);
        if (args[0] == "plan")
            Assert.Contains("Secret resolution was skipped.", result.Output);
        else
            Assert.Empty(fixture.Target.Sessions);
        Assert.Equal(0, fixture.Stages);
    }

    [Theory]
    [InlineData("check")]
    [InlineData("plan", "--skip-secrets")]
    public async Task OfflineCommandsMakeNoHttpRequests(params string[] args)
    {
        using var token = new TokenEnvironment();
        using var fixture = new HostFixture(token);
        using var handler = new StubHandler(Body);

        var result = await fixture.RunAsync(args, builder =>
            builder.AddSecretProvider("openbao", config => new OpenBaoSecretProvider(config, handler)));

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(0, handler.Requests);
        Assert.Equal(0, fixture.Stages);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.Forbidden, "SECRET_ACCESS_DENIED")]
    [InlineData(true, HttpStatusCode.Forbidden, "SECRET_ACCESS_DENIED")]
    [InlineData(false, HttpStatusCode.NotFound, "SECRET_NOT_FOUND")]
    public async Task FailedLookupPreventsFileStagingAndKeepsDiagnosticsRedacted(bool afterPreflight, HttpStatusCode status,
        string code)
    {
        using var token = new TokenEnvironment();
        using var fixture = new HostFixture(token);
        var firstRequest = true;
        using var handler = new StubHandler((_, _) =>
        {
            var response = firstRequest && afterPreflight ? Response(Body) : Response(Secret, status);
            firstRequest = false;
            return Task.FromResult(response);
        });

        var result = await fixture.RunAsync(["apply", "--yes", "--env", "dev"], builder =>
            builder.AddSecretProvider("openbao", config => new OpenBaoSecretProvider(config, handler)));

        Assert.True(result.ExitCode == 1, result.Output);
        Assert.Equal(afterPreflight ? 2 : 1, handler.Requests);
        Assert.Equal(0, fixture.Stages);
        Assert.Equal("old content"u8.ToArray(), fixture.Target.Files[HostFixture.Destination]);
        AssertDiagnosticCode(result.Output, code);
        AssertRedacted(result.Output);
        AssertRedacted(Assert.Single(fixture.History));
    }

    [Fact]
    public async Task LookupTimeoutHasARedactedDiagnostic()
    {
        using var token = new TokenEnvironment();
        using var fixture = new HostFixture(token, timeoutSeconds: 1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage
        {
            Content = new StreamContent(new ReadGate(entered))
        }));

        var result = await fixture.RunAsync(["plan"], builder =>
            builder.AddSecretProvider("openbao", config => new OpenBaoSecretProvider(config, handler)));

        Assert.True(result.ExitCode == 1, result.Output);
        Assert.True(entered.Task.IsCompletedSuccessfully);
        AssertDiagnosticCode(result.Output, "SECRET_LOOKUP_TIMEOUT");
        AssertRedacted(result.Output);
        AssertRedacted(Assert.Single(fixture.History));
    }

    [Fact]
    public async Task UnexpectedProviderExceptionHasAGenericRedactedDiagnostic()
    {
        using var fixture = new HostFixture("settings: {}");

        var result = await fixture.RunAsync(["plan"], builder =>
            builder.AddSecretProvider("openbao", config => new FailingProvider(config.Id)));

        Assert.True(result.ExitCode == 1, result.Output);
        AssertDiagnosticCode(result.Output, "STEP_FAILED");
        AssertRedacted(result.Output);
        AssertRedacted(Assert.Single(fixture.History));
    }

    [Fact]
    public async Task PlanAndApplyUseTheYamlReferenceWithoutExposingTheValue()
    {
        using var token = new TokenEnvironment();
        using var fixture = new HostFixture(token);
        using var handler = new StubHandler((request, _) =>
        {
            Assert.Equal("/proxy/v1/" + Mount + "/data/apps/private-path-fixture", request.RequestUri?.AbsolutePath);
            Assert.Equal("?version=17", request.RequestUri?.Query);
            return Task.FromResult(Response(Body));
        });
        void Register(GantryHostBuilder builder) =>
            builder.AddSecretProvider("openbao", config => new OpenBaoSecretProvider(config, handler));

        var plan = await fixture.RunAsync(["plan"], Register);

        Assert.True(plan.ExitCode == 0, plan.Output);
        Assert.Equal(1, handler.Requests);
        Assert.Equal(0, fixture.Stages);
        Assert.Equal("old content"u8.ToArray(), fixture.Target.Files[HostFixture.Destination]);
        AssertRedacted(plan.Output);

        var apply = await fixture.RunAsync(["apply", "--yes", "--env", "dev"], Register);

        Assert.True(apply.ExitCode == 0, apply.Output);
        Assert.Equal(3, handler.Requests); // The standalone plan, apply preflight, and apply each read the secret.
        Assert.Equal(1, fixture.Stages);
        Assert.Equal(Encoding.UTF8.GetBytes(Secret), fixture.Target.Files[HostFixture.Destination]);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, fixture.Target.Modes[HostFixture.Destination]);
        AssertRedacted(apply.Output);
        Assert.Equal(2, fixture.History.Count);
        Assert.All(fixture.History, AssertRedacted);
    }

    private static void AssertDiagnosticCode(string output, string code)
    {
        using var summary = JsonDocument.Parse(output.TrimEnd().Split('\n')[^1]);
        var diagnostic = Assert.Single(summary.RootElement.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal(code, diagnostic.GetProperty("code").GetString());
    }

    private sealed class FailingProvider(string id) : ISecretProvider
    {
        public string Id { get; } = id;

        public ValueTask<SecretResolveResult> ResolveAsync(string key, string version, CancellationToken cancellationToken) =>
            throw new PipelineFailureException("PROVIDER_THROW", Secret);
    }

    private sealed class HostFixture : IDisposable
    {
        public const string Destination = "/etc/app/password";
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("gantry-openbao-");
        private readonly InMemoryTargetTransport _transport = new();
        private readonly string _manifest;

        public HostFixture(TokenEnvironment token, int timeoutSeconds = 30)
            : this($"settings: {{baseUrl: '{BaseUrl}', mount: '{Mount}', tokenEnv: '{token.Name}', timeoutSeconds: {timeoutSeconds}}}") { }

        public HostFixture(string settings)
        {
            _manifest = Path.Combine(_directory.FullName, "gantry.solution.yaml");
            File.WriteAllText(_manifest, "name: example\nenvironments: [dev.yaml]");
            File.WriteAllText(Path.Combine(_directory.FullName, "dev.yaml"), $$"""
                secretProviders:
                  - id: ops
                    kind: openbao
                    {{settings}}
                inputs:
                  password:
                    provider: ops
                    key: '{{Key}}'
                    version: '17'
                targets:
                  - {id: first, address: first.example.test, os: linux}
                """);
            Target = _transport.AddHost(new TargetHost("first", "first.example.test", TargetOs.Linux));
            Target.Directories["/etc/app"] = 0;
            Target.Files[Destination] = "old content"u8.ToArray();
            Target.AfterFileStaging = (_, _) =>
            {
                Stages++;
                return ValueTask.CompletedTask;
            };
        }

        public InMemoryTarget Target { get; }
        public int Stages { get; private set; }
        public List<string> History { get; } = [];

        public async Task<(int ExitCode, string Output)> RunAsync(string[] args, Action<GantryHostBuilder> register)
        {
            using var terminal = new StringWriter();
            using var output = new StringWriter();
            var console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = InteractionSupport.No,
                Out = new AnsiConsoleOutput(terminal)
            });
            var builder = GantryHost.CreateBuilder([args[0], "deploy", .. args[1..], "--solution", _manifest, "--json"])
                .DisableDefaultSshTransport()
                .AddTargetTransport(_ => _transport)
                .AddPipeline("deploy", inputs =>
                {
                    var secret = Assert.IsType<SecretRef>(inputs["password"]);
                    return PipelineBuilder.Build("deploy", pipeline =>
                        pipeline.Scope(new HostSelector("first"), scope => scope.WriteSecretFile(
                            scope.Platform.Linux(Destination), secret,
                            scope.Platform.Linux(new PosixFileAccess(null, null, UnixFileMode.UserRead | UnixFileMode.UserWrite)))));
                })
                .AddHistory(record =>
                {
                    History.Add(JsonSerializer.Serialize(record));
                    return Task.CompletedTask;
                });
            register(builder);
            var exitCode = await builder.RunAsync(console, output);
            return (exitCode, output.ToString() + terminal);
        }

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
