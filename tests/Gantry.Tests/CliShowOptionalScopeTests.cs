using System.Text.Json;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Host;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

public sealed class CliShowOptionalScopeTests
{
    [Fact]
    public async Task ShowMarksEmptyAndPopulatedOptionalScopes()
    {
        var terminal = await ShowAsync();
        Assert.Equal(0, terminal.ExitCode);
        Assert.Contains("scope: Empty optional group (all, optional) [none]", terminal.Output);
        Assert.Contains("scope: Populated optional group (all, optional) [web-1]", terminal.Output);
        Assert.Contains("scope: Required group (all) [web-1]", terminal.Output);

        var jsonOutput = await ShowAsync(json: true);
        Assert.Equal(0, jsonOutput.ExitCode);
        using var json = JsonDocument.Parse(jsonOutput.Output);
        var tree = json.RootElement.GetProperty("tree");
        Assert.True(tree[0].GetProperty("optional").GetBoolean());
        Assert.Equal(0, tree[0].GetProperty("targetIds").GetArrayLength());
        Assert.True(tree[1].GetProperty("optional").GetBoolean());
        Assert.Equal("web-1", Assert.Single(tree[1].GetProperty("targetIds").EnumerateArray()).GetString());
        Assert.False(tree[2].GetProperty("optional").GetBoolean());
        Assert.False(tree[0].GetProperty("body")[0].TryGetProperty("optional", out _));
    }

    [Fact]
    public async Task ShowRejectsAnEmptyRequiredScope()
    {
        var terminal = await ShowAsync(emptyScopeOptional: false);
        Assert.Equal(1, terminal.ExitCode);
        Assert.Contains("SELECTOR_EMPTY", terminal.Output);

        var jsonOutput = await ShowAsync(json: true, emptyScopeOptional: false);
        Assert.Equal(1, jsonOutput.ExitCode);
        using var json = JsonDocument.Parse(jsonOutput.Output);
        Assert.False(json.RootElement.GetProperty("succeeded").GetBoolean());
        Assert.Contains(json.RootElement.GetProperty("diagnostics").EnumerateArray(),
            diagnostic => diagnostic.GetProperty("code").GetString() == "SELECTOR_EMPTY");
        Assert.False(json.RootElement.TryGetProperty("tree", out _));
    }

    private static async Task<(int ExitCode, string Output)> ShowAsync(bool json = false, bool emptyScopeOptional = true)
    {
        var directory = Directory.CreateTempSubdirectory("gantry-show-optional-");
        try
        {
            var manifest = Path.Combine(directory.FullName, "gantry.solution.yaml");
            File.WriteAllText(manifest, """
                name: fixture
                defaultEnvironment: fixture
                """);
            File.WriteAllText(Path.Combine(directory.FullName, "env.yaml"), """
                name: fixture
                targets:
                  - id: web-1
                    address: web-1.example.test
                    os: linux
                    groups: [web]
                """);

            using var terminalOutput = new StringWriter();
            using var jsonOutput = new StringWriter();
            var console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
                Interactive = InteractionSupport.No,
                Out = new AnsiConsoleOutput(terminalOutput)
            });
            console.Profile.Width = 120;
            string[] options = json ? ["--json"] : [];
            var builder = GantryHost.CreateBuilder(["show", "--solution", manifest, "--env", "fixture", .. options])
                .DisableDefaultSshTransport()
                .AddPipeline("scopes", () => PipelineBuilder.Build("scopes", pipeline =>
                {
                    pipeline.Scope(new GroupSelector("db"), scope => scope.Assert(true),
                        name: emptyScopeOptional ? "Empty optional group" : "Empty required group", optional: emptyScopeOptional);
                    pipeline.Scope(new GroupSelector("web"), scope => scope.Assert(true),
                        name: "Populated optional group", optional: true);
                    pipeline.Scope(new GroupSelector("web"), scope => scope.Assert(true), name: "Required group");
                }));
            var exitCode = await builder.RunAsync(console, jsonOutput);
            return (exitCode, json ? jsonOutput.ToString() : terminalOutput.ToString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
