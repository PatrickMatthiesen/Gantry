using System.Text.Json;
using Gantry.Cli;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine.Testing;
using Gantry.Host;
using Spectre.Console;
using Spectre.Console.Rendering;
using Xunit;

namespace Gantry.Tests;

public sealed class ApplyConfirmationTests : IDisposable
{
    private const string ConfigPath = "/config";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("gantry-approval-");
    private readonly string _manifest;
    private readonly InMemoryTargetTransport _transport = new();
    private readonly InMemoryTarget _target;

    public ApplyConfirmationTests()
    {
        _manifest = Path.Combine(_directory.FullName, "gantry.solution.yaml");
        File.WriteAllText(_manifest, "name: test\nenvironments: [dev.yaml]");
        File.WriteAllText(Path.Combine(_directory.FullName, "dev.yaml"), """
            targets:
              - {id: selected, address: selected.example.test, os: linux}
              - {id: excluded, address: excluded.example.test, os: linux}
            """);
        _target = _transport.AddHost(new TargetHost("selected", "selected.example.test", TargetOs.Linux));
        _target.WithCommandResponses("finish", new CommandResult(0, "", ""));
        _target.ThrowOnUnhandledCommand = true;
        _target.Files[ConfigPath] = "old configuration\n"u8.ToArray();
    }

    [Theory]
    [InlineData("y", true)]
    [InlineData("n", false)]
    [InlineData("", false)]
    public async Task InteractiveApplyShowsOnePreflightAndWritesOnlyAfterApproval(string answer, bool approved)
    {
        using var output = new StringWriter();
        var console = new ScriptedConsole(output, interactive: true, answer, onFirstRead: () =>
        {
            Assert.Single(_target.Sessions);
            Assert.Equal("old configuration\n"u8.ToArray(), _target.Files[ConfigPath]);
            Assert.Contains("env: dev", output.ToString());
            Assert.Contains("Targets: selected", output.ToString());
            Assert.Contains("1 planned change(s), 1 deferred", output.ToString());
            Assert.Contains("new configuration", output.ToString());
            Assert.Contains("Pending command execution", output.ToString());
        });

        var exit = await CreateBuilder().RunAsync(console, output);

        Assert.True(exit == (approved ? 0 : 1), output.ToString());
        Assert.True(console.ReadCount > 0);
        Assert.Contains("Apply this plan?", output.ToString());
        Assert.DoesNotContain("excluded", output.ToString());
        Assert.Equal(approved ? 2 : 1, _target.Sessions.Count);
        Assert.Equal(approved ? "new configuration\n"u8.ToArray() : "old configuration\n"u8.ToArray(),
            _target.Files[ConfigPath]);
        if (!approved)
            Assert.Contains("APPLY_DECLINED", output.ToString());
    }

