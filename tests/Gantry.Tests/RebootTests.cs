using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Secrets;
using Xunit;

namespace Gantry.Tests;

public sealed class RebootTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RebootWithoutChangedTriggersIsNoOp(bool emptyTriggers)
    {
        var fixture = new Fixture();
        fixture.Host.Files["/config"] = "same"u8.ToArray();
        var bootIdentity = fixture.Host.BootIdentity;
        var request = fixture.Request(graph =>
        {
            var write = graph.WriteFile(graph.Platform.Linux("/config"), emptyTriggers ? "new"u8.ToArray() : "same"u8.ToArray());
            var reboot = graph.Reboot(ifChanged: emptyTriggers ? [] : [write], name: "Reboot target");
            graph.Assert(graph.Compute(reboot, change => !change.Changed));
        });

        var plan = await fixture.Engine.PlanAsync(request);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.Equal(PlanDisposition.NoChange, PlanStep(plan, "Reboot target").Disposition);
        Assert.Single(fixture.Host.Sessions);
        Assert.Null(fixture.Host.LastRebootTimeout);

        var apply = await fixture.Engine.ApplyAsync(request);

        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.Equal(StepOutcome.Unchanged, ApplyStep(apply, "Reboot target").Outcome);
        Assert.Equal(bootIdentity, fixture.Host.BootIdentity);
        Assert.Null(fixture.Host.LastRebootTimeout);
        Assert.Equal(3, fixture.Host.Sessions.Count); // Explicit plan, apply preflight, apply.
        Assert.All(fixture.Host.Sessions, session => Assert.True(session.IsDisposed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedOrUnconditionalRebootPlansWithoutMutation(bool unconditional)
    {
        var fixture = new Fixture();
        var bootIdentity = fixture.Host.BootIdentity;
        var request = fixture.Request(graph =>
        {
            var write = graph.WriteFile(graph.Platform.Linux("/config"), "new"u8.ToArray());
            graph.Reboot(ifChanged: unconditional ? null : [write], name: "Reboot target");
        });

        var plan = await fixture.Engine.PlanAsync(request);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        var reboot = PlanStep(plan, "Reboot target");
        Assert.Equal(PlanDisposition.Change, reboot.Disposition);
        Assert.Contains("Will reboot", reboot.Summary);
        Assert.Equal(bootIdentity, fixture.Host.BootIdentity);
        Assert.Null(fixture.Host.LastRebootTimeout);
        Assert.Empty(fixture.Host.Files);
        Assert.True(Assert.Single(fixture.Host.Sessions).IsDisposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanAndApplyPreflightSkipReadIoOnlyAfterPotentialReboot(bool rebootChanges)
    {
        var fixture = new Fixture();
        var bootIdentity = fixture.Host.BootIdentity;
        var reads = new List<(InMemoryTargetSession Session, string Read)>();
        fixture.Host.FileRead = (session, path) => reads.Add((session, path));
        fixture.Host.CommandHandler = (session, command, _) =>
        {
            if (command.Environment?.GetValueOrDefault("GANTRY_ENGINE_OPERATION") == "service-read")
            {
                reads.Add((session, command.Environment["GANTRY_ENGINE_SERVICE"]));
                return ValueTask.FromResult<CommandResult?>(null);
            }
            reads.Add((session, command.Script));
            return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""));
        };

        var request = fixture.Request(graph =>
        {
            void Read(StepBuilder steps, string label)
            {
                steps.ReadFile(steps.Platform.Linux($"/{label}"), name: $"File {label}");
                steps.ReadService(steps.Platform.Linux(new SystemdServiceSpec($"service-{label}")), name: $"Service {label}");
                steps.ReadExec(new ShellCommand($"exec-{label}"), name: $"Exec {label}");
            }

            Read(graph, "before");
            graph.Scope(new AllTargets(), scope =>
                scope.When(true, then => then.Reboot(ifChanged: rebootChanges ? null : [], name: "Reboot target")));
            Read(graph, "after");
        });

        string[] before = ["/before", "service-before", "exec-before"];
        string[] all = [.. before, "/after", "service-after", "exec-after"];
        var expectedPreflight = rebootChanges ? before : all;
        var plan = await fixture.Engine.PlanAsync(request);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.Equal(rebootChanges ? PlanDisposition.Change : PlanDisposition.NoChange, PlanStep(plan, "Reboot target").Disposition);
        foreach (var read in new[] { "File", "Service", "Exec" })
        {
            Assert.Equal(PlanDisposition.NoChange, PlanStep(plan, $"{read} before").Disposition);
            Assert.Equal(rebootChanges ? PlanDisposition.Deferred : PlanDisposition.NoChange,
                PlanStep(plan, $"{read} after").Disposition);
        }
        Assert.Equal(expectedPreflight, reads.Select(read => read.Read));
        Assert.Null(fixture.Host.LastRebootTimeout);

        reads.Clear();
        var apply = await fixture.Engine.ApplyAsync(request);

        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        var preflight = fixture.Host.Sessions[1];
        var original = fixture.Host.Sessions[2];
        var current = fixture.Host.Sessions[^1];
        Assert.Equal(expectedPreflight, reads.Where(read => read.Session == preflight).Select(read => read.Read));
        Assert.Equal(all, reads.Where(read => read.Session != preflight).Select(read => read.Read));
        Assert.Equal(rebootChanges ? before : all, reads.Where(read => read.Session == original).Select(read => read.Read));
        if (rebootChanges)
        {
            Assert.NotEqual(bootIdentity, current.BootIdentity);
            Assert.Equal(all.Skip(before.Length), reads.Where(read => read.Session == current).Select(read => read.Read));
        }
        else
        {
            Assert.Equal(bootIdentity, current.BootIdentity);
            Assert.Same(original, current);
            Assert.Null(fixture.Host.LastRebootTimeout);
        }
        Assert.All(fixture.Host.Sessions, session => Assert.True(session.IsDisposed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanDefersRebootValueConsumersButPreservesChainedDispositions(bool changed)
    {
        var fixture = new Fixture();
        var request = fixture.Request(graph =>
        {
            var reboot = graph.Reboot(ifChanged: changed ? null : [], name: "First reboot");
            graph.Reboot(ifChanged: [reboot], name: "Chained reboot");
            var condition = graph.Compute(reboot, result => result.Changed, name: "Reboot changed");
            graph.Assert(condition, name: "Check reboot");
            graph.When(condition,
                then => then.Assert(true, name: "Changed branch"),
                otherwise => otherwise.Assert(true, name: "Unchanged branch"),
                name: "Branch on reboot");
        });

        var plan = await fixture.Engine.PlanAsync(request);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        var expected = changed ? PlanDisposition.Change : PlanDisposition.NoChange;
        Assert.Equal(expected, PlanStep(plan, "First reboot").Disposition);
        Assert.Equal(expected, PlanStep(plan, "Chained reboot").Disposition);
        foreach (var name in new[] { "Reboot changed", "Check reboot", "Branch on reboot", "Changed branch", "Unchanged branch" })
            Assert.Equal(PlanDisposition.Deferred, PlanStep(plan, name).Disposition);
        Assert.Null(fixture.Host.LastRebootTimeout);
    }

    [Fact]
    public async Task PlanUsesKnownChangeEvenWhenAnotherTriggerIsDeferred()
    {
        var fixture = new Fixture();
        var request = fixture.Request(graph =>
        {
            var write = graph.WriteFile(graph.Platform.Linux("/config"), "new"u8.ToArray());
            var deferred = graph.TransformFile(graph.Platform.Linux("/config"), _ => "other"u8.ToArray(), name: "Transform");
            graph.Reboot(ifChanged: [deferred, write], name: "Reboot target");
        });

        var plan = await fixture.Engine.PlanAsync(request);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.Equal(PlanDisposition.Deferred, PlanStep(plan, "Transform").Disposition);
        Assert.Equal(PlanDisposition.Change, PlanStep(plan, "Reboot target").Disposition);
        Assert.Null(fixture.Host.LastRebootTimeout);
    }

    [Fact]
    public async Task PlanDefersRebootWhenTriggerIsUnknown()
    {
        var fixture = new Fixture();
        fixture.Host.Files["/already"] = "same"u8.ToArray();
        var request = fixture.Request(graph =>
        {
            var unchanged = graph.WriteFile(graph.Platform.Linux("/already"), "same"u8.ToArray());
            graph.WriteFile(graph.Platform.Linux("/config"), "new"u8.ToArray());
            var deferred = graph.TransformFile(graph.Platform.Linux("/config"), _ => "other"u8.ToArray(), name: "Transform");
            graph.Reboot(ifChanged: [unchanged, deferred], name: "Reboot target");
        });

        var plan = await fixture.Engine.PlanAsync(request);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.Equal(PlanDisposition.Deferred, PlanStep(plan, "Transform").Disposition);
        Assert.Equal(PlanDisposition.Deferred, PlanStep(plan, "Reboot target").Disposition);
        Assert.Null(fixture.Host.LastRebootTimeout);
    }

    [Theory]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.Windows)]
    public async Task ApplyRebootReplacesRootAndReturnsChangeResult(TargetOs os)
    {
        var fixture = new Fixture(os);
        var bootIdentity = fixture.Host.BootIdentity;
        var request = fixture.Request(graph =>
        {
            var reboot = graph.Reboot(name: "Reboot target");
            graph.Assert(graph.Compute(reboot, change => change.Changed));
            graph.WriteFile(graph.Platform.Select("/after", @"C:\after"), "done"u8.ToArray());
        });

        var apply = await fixture.Engine.ApplyAsync(request);

        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.Equal(StepOutcome.Changed, ApplyStep(apply, "Reboot target").Outcome);
        Assert.NotEqual(bootIdentity, fixture.Host.BootIdentity);
        Assert.Equal(TimeSpan.FromMinutes(5), fixture.Host.LastRebootTimeout);
        Assert.Equal("done"u8.ToArray(), Assert.Single(fixture.Host.Files).Value);
        Assert.Collection(fixture.Host.Sessions,
            preflight =>
            {
                Assert.Equal(bootIdentity, preflight.BootIdentity);
                Assert.True(preflight.IsDisposed);
            },
            old =>
            {
                Assert.Equal(bootIdentity, old.BootIdentity);
                Assert.True(old.IsDisposed);
            },
            replacement =>
            {
                Assert.Equal(fixture.Host.BootIdentity, replacement.BootIdentity);
                Assert.True(replacement.IsDisposed);
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyNamedSessionsBeforeAndAfterRebootUseTheirOwnShells(bool forkedReboot)
    {
        var fixture = new Fixture();
        var bootIdentity = fixture.Host.BootIdentity;
        var calls = new List<(string Script, string? Session)>();
        fixture.Host.CommandHandler = (session, command, _) =>
        {
            calls.Add((command.Script, session.Name));
            Assert.Equal(session.Name == "before" ? bootIdentity : fixture.Host.BootIdentity, session.BootIdentity);
            Assert.False(session.IsDisposed);
            switch (command.Script)
            {
                case "init":
                    Assert.Empty(session.State);
                    session.State["initialized"] = true;
                    break;
                case "body":
                case "rescue":
                    Assert.Equal(true, session.State["initialized"]);
                    break;
                case "fail":
                    return ValueTask.FromResult<CommandResult?>(new CommandResult(1, "", ""));
                case "root":
                    Assert.Null(session.Name);
                    Assert.Empty(session.State);
                    Assert.NotEqual(bootIdentity, session.BootIdentity);
                    break;
            }
            return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""));
        };

        var timeout = TimeSpan.FromSeconds(42);
        var request = fixture.Request(graph =>
        {
            void NamedSession(string name) =>
                graph.Session(name, init => init.Exec("init"), body =>
                {
                    body.Exec("body");
                    body.Exec("fail");
                }, onFailure: StepBuilder.Rescue(rescue => rescue.ExecWrite(new ShellCommand("rescue")), RescueReport.Recovered));

            NamedSession("before");
            var write = graph.WriteFile(graph.Platform.Linux("/config"), "new"u8.ToArray());
            void Reboot(StepBuilder steps)
            {
                var reboot = steps.Reboot(ifChanged: [write], timeout: timeout, name: "Reboot target");
                steps.Assert(steps.Compute(reboot, change => change.Changed));
            }
            if (forkedReboot)
                graph.Scope(new AllTargets(), scope => scope.When(true, then => Reboot(then)));
            else
                Reboot(graph);
            NamedSession("after");
            graph.ExecWrite(new ShellCommand("root"));
        });

        var apply = await fixture.Engine.ApplyAsync(request);

        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.Equal(StepOutcome.Changed, ApplyStep(apply, "Reboot target").Outcome);
        Assert.Equal(timeout, fixture.Host.LastRebootTimeout);
        Assert.NotEqual(bootIdentity, fixture.Host.BootIdentity);
        Assert.Equal(new (string, string?)[]
        {
            ("init", "before"), ("body", "before"), ("fail", "before"), ("rescue", "before"),
            ("init", "after"), ("body", "after"), ("fail", "after"), ("rescue", "after"),
            ("root", null)
        }, calls);
        Assert.Equal(2, fixture.Host.Sessions.Count(session => session.Name == "before"));
        Assert.Equal(2, fixture.Host.Sessions.Count(session => session.Name == "after"));
        Assert.All(fixture.Host.Sessions.Where(session => session.Name == "before"),
            session => Assert.Equal(bootIdentity, session.BootIdentity));
        Assert.Single(fixture.Host.Sessions, session => session.Name == "after" && session.BootIdentity == fixture.Host.BootIdentity);
        Assert.All(fixture.Host.Sessions, session => Assert.True(session.IsDisposed));
    }

    [Fact]
    public async Task CheckRejectsRebootAnywhereInsideNamedSessionWithoutOpeningSessions()
    {
        var fixture = new Fixture();
        var outside = fixture.Transport.AddHost(new TargetHost("outside", "outside", TargetOs.Linux));
        var pipeline = PipelineBuilder.Build("lexical", graph =>
            graph.Scope(new HostSelector(fixture.Host.Target.Id), scope =>
                scope.Session("session", init => init.Reboot(name: "init-reboot"), body =>
                {
                    body.Reboot(ifChanged: [], name: "body-reboot");
                    body.When(true, then => then.Reboot(name: "then-reboot"),
                        otherwise => otherwise.Reboot(name: "otherwise-reboot"), name: "branch");
                    body.Scope(new HostSelector(outside.Target.Id), disjoint =>
                        disjoint.Scope(new HostSelector(fixture.Host.Target.Id), reentry =>
                            reentry.Reboot(name: "reentry-reboot"), name: "reentry"),
                        name: "disjoint", onFailure: StepBuilder.Rescue(rescue => rescue.Reboot(name: "scope-rescue-reboot")));
                    body.Session("inner", _ => { }, inner => inner.Reboot(name: "inner-reboot"));
                }, onFailure: StepBuilder.Rescue(rescue => rescue.Reboot(name: "session-rescue-reboot"))),
                name: "outer"));
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [fixture.Host.Target, outside.Target] });
        string[] expectedPaths =
        [
            "session / Init / init-reboot",
            "session / body-reboot",
            "session / branch / Then / then-reboot",
            "session / branch / Otherwise / otherwise-reboot",
            "session / disjoint / reentry / reentry-reboot",
            "session / disjoint / Rescue / scope-rescue-reboot",
            "session / inner / inner-reboot",
            "session / Rescue / session-rescue-reboot"
        ];

        var check = await fixture.Engine.CheckAsync(request);

        Assert.False(check.Succeeded);
        Assert.Equal(expectedPaths.Length, check.Diagnostics.Count);
        foreach (var path in expectedPaths)
            Assert.Single(check.Diagnostics, diagnostic => diagnostic.Code == "REBOOT_IN_SESSION" &&
                diagnostic.Message.Contains(path, StringComparison.Ordinal) &&
                diagnostic.Message.Contains("outside the session", StringComparison.Ordinal));
        Assert.False((await fixture.Engine.PlanAsync(request)).Succeeded);
        Assert.False((await fixture.Engine.ApplyAsync(request)).Succeeded);
        Assert.Empty(fixture.Host.Sessions);
        Assert.Empty(outside.Sessions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyRebootFailsWhenBootIdentityCannotBeVerified(bool timesOut)
    {
        var fixture = new Fixture();
        fixture.Host.RebootChangesBootIdentity = false;
        fixture.Host.RebootTimesOut = timesOut;
        var bootIdentity = fixture.Host.BootIdentity;
        var timeout = TimeSpan.FromMilliseconds(1);
        var request = fixture.Request(graph =>
        {
            graph.Reboot(timeout: timeout, name: "Reboot target");
            graph.WriteFile(graph.Platform.Linux("/after"), "unexpected"u8.ToArray());
        });

        var apply = await fixture.Engine.ApplyAsync(request);

        Assert.False(apply.Succeeded);
        Assert.Equal(StepOutcome.Failed, ApplyStep(apply, "Reboot target").Outcome);
        Assert.Contains(apply.Diagnostics, diagnostic => diagnostic.Code == "REBOOT_TIMEOUT");
        Assert.Equal(timeout, fixture.Host.LastRebootTimeout);
        Assert.Equal(bootIdentity, fixture.Host.BootIdentity);
        Assert.Empty(fixture.Host.Files);
        Assert.All(fixture.Host.Sessions, session => Assert.True(session.IsDisposed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyRebootRejectsReplacementWithoutRequiredElevation(bool throwOnCleanup)
    {
        var fixture = new Fixture(elevate: true);
        fixture.Host.RebootLosesElevation = true;
        var bootIdentity = fixture.Host.BootIdentity;
        var cleanupErrors = 0;
        fixture.Host.SessionDisposed = session =>
        {
            if (throwOnCleanup && session.BootIdentity != bootIdentity)
            {
                cleanupErrors++;
                throw new IOException("The replacement session disconnected during cleanup.");
            }
        };
        var calls = new List<string>();
        fixture.Host.CommandHandler = (_, command, _) =>
        {
            calls.Add(command.Script);
            return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""));
        };
        var request = fixture.Request(graph => graph.Scope(new AllTargets(),
            scope => scope.Reboot(name: "Reboot target"),
            onFailure: StepBuilder.Rescue(rescue => rescue.ExecWrite(new ShellCommand("rescue"), name: "Rescue command"))));

        var apply = await fixture.Engine.ApplyAsync(request);

        Assert.False(apply.Succeeded);
        Assert.Equal(StepOutcome.Failed, ApplyStep(apply, "Reboot target").Outcome);
        Assert.Contains(apply.Diagnostics, diagnostic => diagnostic.Code == "ELEVATION_REQUIRED");
        Assert.Equal(StepOutcome.Failed, ApplyStep(apply, "Rescue command").Outcome);
        Assert.Empty(calls);
        Assert.NotEqual(bootIdentity, fixture.Host.BootIdentity);
        Assert.Equal(throwOnCleanup ? 1 : 0, cleanupErrors);
        Assert.Equal(3, fixture.Host.Sessions.Count);
        Assert.All(fixture.Host.Sessions, session => Assert.True(session.IsDisposed));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(4294967295L)]
    public void RebootRejectsInvalidTimeout(long milliseconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PipelineBuilder.Build("invalid timeout", graph => graph.Reboot(timeout: TimeSpan.FromMilliseconds(milliseconds))));
    }

    [Fact]
    public async Task CheckRejectsUndefinedConditionalRebootReference()
    {
        var fixture = new Fixture();
        var request = fixture.Request(graph =>
            graph.Reboot(ifChanged: [new ValueRef<ChangeResult>("undefined")]));

        var check = await fixture.Engine.CheckAsync(request);

        Assert.False(check.Succeeded);
        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "VALUE_UNDEFINED");
        Assert.Empty(fixture.Host.Sessions);
    }

    [Fact]
    public async Task RebootRequiresRootWithNoOpenChildSessions()
    {
        var fixture = new Fixture();
        var bootIdentity = fixture.Host.BootIdentity;
        await using var root = await fixture.Transport.OpenSessionAsync(fixture.Host.Target);
        await using var child = await root.OpenChildSessionAsync("child");

        await Assert.ThrowsAsync<InvalidOperationException>(() => child.RebootAsync(TimeSpan.FromMinutes(5)).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => root.RebootAsync(TimeSpan.FromMinutes(5)).AsTask());

        Assert.Null(fixture.Host.LastRebootTimeout);
        Assert.Equal(bootIdentity, fixture.Host.BootIdentity);
        Assert.False(Assert.IsType<InMemoryTargetSession>(root).IsDisposed);
        Assert.False(Assert.IsType<InMemoryTargetSession>(child).IsDisposed);

        await child.DisposeAsync();
        await using var replacement = await root.RebootAsync(TimeSpan.FromMinutes(5));

        Assert.NotEqual(bootIdentity, Assert.IsType<InMemoryTargetSession>(replacement).BootIdentity);
        Assert.True(Assert.IsType<InMemoryTargetSession>(root).IsDisposed);
    }

    [Fact]
    public async Task RebootCancelledBeforeTriggerLeavesTheRootSessionUsable()
    {
        var fixture = new Fixture();
        var bootIdentity = fixture.Host.BootIdentity;
        await using var session = await fixture.Transport.OpenSessionAsync(fixture.Host.Target);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.RebootAsync(TimeSpan.FromMinutes(5), cancellation.Token).AsTask());

        Assert.Equal(bootIdentity, fixture.Host.BootIdentity);
        Assert.Null(fixture.Host.LastRebootTimeout);
        Assert.False(Assert.IsType<InMemoryTargetSession>(session).IsDisposed);
        Assert.True(await session.CheckElevationAsync());
    }

    private static PlannedStep PlanStep(PlanResult plan, string name) =>
        Assert.Single(plan.Steps, step => step.Path[^1] == name);

    private static AppliedStep ApplyStep(ApplyResult apply, string name) =>
        Assert.Single(apply.Steps, step => step.Path[^1] == name);

    private static string Describe(IEnumerable<Diagnostic> diagnostics) =>
        string.Join(Environment.NewLine, diagnostics.Select(diagnostic => diagnostic.Message));

    private sealed class Fixture
    {
        public Fixture(TargetOs os = TargetOs.Linux, bool elevate = false)
        {
            Host = Transport.AddHost(new TargetHost("node", "node", os) { Elevate = elevate });
            Engine = new GantryEngine(Transport, new CompositeSecretResolver([]));
        }

        public InMemoryTargetTransport Transport { get; } = new();
        public InMemoryTarget Host { get; }
        public GantryEngine Engine { get; }

        public EngineRequest Request(Action<PipelineBuilder> build) =>
            new(PipelineBuilder.Build("reboot", build), new EnvironmentConfig("test") { Targets = [Host.Target] });
    }
}
