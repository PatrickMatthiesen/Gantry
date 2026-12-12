using System.Text.Json;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Host;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

public sealed class RedactionTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("gantry-redaction-");

    private const string ManifestYaml = """
        name: redaction-test
        environments: [home.yaml]
        environmentSchema:
          fields:
            - {name: yamlInput, type: array, sensitive: true}
            - {name: publicInput, type: string, sensitive: false}
        targetSchemas:
          - group: private
            fields:
              - {name: settings, type: object, sensitive: true}
        """;

    private const string EnvironmentYaml = """
        inputs:
          yamlInput: [{inner: yaml-private-value}]
          codeInput: code-private-value
          publicInput: public-input-value
          nestedSecret: [!secret {provider: env, key: private-reference-key}]
        targets:
          - id: private-host
            address: private.example.test
            os: linux
            groups: [private]
            variables:
              settings: {inner: [target-private-value]}
          - id: public-host
            address: public.example.test
            os: linux
            variables:
              settings: {inner: [public-target-value]}
        """;

    [Theory]
    [InlineData("show", false, false)]
    [InlineData("show", false, true)]
    [InlineData("show", true, false)]
    [InlineData("show", true, true)]
    [InlineData("check", false, false)]
    [InlineData("check", false, true)]
    [InlineData("check", true, false)]
    [InlineData("check", true, true)]
    public async Task MasksValuesInInspectionAndProvenance(string command, bool redact, bool json)
    {
        var (exitCode, output) = await RunAsync(command, redact, json);

        Assert.Equal(0, exitCode);
        foreach (var literal in new[] { "yaml-private-value", "code-private-value", "target-private-value", "private-reference-key" })
            Assert.DoesNotContain(literal, output, StringComparison.Ordinal);
        foreach (var literal in new[] { "public-input-value", "public-target-value" })
        {
            if (redact)
                Assert.DoesNotContain(literal, output, StringComparison.Ordinal);
            else
                Assert.Contains(literal, output, StringComparison.Ordinal);
        }
        Assert.Contains("[redacted]", output, StringComparison.Ordinal);

        if (!json)
            return;

        using var document = JsonDocument.Parse(output);
        var summary = document.RootElement;
        if (command == "show")
        {
            var targets = summary.GetProperty("targets");
            Assert.Equal("[redacted]", targets[0].GetProperty("variables").GetProperty("settings").GetString());
            Assert.Equal(redact ? "[redacted]" : "{\"inner\":[\"public-target-value\"]}",
                targets[1].GetProperty("variables").GetProperty("settings").GetString());
        }
        else
        {
            var provenance = summary.GetProperty("provenance").EnumerateArray().ToArray();
            var entry = Assert.Single(provenance, item => item.GetProperty("key").GetString() == "yamlInput");
            Assert.Equal("[redacted]", entry.GetProperty("displayValue").GetString());
            Assert.Equal("environment", entry.GetProperty("origin").GetProperty("layer").GetString());
            Assert.EndsWith("home.yaml", entry.GetProperty("origin").GetProperty("filePath").GetString());
            Assert.Equal(2, entry.GetProperty("origin").GetProperty("line").GetInt32());
        }
    }

    [Theory]
    [InlineData("show", false, false)]
    [InlineData("show", false, true)]
    [InlineData("show", true, true)]
    [InlineData("check", false, false)]
    [InlineData("check", false, true)]
    [InlineData("check", true, true)]
    public async Task MasksSensitiveValuesInValidationDiagnostics(string command, bool redact, bool json)
    {
        var (exitCode, output) = await RunAsync(command, redact, json, invalidPipeline: true);

        Assert.Equal(1, exitCode);
        Assert.Contains("SELECTOR_EMPTY", output, StringComparison.Ordinal);
        Assert.Contains("INPUT_TYPE", output, StringComparison.Ordinal);
        Assert.Contains("settings", output, StringComparison.Ordinal);
        Assert.DoesNotContain("target-private-value", output, StringComparison.Ordinal);
        Assert.DoesNotContain("yaml-private-value", output, StringComparison.Ordinal);
        Assert.DoesNotContain("code-private-value", output, StringComparison.Ordinal);
        if (redact)
            Assert.DoesNotContain("public-input-value", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckRequiresExplainWithRedact()
    {
        var (exitCode, output) = await RunAsync("check", redact: true, json: true, explain: false);

        Assert.Equal(1, exitCode);
        Assert.Contains("CHECK_REDACT_REQUIRES_EXPLAIN", output, StringComparison.Ordinal);
    }

    private async Task<(int ExitCode, string Output)> RunAsync(string command, bool redact, bool json,
        bool invalidPipeline = false, bool explain = true)
    {
        var manifest = Path.Combine(_directory.FullName, SolutionManifest.DefaultFileName);
        File.WriteAllText(manifest, ManifestYaml);
        var environment = invalidPipeline
            ? EnvironmentYaml.Replace("{inner: [target-private-value]}", "target-private-value", StringComparison.Ordinal)
            : EnvironmentYaml;
        File.WriteAllText(Path.Combine(_directory.FullName, "home.yaml"), environment);

        var args = new List<string> { command, "inspect", "--solution", manifest, "--env", "home" };
        if (command == "check" && explain)
            args.Add("--explain");
        if (redact)
            args.Add("--redact");
        if (json)
            args.Add("--json");

        using var terminal = new StringWriter();
        using var output = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(terminal)
        });
        console.Profile.Width = 200;

        var schema = new InputSchema([new InputField("codeInput", InputFieldType.String) { Sensitive = true }],
            allowUnknownKeys: true);
        var builder = GantryHost.CreateBuilder([.. args]).AddPipeline("inspect", inputs =>
        {
            var yamlInput = (Dictionary<string, object?>)((object?[])inputs["yamlInput"]!)[0]!;
            var name = $"Configure {inputs["codeInput"]} {yamlInput["inner"]} {inputs["publicInput"]}";
            TargetSelector selector = invalidPipeline ? new GroupSelector("missing") : new AllTargets();
            return PipelineBuilder.Build("inspect", pipeline => pipeline.Scope(selector,
                scope => scope.ExecWrite(new ShellCommand("true"), name), name: name), schema);
        }).AddTargetTransport(_ => throw new InvalidOperationException("Inspection must stay offline."));

        var exitCode = await builder.RunAsync(console, output);
        return (exitCode, json ? output.ToString() : terminal.ToString());
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
