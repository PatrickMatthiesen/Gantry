using System.Text.Json;
using Gantry.Cli;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Engine;
using Gantry.Host;
using Gantry.Modules.Apt;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

public sealed class CliShowTests
{
    [Fact]
    public async Task ShowsTheSameOfflineExecutionTreeInTheTerminalAndJson()
    {
        var directory = Directory.CreateTempSubdirectory("gantry-show-");
        try
        {
            var manifest = Path.Combine(directory.FullName, "gantry.solution.yaml");
            File.WriteAllText(manifest, """
                name: test
                defaultEnvironment: home
                """);
            File.WriteAllText(Path.Combine(directory.FullName, "env.yaml"), """
                name: home
                protected: true
                secretProviders: [{ id: never-open, kind: test }]
                inputs:
                  token: !secret {provider: never-open, key: example}
                targets:
                  - id: linux
                    address: linux.home.test
                    os: linux
                    groups: [web]
                    variables: {tier: api, package: fixture-tools}
                  - id: windows
                    address: windows.home.test
                    os: windows
                """);

            var terminal = await RunAsync();
            Assert.Contains("env: home (default, protected)", terminal);
            Assert.Contains("linux.home.test", terminal);
            Assert.Contains("tier=api", terminal);
            Assert.Contains("scope: Batch rollout (batch(2)) [linux, windows]", terminal);
            Assert.Contains("scope: Prepare Linux (serial) [linux]", terminal);
            Assert.Contains("session: Shell (inherited) [linux=sh, windows=pwsh]", terminal);
            Assert.Contains("Init", terminal);
            Assert.Contains("Body", terminal);
            Assert.Contains("Then", terminal);
            Assert.Contains("Otherwise", terminal);
            Assert.Contains("Rescue (Recovered)", terminal);
            Assert.Contains("Recover", terminal);
            Assert.Contains("waitUntil: Ready (every 2000 ms, timeout 10000 ms)", terminal);
            Assert.DoesNotContain("never-open", terminal);
            Assert.DoesNotContain("packages: fixture-tools", terminal);

            using var json = JsonDocument.Parse(await RunAsync("--json"));
            var summary = json.RootElement;
            Assert.Equal("show", summary.GetProperty("phase").GetString());
            Assert.Equal("home", summary.GetProperty("environment").GetString());
            Assert.Equal("default", summary.GetProperty("environmentResolution").GetString());
            Assert.True(summary.GetProperty("protectedEnvironment").GetBoolean());
            Assert.Equal("api", summary.GetProperty("targets")[0].GetProperty("variables").GetProperty("tier").GetString());
            var scope = summary.GetProperty("tree")[0];
            Assert.Equal("batch", scope.GetProperty("dispatch").GetString());
            Assert.Equal(2, scope.GetProperty("batchSize").GetInt32());
            Assert.Equal(new[] { "linux", "windows" },
                scope.GetProperty("targetIds").EnumerateArray().Select(id => id.GetString()));
            var session = scope.GetProperty("body")[0];
            Assert.Equal("sh", session.GetProperty("shellByTarget").GetProperty("linux").GetString());
            Assert.Equal("pwsh", session.GetProperty("shellByTarget").GetProperty("windows").GetString());
            Assert.Equal("Initialize", session.GetProperty("init")[0].GetProperty("name").GetString());
            var conditional = session.GetProperty("body")[1];
            Assert.Equal("Then step", conditional.GetProperty("then")[0].GetProperty("name").GetString());
            Assert.Equal("Else step", conditional.GetProperty("otherwise")[0].GetProperty("name").GetString());
            var wait = session.GetProperty("body")[2];
            Assert.Equal("waitUntil", wait.GetProperty("kind").GetString());
            Assert.Equal(2000, wait.GetProperty("intervalMs").GetDouble());
            Assert.Equal(10000, wait.GetProperty("timeoutMs").GetDouble());
            var rescue = scope.GetProperty("tryRescue");
            Assert.Equal("recovered", rescue.GetProperty("report").GetString());
            Assert.Equal("Recover", rescue.GetProperty("rescue")[0].GetProperty("name").GetString());
            Assert.False(PackageStep(summary).TryGetProperty("details", out _));

            var detailedTerminal = await RunAsync("--details");
            Assert.Contains("reconcile: apt Install operating tools", detailedTerminal);
            Assert.Contains("packages: fixture-tools", detailedTerminal);
            Assert.Contains("condition: unresolved", detailedTerminal);
            Assert.DoesNotContain("never-open", detailedTerminal);

            using var detailedJson = JsonDocument.Parse(await RunAsync("--details", "--json"));
            var package = PackageStep(detailedJson.RootElement);
            Assert.Equal("Install operating tools", package.GetProperty("name").GetString());
            Assert.Equal("fixture-tools", package.GetProperty("details").GetProperty("packages").GetString());
            Assert.Equal("latest", package.GetProperty("details").GetProperty("state").GetString());

            var redactedTerminal = await RunAsync("--details", "--redact");
            Assert.Contains("packages: [REDACTED]", redactedTerminal);
            Assert.DoesNotContain("fixture-tools", redactedTerminal);
            var redactedOutput = await RunAsync("--details", "--redact", "--json");
            Assert.DoesNotContain("fixture-tools", redactedOutput);
            using var redactedJson = JsonDocument.Parse(redactedOutput);
            Assert.Equal("[REDACTED]", PackageStep(redactedJson.RootElement).GetProperty("details").GetProperty("packages").GetString());

            using var invalid = JsonDocument.Parse(await RunAsync("--json", "--target", "missing"));
            Assert.Equal("show", invalid.RootElement.GetProperty("phase").GetString());
            Assert.Equal("TARGET_NO_MATCH", invalid.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString());
            Assert.False(invalid.RootElement.TryGetProperty("tree", out _));

            using var invalidShell = JsonDocument.Parse(await RunAsync("--details", "--json", "invalid"));
            Assert.Equal("show", invalidShell.RootElement.GetProperty("phase").GetString());
            Assert.Equal("SESSION_SHELL", invalidShell.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString());
            Assert.False(invalidShell.RootElement.TryGetProperty("tree", out _));

            async Task<string> RunAsync(params string[] options)
            {
                using var terminalOutput = new StringWriter();
                using var jsonOutput = new StringWriter();
                var console = ConsoleFor(terminalOutput);
                var invalidPipeline = options.Contains("invalid");
                var builder = GantryHost.CreateBuilder(["show", "--solution", manifest, .. options])
                    .DisableDefaultSshTransport()
                    .AddTargetTransport(_ => throw new InvalidOperationException("Show opened a target transport."))
                    .AddSecretProvider("test", _ => throw new InvalidOperationException("Show resolved a secret provider."))
                    .AddPipeline("tree", Build);
                if (invalidPipeline)
                {
                    builder.AddPipeline("invalid", () => PipelineBuilder.Build("invalid", pipeline =>
                        pipeline.Session("Wrong shell", _ => { }, _ => { }, shell: ShellKind.Sh)));
                }
                var exit = await builder.RunAsync(console, jsonOutput);
                Assert.Equal(invalidPipeline || options.Contains("--target") ? 1 : 0, exit);
                return options.Contains("--json") ? jsonOutput.ToString() : terminalOutput.ToString();
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static Pipeline Build() => PipelineBuilder.Build("tree", pipeline =>
    {
        pipeline.Scope(new AllTargets(), scope =>
        {
            scope.Session("Shell", init => init.Exec("true", name: "Initialize"), body =>
            {
                var condition = body.Compute<bool>(() => throw new InvalidOperationException("Show evaluated a condition."),
                    "Read condition");
                body.When(condition, then => then.ExecWrite(new ShellCommand("true"), name: "Then step"),
                    otherwise => otherwise.ExecWrite(new ShellCommand("true"), name: "Else step"));
                body.WaitUntil(new ShellCommand("true"), _ => throw new InvalidOperationException("Show evaluated a predicate."),
                    TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), name: "Ready");
            });
            scope.Scope(new GroupSelector("web"), nested =>
            {
                nested.ExecWrite(new ShellCommand("true"), name: "Prepare");
                nested.EnsureAptPackages(["fixture-tools"], AptPackageState.Latest, name: "Install operating tools");
            }, new DispatchPolicy.Serial(), name: "Prepare Linux");
        }, new DispatchPolicy.Batch(2),
            onFailure: StepBuilder.Rescue(rescue => rescue.ExecWrite(new ShellCommand("true"), name: "Recover"),
                RescueReport.Recovered),
            name: "Batch rollout");
    });

    [Fact]
    public void DetailsRenderMarkupLiterallyAndKeepJsonOnOneLine()
    {
        const string key = "[bold]key[/]";
        const string value = "[value]\u001b[0m\nsecond Line";
        var inspection = new PipelineInspection("example", [],
            [new PipelineNode("reconcile", "Example") { Details = new Dictionary<string, string> { [key] = value } }]);

        using var terminalOutput = new StringWriter();
        new SpectreRenderer(ConsoleFor(terminalOutput)).Render(inspection, []);
        var terminal = terminalOutput.ToString();
        Assert.Contains("[bold]key[/]: [value][0msecond Line", terminal);
        Assert.DoesNotContain('\u001b', terminal);

        using var jsonOutput = new StringWriter();
        new JsonEventRenderer(jsonOutput).Render(inspection, [], TimeSpan.Zero);
        var line = Assert.Single(jsonOutput.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        using var json = JsonDocument.Parse(line);
        Assert.Equal(value, json.RootElement.GetProperty("tree")[0].GetProperty("details").GetProperty(key).GetString());
    }

    private static JsonElement PackageStep(JsonElement summary) =>
        summary.GetProperty("tree")[0].GetProperty("body")[1].GetProperty("body")[1];

    private static IAnsiConsole ConsoleFor(TextWriter output)
    {
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(output)
        });
        console.Profile.Width = 120;
        return console;
    }
}
