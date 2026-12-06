using System.Collections.Concurrent;
using System.Text.Json;
using Gantry.Cli;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Secrets;
using Gantry.Testing;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

[Collection(nameof(CliV02Tests))]
public sealed class ReconcileTests
{
    private const string Kind = "setting";
    private const string Name = "Ensure value";
    private const string Probe = "read-value";
    private const string Old = "previous";
    private const string Desired = "desired";
    private static readonly CommandResult Drift = new(0, Old, "");
    private static readonly CommandResult Current = new(0, Desired, "");
    private static readonly CommandResult Success = new(0, "", "");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanReportsDecisionWithoutBuildingOrExecutingApply(bool changed)
    {
        var fixture = new PipelineFixture().WithTarget(Target(),
            target => target.WithCommandResponse(Probe, changed ? Drift : Current));
        var pipeline = PipelineBuilder.Build("plan", graph =>
            graph.Reconcile(Kind, Name, new ShellCommand(Probe), Decide,
                (_, _) => throw new InvalidOperationException("Plan built an apply command.")));

        var plan = await fixture.PlanAsync(pipeline);

        plan.AssertSucceeded()
            .AssertStep("node", Name, changed ? PlanDisposition.Change : PlanDisposition.NoChange)
            .AssertReconcile("node", Name, Kind, changed);
        Assert.Equal(changed ? "Value differs." : "Value matches.", Assert.Single(plan.Steps).Summary);
        Assert.Equal(Probe, Assert.Single(fixture.Target("node").Commands).Script);
        Assert.Throws<InvalidOperationException>(() => plan.AssertReconcile("node", Name, Kind, !changed));
    }

