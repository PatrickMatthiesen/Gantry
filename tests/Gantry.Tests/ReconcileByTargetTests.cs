using System.Collections.Concurrent;
using System.Collections.Immutable;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Secrets;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class ReconcileByTargetTests
{
    private const string Kind = "packages";
    private const string Name = "Ensure packages";
    private const string ApplyFailureMessage = "The reconcile apply command returned a nonzero exit code.";
    private static readonly CommandResult Success = new(0, "", "");

    [Fact]
    public async Task ApplyUsesTheCheckedVariantAndItsOutputInsideAnElevatedSession()
    {
        var apt = Target("debian", "apt");
        var dnf = Target("fedora", "dnf");
        var transport = new InMemoryTargetTransport();
        var aptCommands = TrackCommands(transport.AddHost(apt));
        var dnfCommands = TrackCommands(transport.AddHost(dnf));
        var builds = new List<string>();
        var checkedTargets = new HashSet<string>();
        var pipeline = PipelineBuilder.Build("install", graph => graph.ElevatedSession("root", session =>
        {
            var change = session.ReconcileByTarget(Kind, Name, new Dictionary<string, Action<StepBuilder>>
            {
                ["apt"] = step =>
                {
                    builds.Add("apt");
                    step.Reconcile("apt", "APT install", step.Platform.Linux(new ShellCommand("apt probe")),
                        (probe, _) => new ReconcilePlan<int>(true, probe.ExitCode, "APT summary"),
                        (state, _) => new ShellCommand($"apt install {state}"),
                        redacted: true, result: _ => new ChangeResult(false) { RebootRequired = true });
                },
                ["dnf"] = step =>
                {
                    builds.Add("dnf");
                    step.Reconcile("dnf", "DNF install", step.Platform.Linux(new ShellCommand("dnf probe")),
                        (probe, _) => new ReconcilePlan<string>(true, probe.StandardOutput, "DNF summary"),
                        (state, _) => new ShellCommand($"dnf install {state}"));
                }
            }, target => checkedTargets.Add(target.Id) ? target.PackageManager : throw new InvalidOperationException());
            session.Assert(session.Compute(change, result => result.Changed != result.RebootRequired));
        }));

        Assert.Equal(new[] { "apt", "dnf" }, builds);
        var result = await new GantryEngine(transport, new CompositeSecretResolver([]))
            .ApplyAsync(new EngineRequest(pipeline, Inventory(apt, dnf)));

        result.AssertSucceeded().AssertReconcile(apt.Id, Name, Kind, false).AssertReconcile(dnf.Id, Name, Kind, true);
        Assert.Equal(2, checkedTargets.Count);
        Assert.Equal(2, builds.Count);
        Assert.Null(Assert.Single(result.Steps, step => step.Path[^1] == Name && step.TargetId == apt.Id).Summary);
        Assert.Equal("DNF summary", Assert.Single(result.Steps, step => step.Path[^1] == Name && step.TargetId == dnf.Id).Summary);
        Assert.Equal(new[] { "apt probe", "apt probe", "apt install 3" }, aptCommands);
        Assert.Equal(new[] { "dnf probe", "dnf probe", "dnf install available" }, dnfCommands);
    }

    [Theory]
    [InlineData("matched", true)]
    [InlineData("unmatched", true)]
    [InlineData("blank", true)]
    [InlineData("oversized", true)]
    [InlineData("control", true)]
    [InlineData("format", true)]
    [InlineData("line separator", true)]
    [InlineData("redacted", false)]
    [InlineData("secret probe", false)]
    [InlineData("secret apply", false)]
    [InlineData("secret controller", false)]
    public async Task ApplyFailureReportsOnlyValidMatchingHintsWhenUnsuppressed(string scenario, bool showExitCode)
    {
        const int exitCode = 73;
        const string guidance = "The installer exceeded its time limit.";
        const string stdout = "private installer stdout";
        const string stderr = "private installer stderr";
        var hint = scenario switch
        {
            "blank" => " ",
            "oversized" => new string('x', 241),
            "control" => $"{guidance}\nInjected line",
            "format" => $"\u202e{guidance}",
            "line separator" => $"{guidance}\u2028Injected line",
            _ => guidance
        };
        var secret = new SecretRef("vault", "installer-secret");
        var bindings = new Dictionary<string, SecretRef> { ["SECRET_FILE"] = secret };
        var probe = new ShellCommand("probe")
        {
            ReconcileFailureHints = ImmutableDictionary<int, string>.Empty.Add(exitCode, "Probe guidance."),
            SecretBindings = scenario == "secret probe" ? bindings : null
        };
        var apply = new ShellCommand("apply")
        {
            ReconcileFailureHints = ImmutableDictionary<int, string>.Empty.Add(scenario == "unmatched" ? 74 : exitCode, hint),
            SecretBindings = scenario == "secret apply" ? bindings : null
        };
        var pipeline = PipelineBuilder.Build("install", graph =>
        {
            if (scenario == "secret controller")
                graph.LocalRead(_ => ValueTask.FromResult("private controller value"), redacted: true);

            graph.ReconcileByTarget(Kind, Name, new Dictionary<string, Action<StepBuilder>>
            {
                ["apt"] = step => step.Reconcile(Kind, Name, step.Platform.Linux(probe),
                    (_, _) => new ReconcilePlan<int>(true, 0), (_, _) => apply, redacted: scenario == "redacted")
            }, target => target.PackageManager);
        });
        var fixture = new PipelineFixture().WithTarget(Target("debian", "apt"), host => host
            .WithCommandResponse(probe.Script, new CommandResult(exitCode, "", ""))
            .WithCommandResponse(apply.Script, new CommandResult(exitCode, stdout, stderr)))
            .WithSecret(secret, "test secret value");

        var result = await fixture.ApplyAsync(pipeline);

        Assert.False(result.Succeeded);
        var diagnostic = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Code == "RECONCILE_APPLY_FAILED");
        var expected = showExitCode ? $"{ApplyFailureMessage} Exit code: {exitCode}." : ApplyFailureMessage;
        if (scenario == "matched")
            expected += $" {guidance}";
        Assert.EndsWith(expected, diagnostic.Message);
        Assert.DoesNotContain("Probe guidance.", diagnostic.Message);
        Assert.DoesNotContain(stdout, diagnostic.Message);
        Assert.DoesNotContain(stderr, diagnostic.Message);
    }

    [Fact]
    public async Task ExecWriteFailureIgnoresReconcileHints()
    {
        const string hint = "The installer exceeded its time limit.";
        var command = new ShellCommand("write")
        {
            ReconcileFailureHints = ImmutableDictionary<int, string>.Empty.Add(73, hint)
        };
        var pipeline = PipelineBuilder.Build("write", graph => graph.ExecWrite(command));
        var fixture = new PipelineFixture().WithTarget(Target("debian", "apt"), host => host
            .WithCommandResponse(command.Script, new CommandResult(73, "", "")));

        var result = await fixture.ApplyAsync(pipeline);

        Assert.False(result.Succeeded);
        var diagnostic = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Code == "EXEC_WRITE_FAILED");
        Assert.EndsWith("The write command returned a nonzero exit code.", diagnostic.Message);
        Assert.DoesNotContain(hint, diagnostic.Message);
    }

    [Fact]
    public async Task PlanDefersTheReconcileWhenSessionInitializationMutates()
    {
        var target = Target("debian", "apt");
        var fixture = new PipelineFixture().WithTarget(target);
        var pipeline = PipelineBuilder.Build("install", graph => graph.ElevatedSession("root",
            session => session.ReconcileByTarget(Kind, Name, Variants(), host => host.PackageManager),
            init: session => session.Exec("initialize")));

        var plan = await fixture.PlanAsync(pipeline);

        plan.AssertSucceeded().AssertStep(target.Id, Name, PlanDisposition.Deferred)
            .AssertReconcile(target.Id, Name, Kind, null);
        Assert.Null(Assert.Single(plan.Steps, step => step.Path[^1] == Name).ReconcileDetails);
        Assert.Empty(fixture.Target(target.Id).Commands);
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(false, true, null)]
    [InlineData(false, false, "Pending a prior operation.")]
    [InlineData(false, true, "Pending a prior operation.")]
    [InlineData(true, false, "Pending condition.")]
    [InlineData(true, true, "Pending condition.")]
    public async Task PlanHidesRedactedAndSecretBoundDetails(bool conditional, bool bindSecret, string? reason)
    {
        var secret = new SecretRef("vault", "probe-secret");
        var probe = new ShellCommand("probe")
        {
            SecretBindings = bindSecret ? new Dictionary<string, SecretRef> { ["SECRET_FILE"] = secret } : null
        };
        var variants = new Dictionary<string, Action<StepBuilder>>
        {
            ["apt"] = step => step.Reconcile(Kind, "Private variant name", "Private plan details", step.Platform.Linux(probe),
                (_, _) => new ReconcilePlan<int>(false, 0), (_, _) => new ShellCommand("apply"),
                redacted: !bindSecret)
        };
        var target = Target("debian", "apt");
        var fixture = new PipelineFixture().WithTarget(target, host => host.WithCommandResponse("probe", Success))
            .WithSecret(secret, "test secret value");
        var pipeline = PipelineBuilder.Build("install", graph =>
        {
            if (reason is null)
            {
                graph.ReconcileByTarget(Kind, Name, variants, host => host.PackageManager);
                return;
            }

            var prior = graph.ExecWrite(new ShellCommand("prepare packages"));
            if (conditional)
                graph.When(graph.Compute(prior, result => result.ExitCode == 0),
                    body => body.ReconcileByTarget(Kind, Name, variants, host => host.PackageManager));
            else
                graph.ReconcileByTarget(Kind, Name, variants, host => host.PackageManager);
        });

        var plan = await fixture.PlanAsync(pipeline);

        plan.AssertSucceeded().AssertReconcile(target.Id, Name, Kind, reason is null ? false : null);
        var step = Assert.Single(plan.Steps, step => step.Path[^1] == Name);
        Assert.Equal(reason is null ? PlanDisposition.NoChange : PlanDisposition.Deferred, step.Disposition);
        Assert.Equal(reason, step.Summary);
        Assert.Null(step.ReconcileDetails);
        if (reason is null)
            Assert.Single(fixture.Target(target.Id).Commands);
        else
            Assert.Empty(fixture.Target(target.Id).Commands);
    }

    [Theory]
    [InlineData("missing", "RECONCILE_VARIANT")]
    [InlineData("unknown", "RECONCILE_VARIANT")]
    [InlineData("throw", "RECONCILE_VARIANT")]
    [InlineData("empty", "RECONCILE_VARIANT")]
    [InlineData("platform", "PLATFORM_MISSING")]
    public async Task CheckRejectsUnusableSelectionsWithAHostDiagnostic(string scenario, string code)
    {
        const string privateValue = "private-selector-value";
        const string hint = "Check that the inventory selects a configured variant.";
        var target = Target("affected-host", scenario is "unknown" or "throw" ? privateValue : "apt",
            scenario == "platform" ? TargetOs.Windows : TargetOs.Linux);
        var pipeline = PipelineBuilder.Build("check", graph => graph.ReconcileByTarget(Kind, Name,
            scenario == "empty" ? new Dictionary<string, Action<StepBuilder>>() : Variants(),
            host => scenario switch
            {
                "missing" => null,
                "throw" => throw new InvalidOperationException(host.PackageManager),
                _ => host.PackageManager
            }, selectionHint: scenario == "missing" ? null : hint));
        var transport = new InMemoryTargetTransport();
        var host = transport.AddHost(target);
        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));

        var result = await engine.CheckAsync(new EngineRequest(pipeline, Inventory(target)));

        Assert.False(result.Succeeded);
        var diagnostic = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Code == code);
        Assert.Contains(target.Id, diagnostic.Message);
        Assert.DoesNotContain(privateValue, diagnostic.Message);
        if (scenario is "missing" or "platform")
            Assert.DoesNotContain(hint, diagnostic.Message);
        else
            Assert.EndsWith(hint, diagnostic.Message);
        Assert.Empty(host.Sessions);
    }

    [Fact]
    public void VariantsMustContainOneStaticDependencyFreeReconcile()
    {
        var graph = new PipelineBuilder("invalid variants");
        var input = graph.Compute(() => new ShellCommand("dynamic probe"));
        Action<StepBuilder>[] invalid =
        [
            _ => { },
            step => step.Assert(true),
            step =>
            {
                AddReconcile(step);
                AddReconcile(step);
            },
            step => step.Reconcile(Kind, Name, input, (_, _) => new ReconcilePlan<int>(false, 0),
                (_, _) => new ShellCommand("apply")),
            step => step.Reconcile(Kind, Name, new ShellCommand("probe"), (_, _) => new ReconcilePlan<int>(false, 0),
                (_, _) => new ShellCommand("apply"), dependencies: [input])
        ];

        foreach (var build in invalid)
            Assert.Throws<ArgumentException>(() => graph.ReconcileByTarget(Kind, Name,
                new Dictionary<string, Action<StepBuilder>> { ["apt"] = build }, host => host.PackageManager));
    }

    [Fact]
    public void PackageManagerInheritsAcrossProjectLayersAndStaysUnsetForOtherTargets()
    {
        using var files = new InventoryFiles();
        files.Write("gantry.solution.yaml", "name: example");
        files.Write("environments/dev.yaml", """
            targets:
              - {id: first, address: first, os: linux, packageManager: apt}
              - {id: second, address: second, os: linux}
              - {id: third, address: third, os: linux, packageManager: apt}
            """);
        files.Write("projects/apps/config.yaml", "targets: [{id: first, groups: [apps]}, {id: third, packageManager: dnf}]");
        files.Write("projects/apps/envs/dev.yaml", "targets: [{id: first, packageManager: dnf}, {id: third, groups: [apps]}]");

        var environment = Assert.Single(new SolutionLoader().Load(files.Root).Environments);
        var project = environment.ProjectConfigs["apps"].Targets.ToDictionary(target => target.Id);

        Assert.Equal("apt", Assert.Single(environment.Targets, target => target.Id == "first").PackageManager);
        Assert.Equal("dnf", project["first"].PackageManager);
        Assert.Null(project["second"].PackageManager);
        Assert.Equal("dnf", project["third"].PackageManager);
    }

    [Theory]
    [InlineData("'apt install'")]
    [InlineData("'/usr/bin/apt'")]
    [InlineData("null")]
    [InlineData("12")]
    [InlineData("[apt]")]
    public void PackageManagerMustBeASimpleName(string value)
    {
        using var files = new InventoryFiles();
        var file = files.Write("dev.yaml", $"targets: [{{id: demo, address: demo, os: linux, packageManager: {value}}}]");

        var error = Assert.Throws<SolutionLoadException>(() => new SolutionLoader().LoadEnvironment(file));

        Assert.Equal("YAML_INVALID", error.Diagnostic.Code);
        Assert.Equal(file, error.Diagnostic.FilePath);
        Assert.Contains("packageManager", error.Diagnostic.Message);
    }

    private static ConcurrentQueue<string> TrackCommands(InMemoryTarget host)
    {
        var commands = new ConcurrentQueue<string>();
        host.ThrowOnUnhandledCommand = true;
        host.CommandHandler = (session, command, _) =>
        {
            Assert.True(session.Target.Elevate);
            Assert.Equal("root", session.Name);
            commands.Enqueue(command.Script);
            return ValueTask.FromResult<CommandResult?>(command.Script switch
            {
                "apt probe" => new CommandResult(3, "", ""),
                "dnf probe" => new CommandResult(0, "available", ""),
                "apt install 3" or "dnf install available" => Success,
                _ => null
            });
        };
        return commands;
    }

    private static Dictionary<string, Action<StepBuilder>> Variants() => new() { ["apt"] = AddReconcile };

    private static void AddReconcile(StepBuilder step) =>
        step.Reconcile(Kind, Name, step.Platform.Linux(new ShellCommand("probe")),
            (_, _) => new ReconcilePlan<int>(false, 0), (_, _) => new ShellCommand("apply"));

    private static TargetHost Target(string id, string manager, TargetOs os = TargetOs.Linux) =>
        new(id, id, os) { PackageManager = manager };

    private static EnvironmentConfig Inventory(params TargetHost[] targets) => new("test") { Targets = targets };

    private sealed class InventoryFiles : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("gantry-inventory-").FullName;

        public string Write(string relativePath, string contents)
        {
            var path = Path.GetFullPath(relativePath, Root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, contents);
            return path;
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