    [Theory]
    [InlineData("y", 0)]
    [InlineData("n", 1)]
    public async Task MatchingSavedPlanStillRequiresInteractiveConfirmation(string answer, int expectedExit)
    {
        var artifact = Path.Combine(_directory.FullName, "approved.json");
        using var output = new StringWriter();
        var console = new ScriptedConsole(output, interactive: true, answer, onFirstRead: () =>
        {
            Assert.Equal(2, _target.Sessions.Count);
            Assert.Equal("old configuration\n"u8.ToArray(), _target.Files[ConfigPath]);
        });

        var planned = await Builder("plan", "--out", artifact).RunAsync(console, output);
        Assert.True(planned == 0, output.ToString());
        var applied = await Builder("apply", "--approved-plan", artifact).RunAsync(console, output);

        Assert.Equal(expectedExit, applied);
        Assert.True(console.ReadCount > 0);
        Assert.Equal(expectedExit == 0 ? "new configuration\n"u8.ToArray() : "old configuration\n"u8.ToArray(),
            _target.Files[ConfigPath]);

        GantryHostBuilder Builder(string phase, string option, string path) =>
            GantryHost.CreateBuilder([phase, "configure", "--solution", _manifest, "--env", "dev", "--target", "selected", option, path])
                .DisableDefaultSshTransport()
                .AddTargetTransport(_ => _transport)
                .AddPipeline("configure", () => PipelineBuilder.Build("configure", pipeline =>
                    pipeline.WriteFile(pipeline.Platform.Linux(ConfigPath), "new configuration\n"u8.ToArray(), name: "Write config")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ApplyRequiresYesForNoninteractiveAndJsonRuns(bool interactive, bool json)
    {
        using var output = new StringWriter();
        using var jsonOutput = new StringWriter();
        var console = new ScriptedConsole(output, interactive, "y");

        var exit = await CreateBuilder(json ? ["--json"] : []).RunAsync(console, jsonOutput);

        Assert.Equal(1, exit);
        Assert.Equal(0, console.ReadCount);
        Assert.Empty(_target.Sessions);
        if (json)
        {
            Assert.Empty(output.ToString());
            using var summary = JsonDocument.Parse(jsonOutput.ToString());
            Assert.Equal("APPLY_CONFIRMATION_REQUIRED", summary.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString());
        }
        else
            Assert.Contains("APPLY_CONFIRMATION_REQUIRED", output.ToString());
    }

    [Fact]
    public async Task FailedPreflightDoesNotPrompt()
    {
        using var output = new StringWriter();
        var console = new ScriptedConsole(output, interactive: true, "y");
        var exit = await CreateBuilder().RunAsync(console, output,
            serviceFactory: new InMemoryServiceFactory(new InMemoryTargetTransport()));

        Assert.Equal(1, exit);
        Assert.Equal(0, console.ReadCount);
        Assert.Contains("TARGET_CONNECTION", output.ToString());
    }

    [Fact]
    public async Task CancellationDuringApprovalPreventsWritesEvenWhenTheCallbackReturnsTrue()
    {
        using var cancellation = new CancellationTokenSource();
        var environment = new EnvironmentConfig("dev") { Targets = [_target.Target] };
        var engine = new InMemoryServiceFactory(_transport).Create(environment, skipSecrets: false);
        var request = new EngineRequest(BuildPipeline(), environment)
        {
            ApproveApplyAsync = (plan, token) =>
            {
                Assert.Equal(cancellation.Token, token);
                Assert.Equal(["selected"], plan.TargetIds);
                cancellation.Cancel();
                return ValueTask.FromResult(true);
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.ApplyAsync(request, cancellationToken: cancellation.Token));

        Assert.Single(_target.Sessions);
        Assert.Equal("old configuration\n"u8.ToArray(), _target.Files[ConfigPath]);
    }

    [Theory]
    [InlineData(false, "APPLY_CONFIRMATION_UNSUPPORTED", 0)]
    [InlineData(true, "APPLY_CONFIRMATION_MISSING", 1)]
    public async Task CustomEnginesMustOptInAndCallApproval(bool supportsApproval, string diagnostic, int applyCalls)
    {
        using var output = new StringWriter();
        var console = new ScriptedConsole(output, interactive: true, "y");
        var engine = new EngineWithoutApproval(supportsApproval);

        var exit = await CreateBuilder().RunAsync(console, output, serviceFactory: engine);

        Assert.Equal(1, exit);
        Assert.Equal(0, console.ReadCount);
        Assert.Equal(applyCalls, engine.ApplyCalls);
        Assert.Contains(diagnostic, output.ToString());
    }

    private GantryHostBuilder CreateBuilder(params string[] args) =>
        GantryHost.CreateBuilder(["apply", "configure", "--solution", _manifest, "--target", "selected", .. args])
            .DisableDefaultSshTransport()
            .AddTargetTransport(_ => _transport)
            .AddPipeline("configure", BuildPipeline);

    private static Pipeline BuildPipeline() => PipelineBuilder.Build("configure", pipeline =>
    {
        pipeline.WriteFile(pipeline.Platform.Linux(ConfigPath), "new configuration\n"u8.ToArray(), name: "Write config");
        pipeline.ExecWrite(new ShellCommand("finish"), name: "Finish");
    });

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class EngineWithoutApproval(bool supportsApproval) : IGantryServiceFactory, IGantryEngine
    {
        public bool SupportsApplyApproval => supportsApproval;
        public int ApplyCalls { get; private set; }
        public IGantryEngine Create(EnvironmentConfig environment, bool skipSecrets) => this;

        public Task<CheckResult> CheckAsync(EngineRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlanResult> PlanAsync(EngineRequest request, IProgress<ExecutionEvent>? events,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ApplyResult> ApplyAsync(EngineRequest request, IProgress<ExecutionEvent>? events,
            CancellationToken cancellationToken)
        {
            ApplyCalls++;
            return Task.FromResult(new ApplyResult([], []));
        }
    }

    private sealed class ScriptedConsole(TextWriter output, bool interactive, string answer, Action? onFirstRead = null)
        : IAnsiConsole, IAnsiConsoleInput
    {
        private readonly IAnsiConsole _console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            Interactive = interactive ? InteractionSupport.Yes : InteractionSupport.No,
            // Spectre's GitHub profile overrides interactivity when it sees the runner environment.
            EnvironmentVariables = new Dictionary<string, string>(),
            Out = new AnsiConsoleOutput(output)
        });

        public int ReadCount { get; private set; }
        public Profile Profile => _console.Profile;
        public IAnsiConsoleCursor Cursor => _console.Cursor;
        public IAnsiConsoleInput Input => this;
        public IExclusivityMode ExclusivityMode => _console.ExclusivityMode;
        public RenderPipeline Pipeline => _console.Pipeline;

        public void Clear(bool home) => _console.Clear(home);
        public void Write(IRenderable renderable) => _console.Write(renderable);
        public void WriteAnsi(Action<AnsiWriter> action) => _console.WriteAnsi(action);
        public bool IsKeyAvailable() => ReadCount <= answer.Length;

        public ConsoleKeyInfo? ReadKey(bool intercept)
        {
            if (ReadCount == 0)
                onFirstRead?.Invoke();
            if (!IsKeyAvailable())
                throw new InvalidOperationException("The prompt exhausted the test input.");
            var index = ReadCount++;
            return index < answer.Length
                ? new ConsoleKeyInfo(answer[index], answer[index] == 'y' ? ConsoleKey.Y : ConsoleKey.N, false, false, false)
                : new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
        }

        public Task<ConsoleKeyInfo?> ReadKeyAsync(bool intercept, CancellationToken cancellationToken) =>
            Task.FromResult(ReadKey(intercept));
    }
}