    [Fact]
    public async Task ApplyUsesFreshProbeStateInsteadOfThePreflightState()
    {
        var fixture = new PipelineFixture().WithTarget(Target(), target => target
            .WithCommandResponses(Probe, Drift, new CommandResult(0, "fresh", ""))
            .WithCommandResponse("write-value fresh desired", Success));
        var pipeline = PipelineBuilder.Build("fresh state", graph =>
        {
            var desired = graph.Compute(() => Desired);
            graph.Reconcile(Kind, Name, new ShellCommand(Probe),
                (current, values) => new ReconcilePlan<string>(
                    current.StandardOutput != values.Read(desired), current.StandardOutput, current.StandardOutput),
                (state, values) => new ShellCommand($"write-value {state} {values.Read(desired)}"),
                dependencies: [desired]);
        });

        var apply = await fixture.ApplyAsync(pipeline);

        apply.AssertSucceeded().AssertChanged("node", Name).AssertReconcile("node", Name, Kind, true);
        Assert.Equal("fresh", Step(apply, Name).Summary);
        Assert.Equal(new[] { Probe, Probe, "write-value fresh desired" },
            fixture.Target("node").Commands.Select(command => command.Script));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyUsesDecisionToSkipOrRunAndResultCanReportNoChange(bool changed)
    {
        var fixture = new PipelineFixture().WithTarget(Target(), target => target
            .WithCommandResponses(Probe, Drift, changed ? Drift : Current)
            .WithCommandResponse("write-value", new CommandResult(0, "already current", "")));
        var pipeline = PipelineBuilder.Build("result", graph =>
        {
            var reconcile = graph.Reconcile(Kind, Name, new ShellCommand(Probe), Decide,
                (_, _) => new ShellCommand("write-value"),
                result: result => new ChangeResult(result.StandardOutput != "already current"));
            graph.Assert(graph.Compute(reconcile, result => !result.Changed));
        });

        var apply = await fixture.ApplyAsync(pipeline);

        apply.AssertSucceeded().AssertStep("node", Name, StepOutcome.Unchanged)
            .AssertReconcile("node", Name, Kind, false);
        fixture.Target("node").AssertCommandInvoked(Probe, 2);
        fixture.Target("node").AssertCommandInvoked("write-value", changed ? 1 : 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MappedResultPreservesRebootRequirement(bool rebootRequired)
    {
        var transport = new InMemoryTargetTransport();
        var target = Target();
        var host = transport.AddHost(target);
        host.WithCommandResponses(Probe, Drift).WithCommandResponses("write-value", Success);
        var boot = host.BootIdentity;
        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));
        var request = new EngineRequest(PipelineBuilder.Build("conditional reboot", graph =>
        {
            var change = graph.Reconcile(Kind, Name, new ShellCommand(Probe), Decide,
                (_, _) => new ShellCommand("write-value"),
                result: _ => new ChangeResult(true) { RebootRequired = rebootRequired });
            var reboot = graph.Compute(change, result => new ChangeResult(result.RebootRequired));
            graph.Reboot(ifChanged: [reboot], name: "Reboot");
        }), EnvironmentFor(target));

        var apply = await engine.ApplyAsync(request);

        apply.AssertSucceeded().AssertChanged("node", Name)
            .AssertStep("node", "Reboot", rebootRequired ? StepOutcome.Changed : StepOutcome.Unchanged);
        Assert.Equal(rebootRequired, host.BootIdentity != boot);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProbeExitCodeIsAvailableToDecisionButFailedApplyDoesNotMapResult(bool redacted)
    {
        const string write = "create-value";
        var resultCalls = 0;
        var fixture = new PipelineFixture().WithTarget(Target(), target => target
            .WithCommandResponse(Probe, new CommandResult(1, "", "missing"))
            .WithCommandResponse(write, new CommandResult(2, "", "write failed")));
        var pipeline = PipelineBuilder.Build("exit code", graph =>
            graph.Reconcile(Kind, Name, new ShellCommand(Probe),
                (current, _) => new ReconcilePlan<int>(current.ExitCode == 1, current.ExitCode),
                (state, _) =>
                {
                    Assert.Equal(1, state);
                    return new ShellCommand(write);
                }, result: _ =>
                {
                    resultCalls++;
                    return new ChangeResult(true);
                }, redacted: redacted));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertChanged("node", Name);
        var apply = await fixture.ApplyAsync(pipeline);

        Assert.False(apply.Succeeded);
        Assert.Equal(StepOutcome.Failed, Step(apply, Name).Outcome);
        apply.AssertReconcile("node", Name, Kind, null);
        var diagnostic = Assert.Single(apply.Diagnostics, diagnostic => diagnostic.Code == "RECONCILE_APPLY_FAILED");
        Assert.DoesNotContain("write failed", diagnostic.Message);
        if (redacted)
            Assert.DoesNotContain("Exit code: 2.", diagnostic.Message);
        else
            Assert.Contains("Exit code: 2.", diagnostic.Message);
        Assert.Equal(0, resultCalls);
        fixture.Target("node").AssertCommandInvoked(write, 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeResultTriggersServiceRestartRebootAndBranch(bool changed)
    {
        var target = Target();
        var transport = new InMemoryTargetTransport();
        var host = transport.AddHost(target);
        host.Services["app"] = ServiceState.Running;
        host.WithCommandResponses(Probe, changed ? Drift : Current)
            .WithCommandResponses("write-value", Success);
        var boot = host.BootIdentity;
        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));
        var request = new EngineRequest(PipelineBuilder.Build("consumers", graph =>
        {
            var reconcile = graph.Reconcile(Kind, Name, new ShellCommand(Probe), Decide,
                (_, _) => new ShellCommand("write-value"));
            graph.ServiceEnsure(graph.Platform.Linux(new SystemdServiceSpec("app")),
                restartOnChange: [reconcile], name: "Restart app");
            graph.When(graph.Compute(reconcile, change => change.Changed),
                then => then.Assert(true, name: "Changed branch"),
                otherwise => otherwise.Assert(true, name: "Unchanged branch"));
            graph.Reboot(ifChanged: [reconcile], name: "Reboot");
        }), EnvironmentFor(target));

        var apply = await engine.ApplyAsync(request);

        apply.AssertSucceeded()
            .AssertReconcile("node", Name, Kind, changed)
            .AssertStep("node", "Restart app", changed ? StepOutcome.Changed : StepOutcome.Unchanged)
            .AssertStep("node", "Reboot", changed ? StepOutcome.Changed : StepOutcome.Unchanged);
        Assert.Equal(StepOutcome.Unchanged, Step(apply, changed ? "Changed branch" : "Unchanged branch").Outcome);
        Assert.Equal(changed, host.BootIdentity != boot);
    }

    [Theory]
    [InlineData("command")]
    [InlineData("file")]
    [InlineData("reboot")]
    [InlineData("input")]
    [InlineData("reconcile")]
    public async Task PlanDefersProbeAfterPotentialMutationOrPendingInput(string prior)
    {
        var fixture = new PipelineFixture().WithTarget(Target(), target => target
            .WithCommandResponse("mutate", Success)
            .WithCommandResponse("prior-probe", Drift)
            .WithCommandResponse(Probe, Current));
        var pipeline = PipelineBuilder.Build("defer", graph =>
        {
            ValueRef? dependency = null;
            switch (prior)
            {
                case "command":
                    graph.ExecWrite(new ShellCommand("mutate"));
                    break;
                case "file":
                    graph.WriteFile(graph.Platform.Linux("/config"), "new"u8.ToArray());
                    break;
                case "reboot":
                    graph.Reboot();
                    break;
                case "input":
                    dependency = graph.WaitUntil(new ShellCommand("prior-probe"), _ => true,
                        TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(1));
                    break;
                case "reconcile":
                    graph.Reconcile(Kind, "First resource", new ShellCommand("prior-probe"), Decide,
                        (_, _) => new ShellCommand("mutate"));
                    break;
            }

            graph.Reconcile<string>(Kind, Name, new ShellCommand(Probe),
                (_, _) => throw new InvalidOperationException("Deferred decision was evaluated."),
                (_, _) => throw new InvalidOperationException("Deferred apply was built."),
                dependencies: dependency is null ? [] : [dependency]);
        });

        var plan = await fixture.PlanAsync(pipeline);

        plan.AssertSucceeded().AssertStep("node", Name, PlanDisposition.Deferred)
            .AssertReconcile("node", Name, Kind, null);
        fixture.Target("node").AssertCommandInvoked(Probe, 0);
        fixture.Target("node").AssertCommandInvoked("mutate", 0);
    }

    [Fact]
    public async Task UnchangedReconcileDoesNotDeferNextIndependentProbe()
    {
        var fixture = new PipelineFixture().WithTarget(Target(), target => target
            .WithCommandResponse(Probe, Current));
        var pipeline = PipelineBuilder.Build("independent", graph =>
        {
            graph.Reconcile(Kind, "First resource", new ShellCommand(Probe), Decide,
                (_, _) => throw new InvalidOperationException());
            graph.Reconcile(Kind, Name, new ShellCommand(Probe), Decide,
                (_, _) => throw new InvalidOperationException());
        });

        var plan = await fixture.PlanAsync(pipeline);

        plan.AssertSucceeded().AssertReconcile("node", "First resource", Kind, false)
            .AssertReconcile("node", Name, Kind, false);
        fixture.Target("node").AssertCommandInvoked(Probe, 2);
    }

    [Fact]
    public async Task ReconcileDefersUntilControllerActionProducesDeclaredDependency()
    {
        var fixture = new PipelineFixture().WithTarget(Target(), target => target
            .WithCommandResponse(Probe, Drift)
            .WithCommandResponse("write-value previous desired", Success));
        var pipeline = PipelineBuilder.Build("controller dependency", graph =>
        {
            var desired = graph.LocalAction(_ => ValueTask.FromResult(Desired), name: "Get desired value");
            graph.Reconcile(Kind, Name, new ShellCommand(Probe),
                (current, values) => new ReconcilePlan<string>(current.StandardOutput != values.Read(desired),
                    current.StandardOutput, "Value differs."),
                (state, values) => new ShellCommand($"write-value {state} {values.Read(desired)}"),
                dependencies: [desired]);
        });

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, null);
        fixture.Target("node").AssertCommandInvoked(Probe, 0);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, true);
        fixture.Target("node").AssertCommandInvoked(Probe, 1);
        fixture.Target("node").AssertCommandInvoked("write-value previous desired", 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconcileParticipatesInControllerSummarySuppression(bool redactReconcile)
    {
        const string sensitive = "unpatterned-controller-data";
        var fixture = new PipelineFixture().WithTarget(Target(), target => target.WithCommandResponse(Probe, Current));
        var pipeline = PipelineBuilder.Build("controller redaction", graph =>
        {
            var input = graph.LocalRead(_ => ValueTask.FromResult(sensitive), redacted: !redactReconcile);
            graph.ReadExec(new ShellCommand(Probe), name: "Independent probe");
            graph.Reconcile(Kind, Name, new ShellCommand(Probe),
                (_, values) => new ReconcilePlan<string>(false, Desired, values.Read(input)),
                (_, _) => throw new InvalidOperationException(), dependencies: [input], redacted: redactReconcile);
        });

        var plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, false);
        var apply = (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, Kind, false);
        Assert.All(plan.Steps, step => Assert.Null(step.Summary));
        Assert.All(apply.Steps, step => Assert.Null(step.Summary));
        Assert.True(Assert.Single(plan.Steps, step => step.IsController).IsController);
        Assert.True(Assert.Single(apply.Steps, step => step.IsController).IsController);
    }

    [Fact]
    public void CheckerValidatesSelectedPlatformAndDeclaredDependencies()
    {
        var linux = Target();
        var windows = new TargetHost("windows", "windows", TargetOs.Windows);
        var env = EnvironmentFor(linux, windows);
        var profile = PipelineBuilder.Build("platform", graph =>
            graph.Reconcile(Kind, Name, graph.Platform.Linux(new ShellCommand(Probe)), Decide,
                (_, _) => new ShellCommand("write-value")));
        var checker = new PipelineChecker();
        var request = new EngineRequest(profile, env);
        Assert.Contains(checker.Check(request).Diagnostics, diagnostic => diagnostic.Code == "PLATFORM_MISSING");
        Assert.True(checker.Check(request with { TargetFilter = "node" }).Succeeded);

        var outside = new PipelineBuilder("outside").Compute(() => Desired);
        var undefined = PipelineBuilder.Build("undefined", graph =>
            graph.Reconcile(Kind, Name, new ShellCommand(Probe),
                (result, values) => new ReconcilePlan<string>(true, values.Read(outside)),
                (_, _) => new ShellCommand("write-value"), dependencies: [outside]));
        Assert.Contains(checker.Check(new EngineRequest(undefined, env)).Diagnostics,
            diagnostic => diagnostic.Code == "VALUE_UNDEFINED");
    }

    [Fact]
    public async Task DecisionCannotReadUndeclaredDependency()
    {
        var fixture = new PipelineFixture().WithTarget(Target(),
            target => target.WithCommandResponse(Probe, Current));
        var pipeline = PipelineBuilder.Build("undeclared", graph =>
        {
            var value = graph.Compute(() => Desired);
            graph.Reconcile(Kind, Name, new ShellCommand(Probe),
                (result, values) => new ReconcilePlan<string>(false, values.Read(value)),
                (_, _) => new ShellCommand("write-value"));
        });

        var plan = await fixture.PlanAsync(pipeline);

        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Code == "RECONCILE_DEPENDENCY");
    }

