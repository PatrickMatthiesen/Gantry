using System.Text.Json;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine.Testing;
using Gantry.Host;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

[Collection(nameof(CliV02Tests))]
public sealed class ExecutionHistoryTests : IDisposable
{
    private const string ConfigPath = "/private-config-path";
    private const string Probe = "probe raw-command-text";
    private const string Mutate = "mutate raw-command-text";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("gantry-history-");
    private readonly InMemoryTargetTransport _transport = new();
    private readonly InMemoryTarget _first;
    private readonly string _manifest;
    private readonly string _history;

    public ExecutionHistoryTests()
    {
        _manifest = Path.Combine(_directory.FullName, "gantry.solution.yaml");
        _history = Path.Combine(_directory.FullName, "history");
        File.WriteAllText(_manifest, "name: test\nenvironments: [dev.yaml]");
        File.WriteAllText(Path.Combine(_directory.FullName, "dev.yaml"), """
            inputs: {label: private-input-value}
            targets:
              - {id: first, address: first.example.test, os: linux}
              - {id: second, address: second.example.test, os: linux}
            """);
        _first = AddTarget("first", "old-config-private\n"u8.ToArray());
        AddTarget("second", "new-config-private\n"u8.ToArray());
    }

    [Fact]
    public async Task HistoryIsOptInAndEachRunHasIndependentSanitizedCounts()
    {
        var filesBefore = Directory.GetFileSystemEntries(_directory.FullName);
        var baseline = await RunAsync(["plan"]);
        Assert.True(baseline.ExitCode == 0, baseline.Output);
        Assert.Equal(filesBefore, Directory.GetFileSystemEntries(_directory.FullName));

        var plan = await RunAsync(["plan"], loggers: [ExecutionHistorySinks.Directory(_history)]);
        var planArtifact = Assert.Single(Directory.GetFiles(_history));
        var original = File.ReadAllText(planArtifact);
        Assert.Equal(baseline.ExitCode, plan.ExitCode);
        Assert.Equal(Steps(baseline.Summary), Steps(plan.Summary));
        Assert.Contains("probe-private-output", plan.Output);
        Assert.Contains("old-config-private", plan.Output);
        Assert.Contains("private-input-value", plan.Output);

        var apply = await RunAsync(["apply", "--yes"], loggers: [ExecutionHistorySinks.Directory(_history)]);
        Assert.True(apply.ExitCode == 0, apply.Output);
        Assert.Equal("new-config-private\n"u8.ToArray(), _first.Files[ConfigPath]);
        Assert.Equal(original, File.ReadAllText(planArtifact));
        var applyArtifact = Assert.Single(Directory.GetFiles(_history), path => path != planArtifact);

        CheckArtifact(planArtifact, "plan", expectedOutcome: "succeeded", expectedExit: 0);
        CheckArtifact(applyArtifact, "apply", expectedOutcome: "succeeded", expectedExit: 0);
    }

    [Fact]
    public async Task JsonlAppendsTheSameRecordAsHistoryDirectory()
    {
        const string existing = "{\"existing\":true}";
        var path = Path.Combine(_directory.FullName, "runs.jsonl");
        var configuredPath = Path.Combine(_directory.FullName, "configured.jsonl");
        File.WriteAllText(path, existing);
        var observed = new List<ExecutionHistoryRecord>();

        var plan = await RunAsync(["plan", "--history", path], loggers:
        [
            ExecutionHistorySinks.Directory(_history),
            ExecutionHistorySinks.Jsonl(configuredPath),
            async record =>
            {
                await Task.Yield();
                observed.Add(record);
            }
        ]);
        Assert.Equal(0, plan.ExitCode);
        var observedPlan = Assert.Single(observed);
        Assert.Equal("plan", observedPlan.Phase);
        Assert.Equal("configure", observedPlan.Pipeline);
        Assert.Equal(1, observedPlan.Targets[0].Changed);
        using var artifact = ReadArtifact();
        var firstWrite = File.ReadAllText(path);

        var apply = await RunAsync(["apply", "--yes", "--history", path]);
        Assert.Equal(0, apply.ExitCode);
        Assert.Equal("new-config-private\n"u8.ToArray(), _first.Files[ConfigPath]);
        Assert.StartsWith(firstWrite, File.ReadAllText(path));
        var lines = File.ReadAllLines(path);
        Assert.Equal(3, lines.Length);
        Assert.Equal(existing, lines[0]);
        using var planRecord = JsonDocument.Parse(lines[1]);
        Assert.True(JsonElement.DeepEquals(artifact.RootElement, planRecord.RootElement));
        Assert.Equal(lines[1], Assert.Single(File.ReadAllLines(configuredPath)));
        Assert.True(JsonElement.DeepEquals(planRecord.RootElement,
            JsonSerializer.SerializeToElement(observedPlan, JsonSerializerOptions.Web)));
        using var applyRecord = JsonDocument.Parse(lines[2]);
        Assert.Equal("apply", applyRecord.RootElement.GetProperty("phase").GetString());
        Assert.DoesNotContain("private-input-value", lines[2]);
        Assert.DoesNotContain("raw-command-text", lines[2]);
        Assert.DoesNotContain("new-config-private", lines[2]);
    }

