using System.Text.Json;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Host;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

public sealed class CliSelectorTests
{
    [Theory]
    [InlineData(null, "lab-z,remote-web,lab-a")]
    [InlineData("lab-*", "lab-z,lab-a")]
    [InlineData("blocked", null)]
    public async Task ShowReportsSelectedTargetIdsAndRejectsAnExcludedOnlyFilter(string? filter, string? expected)
    {
        var directory = Directory.CreateTempSubdirectory("gantry-selector-");
        try
        {
            var manifest = Path.Combine(directory.FullName, "gantry.solution.yaml");
            File.WriteAllText(manifest, """
                name: test
                defaultEnvironment: home
                """);
            File.WriteAllText(Path.Combine(directory.FullName, "env.yaml"), """
                name: home
                targets:
                  - { id: lab-z, address: lab-z.example.test, os: linux, groups: [web, prod] }
                  - { id: blocked, address: blocked.example.test, os: linux, groups: [web, prod, hold] }
                  - { id: lab-stray, address: lab-stray.example.test, os: linux, groups: [prod] }
                  - { id: remote-web, address: remote-web.example.test, os: linux, groups: [web, prod] }
                  - { id: lab-a, address: lab-a.example.test, os: linux, groups: [web, prod] }
                """);

            var selector = new ExceptSelector(
                new IntersectSelector(new GroupSelector("web"), new GroupSelector("prod")),
                new GroupSelector("hold"));
            string[] filterArgs = filter is null ? [] : ["--target", filter];
            var builder = GantryHost.CreateBuilder(["show", "rollout", "--solution", manifest, "--env", "home",
                    "--json", .. filterArgs])
                .AddPipeline("rollout", () => PipelineBuilder.Build("rollout", graph =>
                    graph.Scope(selector, scope => scope.ExecWrite(new ShellCommand("deploy")))));
            using var terminal = new StringWriter();
            using var json = new StringWriter();
            var console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                Interactive = InteractionSupport.No,
                Out = new AnsiConsoleOutput(terminal)
            });

            var exitCode = await builder.RunAsync(console, json);

            using var document = JsonDocument.Parse(json.ToString());
            var summary = document.RootElement;
            if (expected is null)
            {
                Assert.Equal(1, exitCode);
                var diagnostic = Assert.Single(summary.GetProperty("diagnostics").EnumerateArray());
                Assert.Equal("TARGET_FILTER_NO_PIPELINE_MATCH", diagnostic.GetProperty("code").GetString());
                Assert.False(summary.TryGetProperty("tree", out _));
                return;
            }

            Assert.Equal(0, exitCode);
            var expectedIds = expected.Split(',');
            Assert.Equal(expectedIds, summary.GetProperty("targets").EnumerateArray()
                .Select(target => target.GetProperty("id").GetString()));
            var scope = Assert.Single(summary.GetProperty("tree").EnumerateArray());
            Assert.Equal("Scope except(intersect(group 'web', group 'prod'), group 'hold')",
                scope.GetProperty("name").GetString());
            Assert.Equal(expectedIds, scope.GetProperty("targetIds").EnumerateArray()
                .Select(id => id.GetString()));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
