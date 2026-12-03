using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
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

    [Fact]
    public async Task PlanDefersReadExecAfterPlannedRebootWithoutExecutingIt()
    {
        var fixture = new Fixture();
        var calls = new List<string>();
        fixture.Host.CommandHandler = (_, command, _) =>
        {
            calls.Add(command.Script);
            return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""));
        };
        var request = fixture.Request(graph =>
        {
            graph.ReadExec(new ShellCommand("before"), name: "Before reboot");
            graph.Reboot(name: "Reboot target");
            graph.ReadExec(new ShellCommand("after"), name: "After reboot");
        });

        var plan = await fixture.Engine.PlanAsync(request);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.Equal(PlanDisposition.NoChange, PlanStep(plan, "Before reboot").Disposition);
        Assert.Equal(PlanDisposition.Change, PlanStep(plan, "Reboot target").Disposition);
        Assert.Equal(PlanDisposition.Deferred, PlanStep(plan, "After reboot").Disposition);
        Assert.Equal(new[] { "before" }, calls);
        Assert.Null(fixture.Host.LastRebootTimeout);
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

    [Fact]
    public async Task ApplyConditionalRebootUsesChangedOutputAndReopensNestedSessions()
    {
        var fixture = new Fixture();
        var bootIdentity = fixture.Host.BootIdentity;
        var calls = new List<(string Script, string? Session)>();
        fixture.Host.CommandHandler = (session, command, _) =>
        {
            calls.Add((command.Script, session.Name));
            if (command.Script == "remember")
            {
                Assert.Equal(bootIdentity, session.BootIdentity);
                session.State["remembered"] = true;
            }
            else
            {
                Assert.NotEqual(bootIdentity, session.BootIdentity);
                Assert.Empty(session.State);
                Assert.False(session.IsDisposed);
            }

            return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""));
        };

        var timeout = TimeSpan.FromSeconds(42);
        var request = fixture.Request(graph =>
        {
            graph.ExecWrite(new ShellCommand("remember"));
            graph.Session("outer", _ => { }, outer =>
            {
                outer.Exec("remember");
                outer.Session("inner", _ => { }, inner =>
                {
                    inner.Exec("remember");
                    var write = inner.WriteFile(inner.Platform.Linux("/config"), "new"u8.ToArray());
                    var reboot = inner.Reboot(ifChanged: [write], timeout: timeout, name: "Reboot target");
                    inner.Assert(inner.Compute(reboot, change => change.Changed));
                    inner.Exec("after inner");
                });
                outer.Exec("after outer");
            });
            graph.ExecWrite(new ShellCommand("after root"));
        });

        var apply = await fixture.Engine.ApplyAsync(request);

        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.Equal(StepOutcome.Changed, ApplyStep(apply, "Reboot target").Outcome);
        Assert.Equal(timeout, fixture.Host.LastRebootTimeout);
        Assert.Equal(new (string, string?)[]
        {
            ("remember", null), ("remember", "outer"), ("remember", "inner"),
            ("after inner", "inner"), ("after outer", "outer"), ("after root", null)
        }, calls);
        Assert.Equal(9, fixture.Host.Sessions.Count); // Three preflight sessions, three old, three replacements.
        Assert.All(fixture.Host.Sessions, session =>
        {
            Assert.True(session.IsDisposed);
            Assert.Empty(session.State);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyRebootThroughRootReentryReopensEnclosingSessions(bool inSiblingSession)
    {
        var fixture = new Fixture();
        var host = fixture.Host;
        var outside = fixture.Transport.AddHost(new TargetHost("outside", "outside", TargetOs.Linux));
        var bootIdentity = host.BootIdentity;
        var calls = new List<(string Script, string? Session)>();
        host.CommandHandler = (session, command, _) =>
        {
            calls.Add((command.Script, session.Name));
            Assert.NotEqual(bootIdentity, session.BootIdentity);
            Assert.False(session.IsDisposed);
            return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""));
        };
        void RebootAndExec(StepBuilder scope)
        {
            scope.Reboot(name: "Reboot target");
            scope.ExecWrite(new ShellCommand("after reentry"));
        }

        var pipeline = PipelineBuilder.Build("reentry", graph =>
            graph.Scope(new HostSelector(host.Target.Id), scope =>
            {
                scope.Session("outer", _ => { }, outer =>
                {
                    outer.Session("closed", _ => { }, _ => { });
                    outer.Session("inner", _ => { }, inner =>
                    {
                        inner.Scope(new HostSelector(outside.Target.Id), disjoint =>
                            disjoint.Scope(new HostSelector(host.Target.Id), reentry =>
                            {
                                if (inSiblingSession)
                                    reentry.Session("sibling", _ => { }, RebootAndExec);
                                else
                                    RebootAndExec(reentry);
                            }));
                        inner.Exec("after inner");
                    });
                    outer.Exec("after outer");
                });
                scope.ExecWrite(new ShellCommand("after root"));
            }));
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [host.Target, outside.Target] });

        var apply = await fixture.Engine.ApplyAsync(request);

        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.Equal(StepOutcome.Changed, ApplyStep(apply, "Reboot target").Outcome);
        Assert.Equal(new (string, string?)[]
        {
            ("after reentry", inSiblingSession ? "sibling" : null),
            ("after inner", "inner"), ("after outer", "outer"), ("after root", null)
        }, calls);
        Assert.Equal(inSiblingSession ? 4 : 3, host.Sessions.Count(session => session.BootIdentity == host.BootIdentity));
        Assert.DoesNotContain(host.Sessions, session => session.Name == "closed" && session.BootIdentity == host.BootIdentity);
        Assert.All(host.Sessions.Concat(outside.Sessions), session => Assert.True(session.IsDisposed));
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