    [Fact]
    public async Task FailedPlanCountsItsFailedStepAndOmitsDiagnosticText()
    {
        var result = await RunAsync(["plan", "--target", "first"],
            pipeline => pipeline.Assert(false, name: "private-failed-step"), loggers: [ExecutionHistorySinks.Directory(_history)]);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("private-failed-step", result.Output);
        using var document = ReadArtifact();
        var root = document.RootElement;
        Assert.Equal("failed", root.GetProperty("outcome").GetString());
        Assert.Equal(1, root.GetProperty("exitCode").GetInt32());
        Assert.Equal(1, root.GetProperty("errors").GetInt32());
        var target = Assert.Single(root.GetProperty("targets").EnumerateArray());
        Assert.Equal("first", target.GetProperty("targetId").GetString());
        Assert.Equal(1, target.GetProperty("failed").GetInt32());
        Assert.Equal(1, target.GetProperty("errors").GetInt32());
        Assert.DoesNotContain("private-failed-step", root.GetRawText());
    }

    [Fact]
    public async Task FailedApplyKeepsCompletedChangesAndExcludesPreflightSteps()
    {
        _first.WithCommandResponses(Mutate, new CommandResult(2, "private-failed-output", "private-error"));

        var result = await RunAsync(["apply", "--yes", "--target", "first"],
            pipeline => pipeline.ExecWrite(new ShellCommand(Mutate)), loggers: [ExecutionHistorySinks.Directory(_history)]);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("new-config-private\n"u8.ToArray(), _first.Files[ConfigPath]);
        using var document = ReadArtifact();
        Assert.Equal("failed", document.RootElement.GetProperty("outcome").GetString());
        var target = Assert.Single(document.RootElement.GetProperty("targets").EnumerateArray());
        Assert.Equal(3, target.GetProperty("steps").GetInt32());
        Assert.Equal(1, target.GetProperty("changed").GetInt32());
        Assert.Equal(1, target.GetProperty("failed").GetInt32());
        Assert.Equal(0, target.GetProperty("deferred").GetInt32());
        Assert.DoesNotContain("private-error", document.RootElement.GetRawText());
        Assert.DoesNotContain("raw-command-text", document.RootElement.GetRawText());
    }

