using System.Security.Cryptography;
using System.Text.Json;
using Gantry.Cli;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine.Testing;
using Gantry.Host;
using Gantry.Modules.Packages;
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

    [Fact]
    public async Task InventoryShowsRequiredProtocolsForEachViewWithoutExecutingHost()
    {
        using var solution = new DiagnosticSolution();
        solution.Write("projects/site/envs/dev.yaml", "targets: [{id: web, requiredProtocols: [ssh, winrm]}]");

        var json = await solution.RunAsync("inventory", ["--target", "web"]);
        Assert.Equal(0, json.ExitCode);
        using var report = JsonDocument.Parse(json.Output);
        var views = report.RootElement.GetProperty("result").GetProperty("inventories");
        Assert.Empty(views[0].GetProperty("targets")[0].GetProperty("requiredProtocols").EnumerateArray());
        Assert.Equal(new[] { "ssh", "winrm" }, views[1].GetProperty("targets")[0].GetProperty("requiredProtocols")
            .EnumerateArray().Select(protocol => protocol.GetString()));
        solution.AssertSafe(json);

        var text = await solution.RunAsync("inventory", ["--project", "site", "--target", "web"], json: false);
        Assert.Equal(0, text.ExitCode);
        Assert.Contains("Required protocols: ssh, winrm", text.Terminal);
        solution.AssertSafe(text);
    }

    [Fact]
    public async Task InventoryShowsTheConfiguredPackageManagerInJsonAndText()
    {
        using var solution = new DiagnosticSolution();
        solution.Write("projects/site/envs/dev.yaml", "targets: [{id: web, packageManager: dnf}]");

        var json = await solution.RunAsync("inventory", ["--target", "web"]);
        Assert.Equal(0, json.ExitCode);
        using var report = JsonDocument.Parse(json.Output);
        var views = report.RootElement.GetProperty("result").GetProperty("inventories");
        Assert.False(views[0].GetProperty("targets")[0].TryGetProperty("packageManager", out _));
        Assert.Equal("dnf", views[1].GetProperty("targets")[0].GetProperty("packageManager").GetString());
        solution.AssertSafe(json);

        var text = await solution.RunAsync("inventory", ["--project", "site", "--target", "web"], json: false);
        Assert.Equal(0, text.ExitCode);
        Assert.Contains("Package manager: dnf", text.Terminal);
        solution.AssertSafe(text);
    }

    [Fact]
    public async Task CheckAndShowUseThePackageManagerInheritedFromTheProject()
    {
        using var solution = new DiagnosticSolution();
        const string projectFile = "projects/site/config.yaml";
        solution.Write(projectFile, """
            targets:
              - id: web
                packageManager: dnf
            """);

        var check = await solution.RunAsync("check", ["inspect", "--explain", "--redact"], configureHost: Configure);
        Assert.Equal(0, check.ExitCode);
        using var explained = JsonDocument.Parse(check.Output);
        var policy = Assert.Single(explained.RootElement.GetProperty("provenance").EnumerateArray(),
            entry => entry.GetProperty("key").GetString() == "packageManager");
        Assert.Equal("targetPolicy:web", policy.GetProperty("scope").GetString());
        Assert.Equal("dnf", policy.GetProperty("displayValue").GetString());
        var origin = policy.GetProperty("origin");
        Assert.Equal("project", origin.GetProperty("layer").GetString());
        Assert.Equal(Path.GetFullPath(Path.Combine(solution.Root, projectFile)), origin.GetProperty("filePath").GetString());
        Assert.Equal(3, origin.GetProperty("line").GetInt32());
        solution.AssertSafe(check);

        var show = await solution.RunAsync("show", ["inspect", "--redact"], configureHost: Configure);
        Assert.Equal(0, show.ExitCode);
        using var inspection = JsonDocument.Parse(show.Output);
        var targets = inspection.RootElement.GetProperty("targets").EnumerateArray().ToArray();
        var web = Assert.Single(targets, target => target.GetProperty("id").GetString() == "web");
        var db = Assert.Single(targets, target => target.GetProperty("id").GetString() == "db");
        Assert.Equal("dnf", web.GetProperty("packageManager").GetString());
        Assert.Equal("site.invalid", web.GetProperty("address").GetString());
        Assert.False(db.TryGetProperty("packageManager", out _));
        solution.AssertSafe(show);

        var text = await solution.RunAsync("show", ["inspect", "--redact", "--target", "web"], json: false,
            configureHost: Configure);
        Assert.Equal(0, text.ExitCode);
        Assert.Contains("dnf", text.Terminal);
        solution.AssertSafe(text);

        var withoutPolicy = await solution.RunAsync("show", ["inspect", "--redact", "--target", "db"], json: false,
            configureHost: Configure);
        Assert.Equal(0, withoutPolicy.ExitCode);
        Assert.DoesNotContain("Package manager", withoutPolicy.Terminal);
        Assert.DoesNotContain("dnf", withoutPolicy.Terminal);

        static void Configure(GantryHostBuilder builder) => builder.AddPipeline("inspect",
            () => PipelineBuilder.Build("inspect", pipeline => pipeline.Scope(new AllTargets(),
                scope => scope.ExecWrite(new ShellCommand("true")))), project: "site");
    }

    [Fact]
    public async Task OfflineCheckSelectsWinGetOnAWindowsInventoryTarget()
    {
        using var solution = new DiagnosticSolution();
        solution.Write("projects/site/config.yaml",
            "targets: [{id: windows, address: windows.invalid, os: windows, packageManager: winget}]");

        var result = await solution.RunAsync("check", ["packages", "--target", "windows", "--explain", "--redact"], configureHost: Configure);
        Assert.Equal(0, result.ExitCode);
        using var report = JsonDocument.Parse(result.Output);
        var policy = Assert.Single(report.RootElement.GetProperty("provenance").EnumerateArray(),
            entry => entry.GetProperty("key").GetString() == "packageManager");
        Assert.Equal("winget", policy.GetProperty("displayValue").GetString());
        solution.AssertSafe(result);

        static void Configure(GantryHostBuilder builder) => builder.AddPipeline("packages",
            () => PipelineBuilder.Build("packages", pipeline => pipeline.EnsurePackage(new PackageSpec(WinGet: "Git.Git"))),
            project: "site");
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
        var args = new List<string>();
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
    public async Task PingRequiresDisambiguatedTargetBeforeOpeningSessions()
    {
        using var solution = new DiagnosticSolution();
        var transport = new RecordingTransport();

        var ambiguousTarget = await solution.RunAsync("ping", ["--target", "web"],
            configureHost: builder => builder.AddTargetTransport(_ => transport));
        Assert.Equal(1, ambiguousTarget.ExitCode);
        Assert.Contains("PING_TARGET_AMBIGUOUS", ambiguousTarget.Output);

        Assert.Empty(transport.Opened);
        solution.AssertSafe(ambiguousTarget);
    }

    [Fact]
    public async Task PingOpensAndDisposesOnlyTheExplicitMergedTarget()
    {
        using var solution = new DiagnosticSolution();
        var transport = new RecordingTransport();
        var result = await solution.RunAsync("ping", ["--target", "web", "--project", "site"],
            configureHost: builder => builder.AddTargetTransport(_ => transport));

        Assert.Equal(0, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        Assert.Equal("transport", json.RootElement.GetProperty("mode").GetString());
        Assert.Contains("PING_SESSION_OK", result.Output);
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
        var result = await solution.RunAsync("ping", ["--target", "web", "--project", "site"],
            configureHost: _ => { });

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("SSH_PROXY_UNKNOWN", result.Output);
        solution.AssertSafe(result);
    }

    [Fact]
    public async Task PingDoesNotExposeRawTransportErrors()
    {
        using var solution = new DiagnosticSolution();
        var transport = new RecordingTransport(new IOException("server-supplied-secret"));
        var result = await solution.RunAsync("ping", ["--target", "web", "--project", "site"],
            configureHost: builder => builder.AddTargetTransport(_ => transport));

        Assert.Equal(1, result.ExitCode);
        Assert.Single(transport.Opened);
        Assert.Contains("PING_SESSION_FAILED", result.Output);
        Assert.DoesNotContain("server-supplied-secret", result.Output);
        solution.AssertSafe(result);
    }

    [Fact]
    public async Task PingChecksPrimaryAndNamedProtocolsWithoutOpeningTheSameTransportTwice()
    {
        using var solution = new DiagnosticSolution();
        solution.Write("projects/site/envs/dev.yaml", "targets: [{id: web, requiredProtocols: [winrm, ssh, alias]}]");
        var primarySelections = new List<RecordingTransport>();
        var ssh = new RecordingTransport();
        var result = await solution.RunAsync("ping", ["--target", "web", "--project", "site"],
            configureHost: builder => builder
                .DisableDefaultSshTransport()
                .AddTargetTransport("WinRM", _ =>
                {
                    var transport = new RecordingTransport();
                    primarySelections.Add(transport);
                    return transport;
                })
                .AddTargetTransport("ssh", _ => ssh)
                .AddTargetTransport("alias", _ => ssh));

        Assert.Equal(0, result.ExitCode);
        Assert.Single(Assert.Single(primarySelections).Opened);
        Assert.Single(ssh.Opened);
        using var json = JsonDocument.Parse(result.Output);
        var checks = json.RootElement.GetProperty("checks").EnumerateArray().ToArray();
        Assert.Equal(new[] { "winrm", "ssh", "alias" }, checks.Select(check => check.GetProperty("protocol").GetString()));
        Assert.True(checks[0].GetProperty("selected").GetBoolean());
        solution.AssertSafe(result);
    }

    [Fact]
    public async Task PingReportsMissingRequiredSshWhenFallbackIsDisabledAndStillChecksOtherProtocols()
    {
        using var solution = new DiagnosticSolution();
        solution.Write("projects/site/envs/dev.yaml", "targets: [{id: web, requiredProtocols: [ssh, winrm]}]");
        var primary = new RecordingTransport(new Exception("primary-secret"));
        var winrm = new RecordingTransport();
        var result = await solution.RunAsync("ping", ["--target", "web", "--project", "site"],
            configureHost: builder => builder.DisableDefaultSshTransport()
                .AddTargetTransport(_ => primary)
                .AddTargetTransport("ssh", _ => null)
                .AddTargetTransport("winrm", _ => winrm));

        Assert.Equal(1, result.ExitCode);
        Assert.Single(primary.Opened);
        Assert.Single(winrm.Opened);
        Assert.Contains("PING_REQUIRED_PROTOCOL_UNAVAILABLE", result.Output);
        Assert.DoesNotContain("primary-secret", result.Output);
        Assert.DoesNotContain("SSH_IDENTITY", result.Output);
        solution.AssertSafe(result);
    }

    [Fact]
    public async Task PingCanUseBuiltInSshForARequiredProtocol()
    {
        using var solution = new DiagnosticSolution();
        solution.Write("projects/site/envs/dev.yaml", "targets: [{id: web, requiredProtocols: [ssh]}]");
        var primary = new RecordingTransport();
        var result = await solution.RunAsync("ping", ["--target", "web", "--project", "site"],
            configureHost: builder => builder.AddTargetTransport(_ => primary));

        Assert.Equal(1, result.ExitCode);
        Assert.Single(primary.Opened);
        Assert.Contains("SSH_IDENTITY_UNREADABLE", result.Output);
        Assert.DoesNotContain("PING_REQUIRED_PROTOCOL_UNAVAILABLE", result.Output);
        solution.AssertSafe(result);
    }

    [Fact]
    public async Task PingUsesBuiltInSshWhenNoSolutionHostExists()
    {
        using var solution = new DiagnosticSolution();
        var manifest = Path.Combine(solution.Root, "gantry.solution.yaml");
        File.WriteAllLines(manifest, File.ReadAllLines(manifest).Where(line => !line.StartsWith("host:", StringComparison.Ordinal)));

        var result = await solution.RunAsync("ping", ["--target", "web", "--project", "site"]);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("SSH_IDENTITY_UNREADABLE", result.Output);
        Assert.Contains("\"protocol\":\"ssh\"", result.Output);
        solution.AssertSafe(result);
    }

    [Theory]
    [InlineData("variables: { sensitive: different-secret }")]
    [InlineData("requiredProtocols: [ssh]")]
    public async Task PingRejectsAmbiguousOverlaysWithMatchingAddresses(string change)
    {
        using var solution = new DiagnosticSolution();
        solution.Write("projects/site/envs/dev.yaml", $"targets: [{{id: web, {change}}}]");
        var result = await solution.RunAsync("ping", ["--target", "web"],
            configureHost: builder => builder.AddTargetTransport(_ => throw new Exception("Selector must stay offline.")));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("PING_TARGET_AMBIGUOUS", result.Output);
        solution.AssertSafe(result);
    }

    [Fact]
    public async Task PingRejectsRemovedDefaultSshSwitchBeforeBuildingHost()
    {
        using var solution = new DiagnosticSolution();
        var result = await solution.RunAsync("ping", ["--target", "web", "--project", "site", "--default-ssh"]);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("CLI_ARGUMENTS_INVALID", result.Output);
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
            Action<GantryHostBuilder>? configureHost = null, string? environmentVariable = null)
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
                int exitCode;
                if (configureHost is not null)
                {
                    var builder = GantryHost.CreateBuilder([.. args]);
                    configureHost(builder);
                    exitCode = await builder.RunAsync(console, output);
                }
                else
                {
                    exitCode = await ProjectLauncher.RunAsync([.. args], console: console, jsonOutput: output);
                }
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