    [Theory]
    [InlineData("BAD-NAME", "value")]
    [InlineData("GOOD_NAME", "invalid\0value")]
    public async Task CheckerAndApplyRejectInvalidCommandEnvironment(string key, string value)
    {
        var invalid = new ShellCommand("write-value", new Dictionary<string, string> { [key] = value });
        var probePipeline = PipelineBuilder.Build("invalid probe", graph =>
            graph.Reconcile(Kind, Name, invalid, Decide, (_, _) => new ShellCommand("write-value")));
        var check = new PipelineChecker().Check(new EngineRequest(probePipeline, EnvironmentFor(Target())));
        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "RECONCILE_PROBE");

        var fixture = new PipelineFixture().WithTarget(Target(), target => target.WithCommandResponse(Probe, Drift));
        var applyPipeline = PipelineBuilder.Build("invalid apply", graph =>
            graph.Reconcile(Kind, Name, new ShellCommand(Probe), Decide, (_, _) => invalid));
        var apply = await fixture.ApplyAsync(applyPipeline);

        Assert.False(apply.Succeeded);
        Assert.Contains(apply.Diagnostics, diagnostic => diagnostic.Code == "RECONCILE_APPLY");
        fixture.Target("node").AssertCommandInvoked("write-value", 0);
    }

    [Theory]
    [InlineData("  first\r\n\t second\0third ", "first second third")]
    [InlineData(" \t\r\n\0", null)]
    [InlineData("", null)]
    public async Task DecisionSummaryIsNormalizedBeforeRecording(string summary, string? expected)
    {
        var fixture = new PipelineFixture().WithTarget(Target(), target => target.WithCommandResponse(Probe, Current));
        var pipeline = PipelineBuilder.Build("summary", graph =>
            graph.Reconcile(Kind, Name, new ShellCommand(Probe),
                (_, _) => new ReconcilePlan<string>(false, Desired, summary),
                (_, _) => throw new InvalidOperationException()));

        var plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded();
        var apply = (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        Assert.Equal(expected, Assert.Single(plan.Steps).Summary);
        Assert.Equal(expected, Assert.Single(apply.Steps).Summary);
    }

    [Fact]
    public async Task DecisionSummaryRedactsRegisteredSecretBeforeTruncation()
    {
        const string secret = "unpatterned-fixture-credential";
        const string path = "/credential";
        var reference = new SecretRef("vault", "credential");
        var fixture = new PipelineFixture().WithSecret(reference, secret)
            .WithTarget(Target(), target => target.WithFile(path, secret).WithCommandResponse(Probe, Current));
        var pipeline = PipelineBuilder.Build("summary", graph =>
        {
            graph.WriteSecretFile(graph.Platform.Linux(path), reference,
                graph.Platform.Linux(new PosixFileAccess(null, null,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead)));
            graph.Reconcile(Kind, Name, new ShellCommand(Probe),
                (_, _) => new ReconcilePlan<string>(false, Desired, new string('x', 236) + secret + " end"),
                (_, _) => throw new InvalidOperationException());
        });

        var plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded();
        var apply = (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        foreach (var summary in new[] { plan.Steps.Single(step => step.Path[^1] == Name).Summary, Step(apply, Name).Summary })
        {
            Assert.NotNull(summary);
            Assert.Equal(240, summary.Length);
            Assert.EndsWith("…", summary);
            Assert.DoesNotContain(secret[..3], summary);
        }
    }

    [Fact]
    public void InspectionRedactsReconcileKindAndAllNodeLabelsInBothFormats()
    {
        const string token = "ghp_exampletargettoken1234567890";
        var pipeline = PipelineBuilder.Build($"show-{token}", graph =>
        {
            var resource = graph.Reconcile($"setting-{token}", $"resource-{token}", new ShellCommand(Probe), Decide,
                (_, _) => new ShellCommand("write-value"));
            graph.Compute(resource, change => change.Changed);
            graph.LocalRead(_ => ValueTask.FromResult(true), name: $"local-{token}");
            graph.Scope(new AllTargets(), scope =>
                scope.Session($"session-{token}", init =>
                        init.WaitUntil(new ShellCommand(Probe), _ => true, TimeSpan.FromSeconds(1),
                            TimeSpan.FromSeconds(2), name: $"wait-{token}"),
                    body => body.When(true, then => then.Assert(true, name: $"assert-{token}"),
                        name: $"when-{token}")),
                name: $"scope-{token}");
        });
        var request = new EngineRequest(pipeline, EnvironmentFor(Target()));
        Assert.True(new PipelineChecker().Check(request).Succeeded);
        var inspection = PipelineInspector.Inspect(request);
        Assert.Equal("show-[redacted]", inspection.Pipeline);
        var inspected = Assert.Single(inspection.Tree, node => node.Kind == "reconcile");
        Assert.Equal("setting-[redacted]", inspected.ReconcileKind);
        Assert.Equal("resource-[redacted]", inspected.Name);
        Assert.Equal("Compute from resource-[redacted]", Assert.Single(inspection.Tree, node => node.Kind == "compute").Name);
        using var terminal = new StringWriter();
        using var output = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(terminal)
        });
        console.Profile.Width = 160;
        new SpectreRenderer(console).Render(inspection, []);
        new JsonEventRenderer(output).Render(inspection, [], TimeSpan.Zero);
        Assert.DoesNotContain(token, terminal.ToString());
        Assert.DoesNotContain(token, output.ToString());
        Assert.Contains("setting-[redacted] resource-[redacted]", terminal.ToString());
        Assert.Contains("Compute from resource-[redacted]", terminal.ToString());
        Assert.Contains("Compute from resource-[redacted]", output.ToString());
    }

    [Fact]
    public async Task DeferredConditionalBranchRetainsReconcileMetadata()
    {
        var fixture = new PipelineFixture().WithTarget(Target(), target => target
            .WithCommandResponse(Probe, Current));
        var pipeline = PipelineBuilder.Build("pending branch", graph =>
        {
            var pending = graph.WaitUntil(new ShellCommand("wait"), _ => true,
                TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(1));
            graph.When(graph.Compute(pending, result => result.ExitCode == 0),
                then => then.Reconcile(Kind, Name, new ShellCommand(Probe), Decide,
                    (_, _) => new ShellCommand("write-value")));
        });

        var plan = await fixture.PlanAsync(pipeline);

        plan.AssertSucceeded().AssertStep("node", Name, PlanDisposition.Deferred)
            .AssertReconcile("node", Name, Kind, null);
        fixture.Target("node").AssertCommandInvoked(Probe, 0);
    }

    [Fact]
    public async Task PlatformProbeIsSelectedForEachTarget()
    {
        var fixture = new PipelineFixture()
            .WithTarget(Target(), target => target.WithCommandResponse("linux-probe", Current))
            .WithTarget(new TargetHost("windows", "windows", TargetOs.Windows),
                target => target.WithCommandResponse("windows-probe", Drift)
                    .WithCommandResponse("write-value", Success));
        var pipeline = PipelineBuilder.Build("platform", graph =>
            graph.Reconcile(Kind, Name, graph.Platform.Select(
                new ShellCommand("linux-probe"), new ShellCommand("windows-probe")), Decide,
                (_, _) => new ShellCommand("write-value")));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertReconcile("node", Name, Kind, false).AssertReconcile("windows", Name, Kind, true);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertReconcile("node", Name, Kind, false).AssertReconcile("windows", Name, Kind, true);
        fixture.Target("node").AssertCommandInvoked("linux-probe", 3);
        fixture.Target("windows").AssertCommandInvoked("windows-probe", 3);
        fixture.Target("node").AssertCommandInvoked("write-value", 0);
        fixture.Target("windows").AssertCommandInvoked("write-value", 1);
    }

    [Fact]
    public async Task FixtureIdempotencyAfterConvergence()
    {
        var fixture = new PipelineFixture().WithTarget(Target(), target => target
            .WithCommandResponses(Probe, Drift, Drift, Current)
            .WithCommandResponse("write-value", Success));
        var pipeline = PipelineBuilder.Build("idempotent", graph =>
            graph.Reconcile(Kind, Name, new ShellCommand(Probe), Decide,
                (_, _) => new ShellCommand("write-value")));

        var second = await fixture.AssertIdempotentAsync(pipeline);

        second.AssertReconcile("node", Name, Kind, false);
        fixture.Target("node").AssertCommandInvoked(Probe, 4);
        fixture.Target("node").AssertCommandInvoked("write-value", 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenderersExposeReconcileMetadataAndSanitizeDisplay(bool redacted)
    {
        const string kind = "setting[custom]";
        const string name = "Ensure [value]";
        const string token = "ghp_exampletargettoken1234567890";
        const string summary = "marker ##[sample] :: text " + token;
        const string safeSummary = "marker ##[sample] :: text [redacted]";
        const string privateState = "private-state-never-display";
        var previous = Environment.GetEnvironmentVariable("GITHUB_ACTIONS");
        Environment.SetEnvironmentVariable("GITHUB_ACTIONS", "true");
        try
        {
            var transport = new InMemoryTargetTransport();
            var host = transport.AddHost(Target());
            host.WithCommandResponses(Probe, Drift).WithCommandResponses("write-value", Success);
            var engine = new GantryEngine(transport, new CompositeSecretResolver([]));
            var request = new EngineRequest(PipelineBuilder.Build("render", graph =>
            {
                graph.Reconcile(kind, name, new ShellCommand(Probe),
                    (_, _) => new ReconcilePlan<string>(true, privateState, summary),
                    (_, _) => new ShellCommand("write-value"), redacted: redacted);
                graph.Reconcile(kind, "Pending then unchanged", new ShellCommand(Probe),
                    (_, _) => new ReconcilePlan<string>(false, privateState, summary),
                    (_, _) => throw new InvalidOperationException("No change must not build apply."), redacted: redacted);
            }), EnvironmentFor(host.Target));
            using var terminal = new StringWriter();
            using var json = new StringWriter();
            var console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = InteractionSupport.No,
                Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
                Out = new AnsiConsoleOutput(terminal)
            });
            console.Profile.Width = 160;
            var spectre = new SpectreRenderer(console);
            var jsonRenderer = new JsonEventRenderer(json);
            var events = new Recorder(spectre, jsonRenderer);

            var inspection = PipelineInspector.Inspect(request);
            Assert.Equal(kind, Assert.Single(inspection.Tree, node => node.Name == name).ReconcileKind);
            spectre.Render(inspection, []);
            jsonRenderer.Render(inspection, [], TimeSpan.Zero);
            var plan = await engine.PlanAsync(request, events);
            plan.AssertSucceeded().AssertReconcile("node", name, kind, true)
                .AssertReconcile("node", "Pending then unchanged", kind, null);
            var apply = await engine.ApplyAsync(request, events);
            apply.AssertSucceeded().AssertReconcile("node", name, kind, true)
                .AssertReconcile("node", "Pending then unchanged", kind, false);
            spectre.Render(plan, TimeSpan.Zero);
            spectre.Render(apply, TimeSpan.Zero);
            jsonRenderer.Render(plan, TimeSpan.Zero);
            jsonRenderer.Render(apply, TimeSpan.Zero);

            var output = terminal.ToString();
            Assert.Contains("reconcile: setting[custom] Ensure [value]", output);
            Assert.Contains("setting[custom]: Ensure [value] changed (provisional)", output);
            Assert.Contains("setting[custom]: Pending then unchanged pending", output);
            Assert.Contains("setting[custom]: Pending then unchanged no change", output);
            Assert.DoesNotContain("##[", output);
            Assert.DoesNotContain(privateState, output);
            Assert.DoesNotContain(token, output);
            var serialized = json.ToString();
            Assert.DoesNotContain("##[", serialized);
            Assert.DoesNotContain(privateState, serialized);
            Assert.DoesNotContain(token, serialized);
            if (redacted)
            {
                Assert.DoesNotContain("marker", output);
                Assert.DoesNotContain("marker", serialized);
                Assert.DoesNotContain("marker", JsonSerializer.Serialize(new { plan, apply, events = events.Items }));
            }
            else
                Assert.Contains("marker ##\\u005Bsample] :\\u003A text", output);

            var records = serialized.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
            {
                using var document = JsonDocument.Parse(line);
                return document.RootElement.Clone();
            }).ToArray();
            var show = Assert.Single(records, entry => entry.GetProperty("type").GetString() == "summary" &&
                entry.GetProperty("phase").GetString() == "show");
            var inspected = Assert.Single(show.GetProperty("tree").EnumerateArray(), node =>
                node.GetProperty("name").GetString() == name);
            Assert.Equal(kind, inspected.GetProperty("reconcileKind").GetString());

            foreach (var phase in new[] { "plan", "apply" })
            {
                var result = Assert.Single(records, entry => entry.GetProperty("type").GetString() == "summary" &&
                    entry.GetProperty("phase").GetString() == phase);
                var steps = result.GetProperty("steps").EnumerateArray().ToArray();
                foreach (var step in steps)
                {
                    var path = step.GetProperty("path").EnumerateArray().Last().GetString();
                    Assert.Equal(kind, step.GetProperty("reconcileKind").GetString());
                    var completions = records.Where(entry =>
                        entry.GetProperty("type").GetString() == "event" &&
                        entry.GetProperty("kind").GetString() == "stepCompleted" &&
                        entry.GetProperty("phase").GetString() == phase &&
                        entry.GetProperty("path").EnumerateArray().Last().GetString() == path).ToArray();
                    // Apply performs a fresh preflight plan, so each plan completion occurs twice.
                    Assert.Equal(phase == "plan" ? 2 : 1, completions.Length);
                    foreach (var record in completions.Prepend(step))
                    {
                        Assert.Equal(kind, record.GetProperty("reconcileKind").GetString());
                        if (path != name && phase == "plan")
                            Assert.False(record.TryGetProperty("changed", out _));
                        else
                            Assert.Equal(path == name, record.GetProperty("changed").GetBoolean());
                        if (!redacted && path == name)
                            Assert.Equal(safeSummary, record.GetProperty("summary").GetString());
                    }
                }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITHUB_ACTIONS", previous);
        }
    }

    private static ReconcilePlan<string> Decide(CommandResult current, IValueReader _) =>
        new(current.StandardOutput != Desired, current.StandardOutput,
            current.StandardOutput != Desired ? "Value differs." : "Value matches.");

    private static TargetHost Target() => new("node", "node", TargetOs.Linux);
    private static EnvironmentConfig EnvironmentFor(params TargetHost[] targets) => new("test") { Targets = targets };
    private static AppliedStep Step(ApplyResult result, string name) => Assert.Single(result.Steps, step => step.Path[^1] == name);

    private sealed class Recorder(params IProgress<ExecutionEvent>[] renderers) : IProgress<ExecutionEvent>
    {
        public ConcurrentQueue<ExecutionEvent> Items { get; } = new();

        public void Report(ExecutionEvent value)
        {
            Items.Enqueue(value);
            foreach (var renderer in renderers)
                renderer.Report(value);
        }
    }
}