    [Fact]
    public async Task CancelledApplyKeepsCompletedChanges()
    {
        using var cancellation = new CancellationTokenSource();
        _first.CommandHandler = (_, command, _) =>
        {
            if (command.Script != Mutate)
                return ValueTask.FromResult<CommandResult?>(null);
            cancellation.Cancel();
            return ValueTask.FromCanceled<CommandResult?>(cancellation.Token);
        };

        var result = await RunAsync(["apply", "--yes", "--target", "first"],
            pipeline => pipeline.ExecWrite(new ShellCommand(Mutate)), cancellation.Token, [ExecutionHistorySinks.Directory(_history)]);

        Assert.True(result.ExitCode == 130, result.Output);
        using var document = ReadArtifact();
        Assert.Equal("cancelled", document.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(130, document.RootElement.GetProperty("exitCode").GetInt32());
        var target = Assert.Single(document.RootElement.GetProperty("targets").EnumerateArray());
        Assert.Equal(1, target.GetProperty("changed").GetInt32());
    }

    [Fact]
    public async Task ResolutionFailureWritesOneRecordWithoutUnresolvedNames()
    {
        var result = await RunAsync(["plan", "--env", "private-unresolved-name"], loggers: [ExecutionHistorySinks.Directory(_history)]);

        Assert.Equal(1, result.ExitCode);
        using var document = ReadArtifact();
        Assert.Equal("failed", document.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("environment").ValueKind);
        Assert.Empty(document.RootElement.GetProperty("targets").EnumerateArray());
        Assert.DoesNotContain("private-unresolved-name", document.RootElement.GetRawText());
    }

    [Fact]
    public async Task CustomLoggerReceivesSanitizedIdentifiers()
    {
        const string credentialLikeId = "ghp_fixture1234";
        var envPath = Path.Combine(_directory.FullName, "dev.yaml");
        File.WriteAllText(envPath, File.ReadAllText(envPath).Replace("id: first,", $"id: {credentialLikeId},"));
        AddTarget(credentialLikeId, "old-config-private\n"u8.ToArray());
        var observed = new List<ExecutionHistoryRecord>();

        var result = await RunAsync(["plan", "--target", credentialLikeId], loggers: [record =>
        {
            observed.Add(record);
            return Task.CompletedTask;
        }]);

        Assert.True(result.ExitCode == 0, result.Output);
        var target = Assert.Single(Assert.Single(observed).Targets);
        Assert.Equal("[redacted]", target.TargetId);
        Assert.Equal(1, target.Changed);
    }

    [Fact]
    public async Task HistoryWriteFailureWarnsOnStderrAndPreservesApplyResult()
    {
        File.WriteAllText(_history, "existing file");
        using var error = new StringWriter();
        var previousError = Console.Error;
        try
        {
            Console.SetError(error);
            var result = await RunAsync(["apply", "--yes"], loggers: [ExecutionHistorySinks.Directory(_history)]);
            Assert.True(result.ExitCode == 0, result.Output);
            Assert.True(result.Summary.GetProperty("succeeded").GetBoolean());
            Assert.DoesNotContain("execution history", result.Output);
            Assert.Equal("new-config-private\n"u8.ToArray(), _first.Files[ConfigPath]);
        }
        finally
        {
            Console.SetError(previousError);
        }

        Assert.Contains("could not save execution history", error.ToString());
        Assert.Equal("existing file", File.ReadAllText(_history));
    }

    [Fact]
    public async Task SinkFailuresWarnWithoutLeakingDetailsAndPreserveHistoryAndApplyResult()
    {
        var path = Path.Combine(_directory.FullName, "private-log-directory");
        Directory.CreateDirectory(path);
        using var error = new StringWriter();
        var previousError = Console.Error;
        try
        {
            Console.SetError(error);
            var result = await RunAsync(["apply", "--yes", "--history", path], loggers:
            [
                _ => throw new ApplicationException("private-synchronous-error"),
                _ => Task.FromException(new ApplicationException("private-asynchronous-error")),
                ExecutionHistorySinks.Directory(_history),
                ExecutionHistorySinks.Https("http://private-endpoint.example/runs"),
                ExecutionHistorySinks.Splunk("https://splunk.example/services/collector/event?token=private-query")
            ]);
            Assert.Equal(0, result.ExitCode);
            Assert.True(result.Summary.GetProperty("succeeded").GetBoolean());
            Assert.DoesNotContain("execution history", result.Output);
            Assert.Equal("new-config-private\n"u8.ToArray(), _first.Files[ConfigPath]);
            using var artifact = ReadArtifact();
            Assert.Equal("succeeded", artifact.RootElement.GetProperty("outcome").GetString());
        }
        finally
        {
            Console.SetError(previousError);
        }

        var warnings = error.ToString();
        Assert.Equal(2, warnings.Split('\n').Count(line => line.Contains("A Gantry execution history logger failed.")));
        Assert.Contains("append execution history to JSONL", warnings);
        Assert.Contains("send execution history to the HTTPS sink", warnings);
        Assert.Contains("send execution history to Splunk HEC", warnings);
        Assert.DoesNotContain("private-log-directory", warnings);
        Assert.DoesNotContain("private-endpoint", warnings);
        Assert.DoesNotContain("private-query", warnings);
        Assert.DoesNotContain("private-synchronous-error", warnings);
        Assert.DoesNotContain("private-asynchronous-error", warnings);
    }

    [Theory]
    [InlineData("check")]
    [InlineData("show")]
    [InlineData("list")]
    public async Task HistoryOptionIsOnlyAvailableForPlanAndApply(string command)
    {
        var result = await RunAsync([command, "--history", _history]);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("CLI_ARGUMENTS_INVALID", result.Summary.GetProperty("diagnostics")[0].GetProperty("code").GetString());
        Assert.False(Directory.Exists(_history));
    }

    [Theory]
    [InlineData("check", "configure")]
    [InlineData("show", "configure")]
    [InlineData("list", null)]
    public async Task ConfiguredHistoryRunsOnlyForPlanAndApply(string command, string? pipeline)
    {
        var args = pipeline is null ? new[] { command } : [command, pipeline];
        var result = await RunAsync(args, loggers: [ExecutionHistorySinks.Directory(_history)]);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.False(Directory.Exists(_history));
    }

    [Theory]
    [InlineData("--history-dir")]
    [InlineData("--history-jsonl")]
    [InlineData("--history-https")]
    [InlineData("--history-splunk")]
    public async Task FormerHistoryOptionsAreRejected(string option)
    {
        var result = await RunAsync(["plan", option, _history], loggers: [ExecutionHistorySinks.Directory(_history)]);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("CLI_ARGUMENTS_INVALID", result.Summary.GetProperty("diagnostics")[0].GetProperty("code").GetString());
        Assert.False(Directory.Exists(_history));
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private InMemoryTarget AddTarget(string id, byte[] content)
    {
        var host = _transport.AddHost(new TargetHost(id, $"{id}.example.test", TargetOs.Linux));
        host.ThrowOnUnhandledCommand = true;
        host.WithCommandResponses(Probe, new CommandResult(0, "probe-private-output", ""));
        host.Files[ConfigPath] = content;
        return host;
    }

    private async Task<(int ExitCode, string Output, JsonElement Summary)> RunAsync(string[] args,
        Action<PipelineBuilder>? extra = null, CancellationToken cancellationToken = default,
        Func<ExecutionHistoryRecord, Task>[]? loggers = null)
    {
        using var output = new StringWriter();
        using var terminal = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(terminal)
        });
        string[] command = args[0] is "plan" or "apply" ? [args[0], "configure", .. args[1..]] : args;
        var builder = GantryHost.CreateBuilder([.. command, "--solution", _manifest, "--json"])
            .DisableDefaultSshTransport()
            .AddTargetTransport(_ => _transport)
            .AddPipeline("configure", inputs => PipelineBuilder.Build("configure", pipeline =>
            {
                pipeline.ReadExec(new ShellCommand(Probe), $"Probe {inputs["label"]}");
                pipeline.WriteFile(pipeline.Platform.Linux(ConfigPath), "new-config-private\n"u8.ToArray());
                extra?.Invoke(pipeline);
            }));
        foreach (var logger in loggers ?? [])
            builder.AddHistory(logger);
        var exitCode = await builder.RunAsync(console, output, cancellationToken);

        var stdout = output.ToString();
        using var summary = JsonDocument.Parse(stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1]);
        return (exitCode, stdout, summary.RootElement.Clone());
    }

    private JsonDocument ReadArtifact() => JsonDocument.Parse(File.ReadAllText(Assert.Single(Directory.GetFiles(_history))));

    private static IEnumerable<string> Steps(JsonElement summary) =>
        summary.GetProperty("steps").EnumerateArray().Select(step => step.GetRawText()).Order(StringComparer.Ordinal);

    private static void CheckArtifact(string path, string phase, string expectedOutcome, int expectedExit)
    {
        Assert.EndsWith(".json", path);
        var text = File.ReadAllText(path);
        foreach (var excluded in new[] { "probe-private-output", "old-config-private", "new-config-private",
            "private-config-path", "private-input-value", "example.test", "raw-command-text", "\"diff\"", "\"summary\"" })
            Assert.DoesNotContain(excluded, text);

        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(TimeSpan.Zero, root.GetProperty("timestamp").GetDateTimeOffset().Offset);
        Assert.Equal(phase, root.GetProperty("phase").GetString());
        Assert.Equal("configure", root.GetProperty("pipeline").GetString());
        Assert.Equal("dev", root.GetProperty("environment").GetString());
        Assert.Equal(expectedOutcome, root.GetProperty("outcome").GetString());
        Assert.Equal(expectedExit, root.GetProperty("exitCode").GetInt32());

        var targets = root.GetProperty("targets").EnumerateArray().ToArray();
        Assert.Equal(["first", "second"], targets.Select(target => target.GetProperty("targetId").GetString()));
        Assert.Equal(2, targets[0].GetProperty("steps").GetInt32());
        Assert.Equal(1, targets[0].GetProperty("changed").GetInt32());
        Assert.Equal(1, targets[0].GetProperty("unchanged").GetInt32());
        Assert.Equal(2, targets[1].GetProperty("steps").GetInt32());
        Assert.Equal(0, targets[1].GetProperty("changed").GetInt32());
    }
}
