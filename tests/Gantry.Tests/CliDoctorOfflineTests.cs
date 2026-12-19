using System.Text.Json;
using Gantry.Cli;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

[Collection(nameof(CliV02Tests))]
public sealed class CliDoctorOfflineTests
{
    [Fact]
    public async Task OfflineDoctorReportsSkippedCredentialsInJsonAndConsole()
    {
        using var solution = new Fixture();

        var (exitCode, json, terminal) = await solution.RunAsync("doctor", "--offline", "--json");

        Assert.Equal(0, exitCode);
        Assert.Empty(terminal);
        using var report = JsonDocument.Parse(json);
        Assert.Equal("static", report.RootElement.GetProperty("mode").GetString());
        Assert.True(report.RootElement.GetProperty("success").GetBoolean());
        var checks = report.RootElement.GetProperty("checks").EnumerateArray()
            .ToDictionary(check => check.GetProperty("code").GetString()!, check => check.GetProperty("status").GetString());
        Assert.Equal("skipped", checks["SSH_CREDENTIAL_CHECKS_SKIPPED"]);
        Assert.Equal("ok", checks["YAML_LOADED"]);
        Assert.Equal("ok", checks["HOST_FOUND"]);
        Assert.Equal("ok", checks["SDK_OK"]);
        Assert.DoesNotContain("SSH_LOCAL_OK", checks.Keys);

        var text = await solution.RunAsync("doctor", "--offline");
        Assert.Equal(0, text.ExitCode);
        Assert.Empty(text.Json);
        Assert.Contains("[skipped] SSH_CREDENTIAL_CHECKS_SKIPPED", text.Terminal);
        Assert.False(Directory.Exists(Path.Combine(solution.Root, "host", "obj")));
    }

    [Theory]
    [InlineData("--offline", 0, "SSH_CREDENTIAL_CHECKS_SKIPPED")]
    [InlineData("--offline=false", 1, "SSH_HOST_KEY_REQUIRED")]
    [InlineData(null, 1, "SSH_HOST_KEY_REQUIRED")]
    public async Task OnlyOfflineSkipsDefaultSshCredentials(string? option, int expectedExitCode, string expectedCheck)
    {
        using var solution = new Fixture();
        var identity = Path.Combine(solution.Root, "missing-fixture-key").Replace("'", "''", StringComparison.Ordinal);
        solution.Write("environments/dev.yaml", $$"""
            defaultProxy: fixture
            sshProxies:
              fixture:
                kind: pamProxy
                preset: beyondTrust
                host: proxy.invalid
                identityKey: '{{identity}}'
            targets: [{id: web, address: web.invalid, os: linux}]
            """);
        string[] options = option is null ? [] : [option];

        var result = await solution.RunAsync("doctor", ["--json", .. options]);

        Assert.Equal(expectedExitCode, result.ExitCode);
        Assert.Contains(expectedCheck, result.Json);
        if (expectedExitCode == 0)
        {
            Assert.DoesNotContain("SSH_HOST_KEY_REQUIRED", result.Json);
            Assert.DoesNotContain("SSH_IDENTITY_UNREADABLE", result.Json);
        }
        else
        {
            Assert.Contains("SSH_IDENTITY_UNREADABLE", result.Json);
            Assert.DoesNotContain("SSH_CREDENTIAL_CHECKS_SKIPPED", result.Json);
        }
        Assert.DoesNotContain("missing-fixture-key", result.Json);
    }

    [Theory]
    [InlineData("environments/dev.yaml", "unexpected: true", "YAML_INVALID")]
    [InlineData("environments/dev.yaml", "targets: [{id: web, address: web.invalid, os: linux, proxy: missing}]", "SSH_PROXY_UNKNOWN")]
    [InlineData("host/global.json", """{"sdk":{"version":"999.0.100","rollForward":"disable"}}""", "SDK_UNAVAILABLE")]
    public async Task OfflineKeepsStaticValidation(string file, string content, string expectedCheck)
    {
        using var solution = new Fixture();
        solution.Write(file, content);

        var result = await solution.RunAsync("doctor", "--offline", "--json");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains(expectedCheck, result.Json);
    }

    [Fact]
    public async Task OnlyDoctorAcceptsAndDocumentsOffline()
    {
        using var solution = new Fixture();

        var help = await solution.RunAsync("doctor", "--help");
        Assert.Equal(0, help.ExitCode);
        Assert.Contains("--offline", help.Terminal);

        var inventory = await solution.RunAsync("inventory", "--offline", "--json");
        Assert.Equal(1, inventory.ExitCode);
        Assert.Contains("CLI_ARGUMENTS_INVALID", inventory.Json);
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            Write("gantry.solution.yaml", "name: doctor-fixture\nhost: host/gantry.cs");
            Write("environments/dev.yaml", "targets: [{id: web, address: web.invalid, os: linux}]");
            Write("host/gantry.cs", """
                #error Doctor must never build this host.
                using Gantry.Engine.Testing;
                using Gantry.Host;

                var transport = new InMemoryTargetTransport();
                return await GantryHost.CreateBuilder(args)
                    .DisableDefaultSshTransport()
                    .AddTargetTransport(_ => transport)
                    .RunAsync();
                """);
        }

        public string Root { get; } = Directory.CreateTempSubdirectory("gantry-doctor-offline-").FullName;

        public void Write(string file, string content)
        {
            var path = Path.Combine(Root, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public async Task<(int ExitCode, string Json, string Terminal)> RunAsync(string command, params string[] options)
        {
            using var terminal = new StringWriter();
            using var output = new StringWriter();
            var console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Out = new AnsiConsoleOutput(terminal),
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors
            });
            var exitCode = await ProjectLauncher.RunAsync(
                [command, .. options, "--solution", Root, "--env", "dev"], console: console, jsonOutput: output);
            return (exitCode, output.ToString(), terminal.ToString());
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
