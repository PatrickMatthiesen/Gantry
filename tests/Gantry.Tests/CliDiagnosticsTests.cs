using System.Security.Cryptography;
using System.Text.Json;
using Gantry.Cli;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Engine.Testing;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

[Collection(nameof(CliV02Tests))]
public sealed class CliDiagnosticsTests
{
    [Fact]
    public async Task InventoryGraphShowsMergedProjectTargetsAndGroupsWithoutExecutingHost()
    {
        using var solution = new DiagnosticSolution();
        var result = await solution.RunAsync("inventory", ["--graph", "--target", "wEb*"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("", result.Terminal);
        using var json = JsonDocument.Parse(result.Output);
        var report = json.RootElement;
        Assert.Equal("static", report.GetProperty("mode").GetString());
        var views = report.GetProperty("result").GetProperty("inventories").EnumerateArray().ToArray();
        Assert.Equal(2, views.Length);
        Assert.Equal("shared.invalid", views[0].GetProperty("targets")[0].GetProperty("address").GetString());
        Assert.Equal("site", views[1].GetProperty("project").GetString());
        var target = Assert.Single(views[1].GetProperty("targets").EnumerateArray());
        Assert.Equal("site.invalid", target.GetProperty("address").GetString());
        Assert.Equal(2222, target.GetProperty("port").GetInt32());
        Assert.Equal("pamProxy", target.GetProperty("proxy").GetProperty("kind").GetString());
        Assert.Equal(new[] { "public", "web" }, views[1].GetProperty("groups").EnumerateArray()
            .Select(group => group.GetProperty("name").GetString()));
        Assert.Contains("STATIC_SCOPE", result.Output);
        solution.AssertSafe(result);
    }

    [Fact]
    public async Task InventoryGraphRendersGroupsAndRoutesInText()
    {
        using var solution = new DiagnosticSolution();
        var result = await solution.RunAsync("inventory", ["--graph", "--project", "site"], json: false);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Project overlay site", result.Terminal);
        Assert.Contains("Group public: web", result.Terminal);
        Assert.Contains("via gateway [pamProxy, gateway.invalid port 22]", result.Terminal);
        Assert.Equal("", result.Output);
        solution.AssertSafe(result);
    }

    [Theory]
    [InlineData("inventory")]
    [InlineData("doctor")]
    public async Task TargetInfersEnvironmentWithinSelectedProject(string command)
    {
        using var solution = CreateProjectSelectionSolution();
        solution.WriteIdentity();

        var result = await solution.RunAsync(command, ["--project", "only-left", "--target", "shared-marker"], env: false);

        Assert.Equal(0, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        Assert.Equal("dev", json.RootElement.GetProperty("environment").GetString());
        solution.AssertSafe(result);
    }

    [Theory]
    [InlineData("inventory", true)]
    [InlineData("doctor", false)]
    public async Task AmbiguousTargetListsOnlyEnvironmentsMatchingSelectedProject(string command, bool json)
    {
        using var solution = CreateProjectSelectionSolution();
        solution.Write("environments/stage.yaml", "targets: []");
        solution.Write("projects/only-left/envs/stage.yaml", "targets: [{id: shared-marker, address: stage.invalid, os: linux}]");

        var result = await solution.RunAsync(command, ["--project", "only-left", "--target", "shared-marker"], json: json, env: false);

        Assert.Equal(1, result.ExitCode);
        var report = json ? result.Output : string.Join(' ',
            result.Terminal.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("TARGET_AMBIGUOUS", report);
        Assert.Contains("matches multiple environments: dev, stage. Pass --env", report);
        Assert.DoesNotContain("shared-marker", report);
    }

    [Theory]
    [InlineData("only-left", "right.invalid")]
    [InlineData("site", "shared.invalid")]
    public async Task ProjectTargetInferenceIgnoresOtherViews(string project, string target)
    {
        using var solution = CreateProjectSelectionSolution();

        var result = await solution.RunAsync("inventory", ["--project", project, "--target", target], env: false);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("TARGET_NO_MATCH", result.Output);
        Assert.Contains("the selected project", result.Output);
        Assert.DoesNotContain(target, result.Output);
    }

    [Theory]
    [InlineData(null, 1, "prod", "TARGET_NO_MATCH")]
    [InlineData("dev", 0, "dev", "STATIC_SCOPE")]
    public async Task NamedEnvironmentTakesPrecedenceOverProjectTargetInference(string? environment, int exitCode,
        string expectedEnvironment, string expectedCheck)
    {
        using var solution = CreateProjectSelectionSolution();
        solution.Write("projects/only-left/envs/prod.yaml", "targets: []");
        string[] envOption = environment is null ? [] : ["--env", environment];

        var result = await solution.RunAsync("inventory", ["--project", "only-left", "--target", "shared-marker", .. envOption],
            env: false, environmentVariable: "prod");

        Assert.Equal(exitCode, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        Assert.Equal(expectedEnvironment, json.RootElement.GetProperty("environment").GetString());
        Assert.Contains(expectedCheck, result.Output);
    }

    [Fact]
    public async Task DoctorChecksSdkInHostDirectoryAndLocalSshWithoutOpeningSessions()
    {
        using var solution = new DiagnosticSolution();
        solution.WriteIdentity();
        solution.Write("host/global.json", """{"sdk":{"version":"999.0.100","rollForward":"disable"}}""");

        var result = await solution.RunAsync("doctor", ["--project", "site"]);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("HOST_FOUND", result.Output);
        Assert.Contains("SDK_UNAVAILABLE", result.Output);
        Assert.Contains("SSH_LOCAL_OK", result.Output);
        Assert.DoesNotContain("999.0.100", result.Output);
        solution.AssertSafe(result);

        File.Delete(Path.Combine(solution.Root, "host/global.json"));
        var healthy = await solution.RunAsync("doctor", ["--project", "site"]);

        Assert.Equal(0, healthy.ExitCode);
        Assert.Contains("SDK_OK", healthy.Output);
        solution.AssertSafe(healthy);
    }

    [Fact]
    public async Task DoctorReportsMissingProxyIdentityAndInvalidPinWithoutPrintingEither()
    {
        using var solution = new DiagnosticSolution(proxyPin: "private-invalid-pin-value");
        var result = await solution.RunAsync("doctor", ["--project", "site"]);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("SSH_IDENTITY_UNREADABLE", result.Output);
        Assert.Contains("SSH_HOST_KEY_INVALID", result.Output);
        Assert.DoesNotContain("private-invalid-pin-value", result.Output);
        solution.AssertSafe(result);
    }

    [Theory]
    [InlineData(null, "web")]
    [InlineData("test", null)]
    public async Task PingRequiresExplicitEnvironmentAndTarget(string? environment, string? target)
    {
        using var solution = new DiagnosticSolution();
        var args = new List<string> { "--default-ssh" };
        if (environment is not null)
            args.AddRange(["--env", environment]);
        if (target is not null)
            args.AddRange(["--target", target]);

        var result = await solution.RunAsync("ping", [.. args], env: false, environmentVariable: "test");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("PING_SELECTION_REQUIRED", result.Output);
        solution.AssertSafe(result);
    }

    [Fact]
    public async Task PingRequiresDefaultSshOptInAndDisambiguatedTargetBeforeOpeningSessions()
    {
        using var solution = new DiagnosticSolution();
        var transport = new RecordingTransport();

        var implicitTransport = await solution.RunAsync("ping", ["--target", "web"], transport: transport);
        Assert.Equal(1, implicitTransport.ExitCode);
        Assert.Contains("PING_TRANSPORT_REQUIRED", implicitTransport.Output);

        var ambiguousTarget = await solution.RunAsync("ping", ["--target", "web", "--default-ssh"], transport: transport);
        Assert.Equal(1, ambiguousTarget.ExitCode);
        Assert.Contains("PING_TARGET_AMBIGUOUS", ambiguousTarget.Output);

        Assert.Empty(transport.Opened);
        solution.AssertSafe(ambiguousTarget);
    }

    [Fact]
    public async Task PingOpensAndDisposesOnlyTheExplicitMergedTarget()
    {
        using var solution = new DiagnosticSolution();
        solution.WriteIdentity();
        var transport = new RecordingTransport();
        var result = await solution.RunAsync("ping", ["--target", "web", "--project", "site", "--default-ssh"],
            transport: transport);

        Assert.Equal(0, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        Assert.Equal("default-ssh", json.RootElement.GetProperty("mode").GetString());
        Assert.Contains("SSH_SESSION_OK", result.Output);
        var target = Assert.Single(transport.Opened);
        Assert.Equal("site.invalid", target.Address);
        Assert.Equal("gateway", target.ResolvedProxy?.Id);
        Assert.True(Assert.Single(transport.Host!.Sessions).IsDisposed);
        solution.AssertSafe(result);
    }

    [Fact]
    public async Task PingRefusesAnUnknownProxyInsteadOfConnectingDirectly()
    {
        using var solution = new DiagnosticSolution();
        solution.Write("projects/site/envs/dev.yaml", "targets: [{id: web, proxy: absent-gateway}]");
        var transport = new RecordingTransport();

        var result = await solution.RunAsync("ping", ["--target", "web", "--project", "site", "--default-ssh"],
            transport: transport);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("SSH_PROXY_UNKNOWN", result.Output);
        Assert.Empty(transport.Opened);
        solution.AssertSafe(result);
    }

    [Fact]
    public async Task PingDoesNotExposeRawTransportErrors()
    {
        using var solution = new DiagnosticSolution();
        solution.WriteIdentity();
        var transport = new RecordingTransport(new IOException("server-supplied-secret"));
        var result = await solution.RunAsync("ping", ["--target", "web", "--project", "site", "--default-ssh"],
            transport: transport);

        Assert.Equal(1, result.ExitCode);
        Assert.Single(transport.Opened);
        Assert.Contains("SSH_SESSION_FAILED", result.Output);
        Assert.DoesNotContain("server-supplied-secret", result.Output);
        solution.AssertSafe(result);
    }

    [Fact]
    public async Task MalformedManifestAndArgumentsReturnSafeJson()
    {
        using var solution = new DiagnosticSolution();
        solution.Write("projects/site/envs/dev.yaml", "private-unknown-key: unexpected");
        var badYaml = await solution.RunAsync("inventory", []);
        Assert.Equal(1, badYaml.ExitCode);
        Assert.Contains("YAML_INVALID", badYaml.Output);
        Assert.DoesNotContain("private-unknown-key", badYaml.Output);
        Assert.Equal("", badYaml.Terminal);

        var badArgs = await solution.RunAsync("doctor", ["--unknown"]);
        Assert.Equal(1, badArgs.ExitCode);
        Assert.Contains("CLI_ARGUMENTS_INVALID", badArgs.Output);
        Assert.Equal("", badArgs.Terminal);
    }

    private static DiagnosticSolution CreateProjectSelectionSolution()
    {
        var solution = new DiagnosticSolution(environment: "dev", defaultEnvironment: "prod");
        solution.Write("environments/prod.yaml", "targets: []");
        solution.Write("projects/only-left/envs/dev.yaml", "targets: [{id: shared-marker, address: left.invalid, os: linux}]");
        solution.Write("projects/only-right/envs/prod.yaml", "targets: [{id: shared-marker, address: right.invalid, os: linux}]");
        return solution;
    }

    private sealed class DiagnosticSolution : IDisposable
    {
        private const string IdentityName = "private-identity-file";
        private const string Pin = "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        private readonly string _environment;

        public DiagnosticSolution(string proxyPin = Pin, string environment = "test", string? defaultEnvironment = null)
        {
            _environment = environment;
            Root = Directory.CreateTempSubdirectory("gantry-diagnostics-").FullName;
            Write("gantry.solution.yaml", $$"""
                name: diagnostics
                host: host/gantry.cs
                defaultEnvironment: {{defaultEnvironment ?? environment}}
                defaults:
                  sensitiveInput: private-input-value
                sshProxies:
                  gateway:
                    kind: pamProxy
                    preset: beyondTrust
                    host: gateway.invalid
                    hostKeySha256: {{proxyPin}}
                    identityKey: '{{Path.Combine(Root, IdentityName).Replace("'", "''", StringComparison.Ordinal)}}'
                """);
            Write("host/gantry.cs", "#error This solution host must never be built.");
            Write("environments/dev.yaml", $$"""
                name: {{environment}}
                defaultProxy: gateway
                secretProviders:
                  - id: fixture
                    kind: env
                    settings:
                      password: private-provider-value
                targets:
                  - id: web
                    address: shared.invalid
                    os: linux
                    groups: [web]
                    variables: { sensitive: private-variable-value }
                  - id: db
                    address: db.invalid
                    os: linux
                """);
            Write("projects/site/envs/dev.yaml", """
                targets:
                  - id: web
                    address: site.invalid
                    port: 2222
                    groups: [public]
                """);
        }

        public string Root { get; }

        public void Write(string file, string content)
        {
            var path = Path.Combine(Root, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public void WriteIdentity()
        {
            using var rsa = RSA.Create(2048);
            Write(IdentityName, rsa.ExportRSAPrivateKeyPem());
        }

        public async Task<CommandResult> RunAsync(string command, string[] options, bool json = true, bool env = true,
            ITargetTransport? transport = null, string? environmentVariable = null)
        {
            using var terminal = new StringWriter();
            using var output = new StringWriter();
            var console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Out = new AnsiConsoleOutput(terminal),
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors
            });
            List<string> args = [command, .. options, "--solution", Root];
            if (json)
                args.Add("--json");
            if (env)
                args.AddRange(["--env", _environment]);

            var previous = Environment.GetEnvironmentVariable("GANTRY_ENV");
            try
            {
                Environment.SetEnvironmentVariable("GANTRY_ENV", environmentVariable);
                var exitCode = transport is not null
                    ? await Program.RunWithConfigurationAsync([.. args],
                        config => DiagnosticsCommands.Configure(config, [.. args], console, output, transport),
                        console: console, jsonOutput: output)
                    : await ProjectLauncher.RunAsync([.. args], console: console, jsonOutput: output);
                return new(exitCode, terminal.ToString(), output.ToString());
            }
            finally
            {
                Environment.SetEnvironmentVariable("GANTRY_ENV", previous);
            }
        }

        public void AssertSafe(CommandResult result)
        {
            Assert.False(Directory.Exists(Path.Combine(Root, "host", "obj")));
            foreach (var secret in new[] { "private-input-value", "private-provider-value", "private-variable-value", Pin, IdentityName })
            {
                Assert.DoesNotContain(secret, result.Output);
                Assert.DoesNotContain(secret, result.Terminal);
            }
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private sealed record CommandResult(int ExitCode, string Terminal, string Output);

    private sealed class RecordingTransport(Exception? error = null) : ITargetTransport
    {
        public List<TargetHost> Opened { get; } = [];
        public InMemoryTarget? Host { get; private set; }

        public ValueTask<ITargetSession> OpenSessionAsync(TargetHost target, CancellationToken cancellationToken = default)
        {
            Opened.Add(target);
            if (error is not null)
                return ValueTask.FromException<ITargetSession>(error);
            var transport = new InMemoryTargetTransport();
            Host = transport.AddHost(target);
            return transport.OpenSessionAsync(target, cancellationToken);
        }
    }
}
