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

public sealed class WaitUntilTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(2);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly ShellCommand Probe = new("check readiness");

    [Fact]
    public async Task ImmediateSuccessReturnsUnchangedWithoutWaitingForInterval()
    {
        var fixture = new Fixture();
        var ready = new CommandResult(0, "ready", "");
        fixture.Host.WithCommandResponses(Probe.Script, ready);
        var attempts = 0;
        var request = fixture.Request(graph =>
        {
            var result = graph.WaitUntil(Probe, value =>
            {
                attempts++;
                return value == ready;
            }, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), name: "Wait");
            graph.Assert(graph.Compute(result, value => value == ready));
        });

        var apply = await fixture.Engine.ApplyAsync(request).WaitAsync(Timeout);

        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.Equal(1, attempts);
        Assert.Equal(StepOutcome.Unchanged, Step(apply, "Wait").Outcome);
    }

    [Fact]
    public async Task ThreeAttemptsReturnTheSuccessfulTypedResultToLaterSteps()
    {
        var target = new TargetHost("node", "node", TargetOs.Linux);
        var fixture = new PipelineFixture().WithTarget(target);
        var ready = new CommandResult(0, "ready", "final error stream");
        fixture.Target("node").WithCommandResponses(Probe.Script,
            new CommandResult(1, "", "starting"),
            new CommandResult(0, "warming up", ""), ready);
        var pipeline = PipelineBuilder.Build("poll", graph =>
        {
            var command = graph.Compute(() => Probe);
            var result = graph.WaitUntil(command, value => value.StandardOutput == "ready",
                Interval, Timeout, name: "Wait");
            graph.Assert(graph.Compute(result, value => value == ready), name: "Verify result");
        });

        var plan = await fixture.PlanAsync(pipeline);
        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        fixture.Target("node").AssertCommandInvoked(Probe.Script, count: 0);

        var apply = await fixture.ApplyAsync(pipeline);

        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.Equal(StepOutcome.Unchanged, Step(apply, "Wait").Outcome);
        fixture.Target("node").AssertCommandInvoked(Probe.Script, count: 3);

        // The final response persists across sessions and runs.
        Assert.True((await fixture.ApplyAsync(pipeline)).Succeeded);
        fixture.Target("node").AssertCommandInvoked(Probe.Script, count: 4);
        // A static registration replaces the sequence.
        fixture.Target("node").WithCommandResponse(Probe.Script, new CommandResult(0, "replacement", ""));
        var read = PipelineBuilder.Build("replacement", graph =>
        {
            var result = graph.ReadExec(Probe);
            graph.Assert(graph.Compute(result, value => value.StandardOutput == "replacement"));
        });
        Assert.True((await fixture.ApplyAsync(read)).Succeeded);
    }

    [Fact]
    public async Task FileAndServiceProbesReturnTheirSuccessfulTypedValues()
    {
        var fixture = new Fixture();
        const string path = "/ready";
        var reads = 0;
        var serviceReads = 0;
        fixture.Host.FileRead = (_, file) =>
        {
            if (file == path && ++reads == 2)
                fixture.Host.Files[path] = "ready"u8.ToArray();
        };
        fixture.Host.Services["app"] = ServiceState.Stopped;
        fixture.Host.CommandHandler = (_, command, _) =>
        {
            if (command.Environment?.Values.Contains("service-read") == true && ++serviceReads == 3)
                fixture.Host.Services["app"] = ServiceState.Running;
            return ValueTask.FromResult<CommandResult?>(null);
        };

        var request = fixture.Request(graph =>
        {
            var filePath = graph.Compute(() => path);
            var file = graph.WaitUntil(filePath, bytes => bytes.HasValue, Interval, Timeout, name: "File ready");
            graph.Assert(graph.Compute(file, bytes => bytes.HasValue && bytes.Value.Span.SequenceEqual("ready"u8)));
            var service = graph.WaitUntil(graph.Platform.Linux<ServiceSpec>(new SystemdServiceSpec("app")),
                state => state == ServiceState.Running, Interval, Timeout, name: "Service ready");
            graph.Assert(graph.Compute(service, state => state == ServiceState.Running));
        });

        var apply = await fixture.Engine.ApplyAsync(request);

        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.Equal(2, reads);
        Assert.Equal(3, serviceReads);
        Assert.Equal(StepOutcome.Unchanged, Step(apply, "File ready").Outcome);
        Assert.Equal(StepOutcome.Unchanged, Step(apply, "Service ready").Outcome);
    }

    [Fact]
    public async Task TimeoutReportsAttemptsElapsedAndLastResultAndStopsLaterSteps()
    {
        var fixture = new Fixture();
        fixture.Host.WithCommandResponses(Probe.Script, new CommandResult(7, "", "still starting"));
        var request = fixture.Request(graph =>
        {
            var result = graph.WaitUntil(graph.Platform.Linux(Probe), value => value.ExitCode == 0,
                Interval, TimeSpan.FromMilliseconds(250), name: "Wait");
            graph.Assert(graph.Compute(result, _ => true), name: "After wait");
        });

        var apply = await fixture.Engine.ApplyAsync(request).WaitAsync(Timeout);

        Assert.False(apply.Succeeded);
        var diagnostic = Assert.Single(apply.Diagnostics, item => item.Code == "WAIT_UNTIL_TIMEOUT");
        Assert.Matches(@"[1-9]\d* attempts?", diagnostic.Message);
        Assert.Matches(@"elapsed \d{2}:\d{2}:\d{2}(\.\d+)?", diagnostic.Message);
        Assert.Contains("still starting", diagnostic.Message);
        Assert.Contains("7", diagnostic.Message);
        Assert.Equal(StepOutcome.Failed, Step(apply, "Wait").Outcome);
        Assert.DoesNotContain(apply.Steps, step => step.Path[^1] == "After wait");
    }

    [Fact]
    public async Task TimeoutCancelsAnInFlightProbe()
    {
        var fixture = new Fixture();
        var cancelled = false;
        fixture.Host.CommandHandler = async (_, _, token) =>
        {
            try
            {
                await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
                return new CommandResult(0, "", "");
            }
            finally
            {
                cancelled = token.IsCancellationRequested;
            }
        };
        var request = fixture.Request(graph => graph.WaitUntil(Probe, _ => true,
            Interval, TimeSpan.FromMilliseconds(250), name: "Wait"));

        var apply = await fixture.Engine.ApplyAsync(request).WaitAsync(Timeout);

        Assert.False(apply.Succeeded);
        Assert.True(cancelled);
        var diagnostic = Assert.Single(apply.Diagnostics, item => item.Code == "WAIT_UNTIL_TIMEOUT");
        Assert.Contains("1 attempt (", diagnostic.Message);
        Assert.Contains("No probe completed.", diagnostic.Message);
    }

    [Fact]
    public async Task TimeoutPreservesLastCompletedResultWhenLaterProbeIsCancelled()
    {
        var fixture = new Fixture();
        var attempts = 0;
        fixture.Host.CommandHandler = async (_, _, token) =>
        {
            if (++attempts == 1)
                return new CommandResult(1, "warming up", "");
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
            return new CommandResult(0, "", "");
        };
        var request = fixture.Request(graph => graph.WaitUntil(Probe, result => result.ExitCode == 0,
            Interval, TimeSpan.FromMilliseconds(500)));

        var apply = await fixture.Engine.ApplyAsync(request).WaitAsync(Timeout);

        var diagnostic = Assert.Single(apply.Diagnostics, item => item.Code == "WAIT_UNTIL_TIMEOUT");
        Assert.Contains("2 attempts", diagnostic.Message);
        Assert.Contains("Last completed result: Exit code 1: warming up", diagnostic.Message);
    }

    [Fact]
    public async Task ProbeCancellationIndependentOfWaitDeadlineIsNotAWaitTimeout()
    {
        var fixture = new Fixture();
        fixture.Host.CommandHandler = (_, _, _) => ValueTask.FromException<CommandResult?>(new OperationCanceledException());
        var request = fixture.Request(graph => graph.WaitUntil(Probe, _ => true, Interval, Timeout));

        var apply = await fixture.Engine.ApplyAsync(request).WaitAsync(Timeout);

        Assert.False(apply.Succeeded);
        Assert.Contains(apply.Diagnostics, item => item.Code == "STEP_FAILED");
        Assert.DoesNotContain(apply.Diagnostics, item => item.Code == "WAIT_UNTIL_TIMEOUT");
    }

    [Fact]
    public async Task SubMillisecondIntervalDoesNotBusyPoll()
    {
        var fixture = new Fixture();
        fixture.Host.WithCommandResponses(Probe.Script, new CommandResult(1, "", ""));
        var attempts = 0;
        var request = fixture.Request(graph => graph.WaitUntil(Probe, _ =>
        {
            attempts++;
            return false;
        }, TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds(100)));

        var apply = await fixture.Engine.ApplyAsync(request).WaitAsync(Timeout);

        Assert.Contains(apply.Diagnostics, item => item.Code == "WAIT_UNTIL_TIMEOUT");
        Assert.InRange(attempts, 1, 150);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeadlineDoesNotMaskPredicateFailureOrAcceptLateSuccess(bool throws)
    {
        var fixture = new Fixture();
        fixture.Host.WithCommandResponses(Probe.Script, new CommandResult(0, "ready", ""));
        var request = fixture.Request(graph => graph.WaitUntil(Probe, _ =>
        {
            // The predicate runs synchronously. Let the deadline elapse before it returns or throws.
            Thread.Sleep(500);
            return throws ? throw new InvalidOperationException("private predicate message") : true;
        }, Interval, TimeSpan.FromMilliseconds(250), redacted: true));

        var apply = await fixture.Engine.ApplyAsync(request).WaitAsync(Timeout);

        Assert.False(apply.Succeeded);
        Assert.Contains(apply.Diagnostics, item => item.Code == (throws ? "STEP_FAILED" : "WAIT_UNTIL_TIMEOUT"));
        Assert.DoesNotContain("private predicate message", Describe(apply.Diagnostics));
    }

    [Fact]
    public async Task CancellationDuringProbePropagatesAndDisposesSessions()
    {
        var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Host.CommandHandler = async (_, _, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
            return new CommandResult(0, "", "");
        };
        var request = fixture.Request(graph =>
            graph.WaitUntil(Probe, _ => true, Interval, TimeSpan.FromMinutes(1)));

        var run = fixture.Engine.ApplyAsync(request, cancellationToken: cancellation.Token);
        await entered.Task.WaitAsync(Timeout);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Timeout));
        Assert.All(fixture.Host.Sessions, session => Assert.True(session.IsDisposed));
    }

    [Fact]
    public async Task CancellationDuringDelayPropagatesWithoutAnotherProbe()
    {
        var fixture = new Fixture();
        fixture.Host.WithCommandResponses(Probe.Script, new CommandResult(1, "", ""));
        using var cancellation = new CancellationTokenSource();
        var evaluated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var request = fixture.Request(graph => graph.WaitUntil(Probe, _ =>
        {
            Interlocked.Increment(ref attempts);
            evaluated.TrySetResult();
            return false;
        }, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1)));

        var run = fixture.Engine.ApplyAsync(request, cancellationToken: cancellation.Token);
        await evaluated.Task.WaitAsync(Timeout);
        await Task.Delay(TimeSpan.FromMilliseconds(25));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Timeout));
        Assert.Equal(1, attempts);
        Assert.All(fixture.Host.Sessions, session => Assert.True(session.IsDisposed));
    }

    [Fact]
    public async Task PlanAlwaysDefersEveryProbeAndDependentOperationEvenAfterMutationAndReboot()
    {
        var fixture = new Fixture();
        var commands = new List<string>();
        var reads = new List<string>();
        fixture.Host.CommandHandler = (_, command, _) =>
        {
            commands.Add(command.Script);
            return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "ready", ""));
        };
        fixture.Host.FileRead = (_, path) => reads.Add(path);
        var request = fixture.Request(graph =>
        {
            void Waits(string suffix)
            {
                var command = graph.WaitUntil(Probe, _ => throw new InvalidOperationException("Predicate ran."),
                    Interval, Timeout, name: $"Command {suffix}");
                graph.WaitUntil(graph.Platform.Linux("/ready"), _ => throw new InvalidOperationException("Predicate ran."),
                    Interval, Timeout, name: $"File {suffix}");
                graph.WaitUntil(graph.Platform.Linux<ServiceSpec>(new SystemdServiceSpec("app")),
                    _ => throw new InvalidOperationException("Predicate ran."),
                    Interval, Timeout, name: $"Service {suffix}");
                var condition = graph.Compute(command, _ => true, name: $"Compute {suffix}");
                graph.Assert(condition, name: $"Assert {suffix}");
            }
            Waits("before");
            graph.WriteFile(graph.Platform.Linux("/config"), "new"u8.ToArray(), name: "Mutation");
            Waits("after mutation");
            graph.Reboot(name: "Reboot");
            Waits("after reboot");
        });

        var plan = await fixture.Engine.PlanAsync(request);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        foreach (var suffix in new[] { "before", "after mutation", "after reboot" })
        {
            foreach (var probe in new[] { "Command", "File", "Service" })
            {
                var step = Assert.Single(plan.Steps, step => step.Path[^1] == $"{probe} {suffix}");
                Assert.Equal(PlanDisposition.Deferred, step.Disposition);
                Assert.StartsWith("Will wait until", step.Summary);
            }
            foreach (var dependent in new[] { "Compute", "Assert" })
                Assert.Equal(PlanDisposition.Deferred,
                    Assert.Single(plan.Steps, step => step.Path[^1] == $"{dependent} {suffix}").Disposition);
        }
        Assert.Empty(commands);
        Assert.DoesNotContain("/ready", reads);
        Assert.Null(fixture.Host.LastRebootTimeout);
        Assert.Empty(fixture.Host.Files);
    }

    [Fact]
    public async Task DeferredSessionInitializationWaitDefersBodyAndApplyCanProceed()
    {
        var fixture = new Fixture();
        var ready = false;
        fixture.Host.CommandHandler = (_, command, _) =>
        {
            if (command.Script == Probe.Script)
                ready = true;
            return ValueTask.FromResult<CommandResult?>(new CommandResult(ready ? 0 : 1, "", ""));
        };
        var request = fixture.Request(graph => graph.Session("Session", init =>
        {
            var result = init.WaitUntil(Probe, value => value.ExitCode == 0, Interval, Timeout, name: "Init wait");
            var condition = init.Compute(result, value => value.ExitCode == 0);
            init.When(condition, body => body.WaitUntil(new ShellCommand("nested"), value => value.ExitCode == 0,
                Interval, Timeout, name: "Nested wait"));
        }, body =>
        {
            var result = body.ReadExec(new ShellCommand("body"), name: "Body probe");
            body.Assert(body.Compute(result, value => value.ExitCode == 0));
        }));

        var plan = await fixture.Engine.PlanAsync(request);
        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.False(ready);
        var nested = Assert.Single(plan.Steps, step => step.Path[^1] == "Nested wait");
        Assert.Equal(PlanDisposition.Deferred, nested.Disposition);
        Assert.StartsWith("Will wait until", nested.Summary);
        var body = Assert.Single(plan.Steps, step => step.Path[^1] == "Body probe");
        Assert.Equal(PlanDisposition.Deferred, body.Disposition);
        Assert.Contains("Pending session initialization", body.Summary);

        var apply = await fixture.Engine.ApplyAsync(request);
        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.True(ready);
    }

    [Fact]
    public async Task WaitOnAnotherTargetDuringSessionInitializationDefersSessionBody()
    {
        var transport = new InMemoryTargetTransport();
        var app = transport.AddHost(new TargetHost("app", "app", TargetOs.Linux));
        var db = transport.AddHost(new TargetHost("db", "db", TargetOs.Linux));
        var ready = false;
        db.CommandHandler = (_, _, _) =>
        {
            ready = true;
            return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""));
        };
        app.CommandHandler = (_, _, _) => ValueTask.FromResult<CommandResult?>(new CommandResult(ready ? 0 : 1, "", ""));
        var pipeline = PipelineBuilder.Build("wait", graph => graph.Scope(new HostSelector("app"), scope =>
            scope.Session("Session", init => init.Scope(new HostSelector("db"), nested =>
                nested.WaitUntil(Probe, result => result.ExitCode == 0, Interval, Timeout, name: "DB ready")), body =>
            {
                var result = body.ReadExec(new ShellCommand("body"), name: "App read");
                body.Assert(body.Compute(result, value => value.ExitCode == 0));
            })));
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [app.Target, db.Target] });
        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));

        var plan = await engine.PlanAsync(request);
        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.False(ready);
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(plan.Steps, step => step.Path[^1] == "App read").Disposition);

        var apply = await engine.ApplyAsync(request);
        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.True(ready);
    }

    [Fact]
    public async Task SessionInitializationWaitDefersEntireCohort()
    {
        var transport = new InMemoryTargetTransport();
        var first = transport.AddHost(new TargetHost("first", "first", TargetOs.Linux));
        var second = transport.AddHost(new TargetHost("second", "second", TargetOs.Linux));
        var pipeline = PipelineBuilder.Build("wait", graph => graph.Scope(new AllTargets(), scope =>
        {
            var shouldWait = scope.Compute(scope.Target(), target => target.Id == "first");
            scope.Session("Session", init => init.When(shouldWait, then =>
                then.WaitUntil(Probe, _ => true, Interval, Timeout)), body =>
                body.ReadExec(new ShellCommand("body"), name: "Body read"));
        }));
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [first.Target, second.Target] });
        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));

        var plan = await engine.PlanAsync(request);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(plan.Steps, step => step.TargetId == "first" && step.Path[^1] == "Body read").Disposition);
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(plan.Steps, step => step.TargetId == "second" && step.Path[^1] == "Body read").Disposition);
    }

    [Fact]
    public async Task SessionBodyCohortAssertionDoesNotRunAgainstPartialCohortDuringPlan()
    {
        var transport = new InMemoryTargetTransport();
        var first = transport.AddHost(new TargetHost("first", "first", TargetOs.Linux));
        var second = transport.AddHost(new TargetHost("second", "second", TargetOs.Linux));
        var reads = 0;
        foreach (var host in new[] { first, second })
        {
            host.CommandHandler = (_, command, _) =>
            {
                if (command.Script == "body")
                    Interlocked.Increment(ref reads);
                return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""));
            };
        }
        var pipeline = PipelineBuilder.Build("wait", graph => graph.Scope(new AllTargets(), scope =>
        {
            var shouldWait = scope.Compute(scope.Target(), target => target.Id == "first");
            var canProceed = scope.Compute(shouldWait, value => !value);
            scope.Session("Session", init => init.When(shouldWait, then =>
                then.WaitUntil(Probe, _ => true, Interval, Timeout)), body =>
            {
                body.Assert(canProceed, AssertionGate.Cohort, name: "Cohort gate");
                body.ReadExec(new ShellCommand("body"), name: "Body read");
            });
        }));
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [first.Target, second.Target] });
        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));

        var plan = await engine.PlanAsync(request);
        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        var body = plan.Steps.Where(step => step.Path[^1] is "Cohort gate" or "Body read").ToArray();
        Assert.Equal(4, body.Length);
        Assert.All(body, step => Assert.Equal(PlanDisposition.Deferred, step.Disposition));
        Assert.Equal(0, reads);

        var apply = await engine.ApplyAsync(request);
        Assert.False(apply.Succeeded);
        Assert.Contains(apply.Diagnostics, diagnostic => diagnostic.Code == "ASSERTION_FAILED");
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task DeferredInitializationAssertionFromEarlierWaitDefersSessionBody()
    {
        var fixture = new Fixture();
        var ready = false;
        fixture.Host.CommandHandler = (_, command, _) =>
        {
            if (command.Script == Probe.Script)
                ready = true;
            return ValueTask.FromResult<CommandResult?>(new CommandResult(ready ? 0 : 1, "", ""));
        };
        var request = fixture.Request(graph =>
        {
            var result = graph.WaitUntil(Probe, value => value.ExitCode == 0, Interval, Timeout);
            var condition = graph.Compute(result, value => value.ExitCode == 0);
            graph.Session("Session", init => init.Assert(condition, name: "Init assert"), body =>
            {
                var probe = body.ReadExec(new ShellCommand("body"), name: "Body read");
                body.Assert(body.Compute(probe, value => value.ExitCode == 0));
            });
        });

        var plan = await fixture.Engine.PlanAsync(request);
        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.False(ready);
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(plan.Steps, step => step.Path[^1] == "Init assert").Disposition);
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(plan.Steps, step => step.Path[^1] == "Body read").Disposition);

        var apply = await fixture.Engine.ApplyAsync(request);
        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.True(ready);
    }

    [Fact]
    public async Task PartiallyDeferredSessionCohortDefersSharedExternalBodyScopeOnce()
    {
        var transport = new InMemoryTargetTransport();
        var first = transport.AddHost(new TargetHost("first", "first", TargetOs.Linux));
        var second = transport.AddHost(new TargetHost("second", "second", TargetOs.Linux));
        var db = transport.AddHost(new TargetHost("db", "db", TargetOs.Linux));
        var ready = false;
        var reads = 0;
        first.CommandHandler = (_, _, _) =>
        {
            ready = true;
            return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""));
        };
        db.CommandHandler = (_, _, _) =>
        {
            reads++;
            return ValueTask.FromResult<CommandResult?>(new CommandResult(ready ? 0 : 1, "", ""));
        };
        var pipeline = PipelineBuilder.Build("wait", graph => graph.Scope(
            new UnionSelector(new HostSelector("first"), new HostSelector("second")), scope =>
            {
                var shouldWait = scope.Compute(scope.Target(), target => target.Id == "first");
                scope.Session("Session", init => init.When(shouldWait, then =>
                    then.WaitUntil(Probe, value => value.ExitCode == 0, Interval, Timeout)), body =>
                    body.Scope(new HostSelector("db"), external =>
                    {
                        var result = external.ReadExec(new ShellCommand("body"), name: "DB read");
                        external.Assert(external.Compute(result, value => value.ExitCode == 0));
                    }));
            }));
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [first.Target, second.Target, db.Target] });
        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));

        var plan = await engine.PlanAsync(request);
        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.False(ready);
        Assert.Equal(0, reads);
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(plan.Steps, step => step.Path[^1] == "DB read").Disposition);

        var apply = await engine.ApplyAsync(request);
        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ResultsEventsAndRenderersNeverExposeSensitiveProbeOutput(bool redacted, bool timesOut)
    {
        const string activeSecret = "active-probe-credential";
        const string detectedToken = "ghp_exampletargettoken1234567890";
        const string privateOutput = "opaque-private-output";
        const string publicOutput = "public status";
        var fixture = new Fixture(new CompositeSecretResolver([
            new InMemorySecretProvider("fixture", new Dictionary<string, string> { ["secret"] = activeSecret })
        ]));
        var output = redacted
            ? privateOutput
            : $"{publicOutput} {activeSecret} {detectedToken}";
        var response = new CommandResult(timesOut ? 4 : 0, output, output);
        fixture.Host.WithCommandResponses(Probe.Script, response);
        var request = fixture.Request(graph =>
        {
            graph.WriteSecretFile(graph.Platform.Linux("/credential"), new SecretRef("fixture", "secret"),
                graph.Platform.Linux<FileAccessSpec>(new PosixFileAccess("root", "root", UnixFileMode.UserRead)));
            var result = graph.WaitUntil(Probe, value => value.ExitCode == 0,
                Interval, timesOut ? TimeSpan.FromMilliseconds(250) : Timeout, name: "Wait", redacted: redacted);
            graph.Assert(graph.Compute(result, value => value == response));
        });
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
        console.Profile.Width = 180;
        var spectre = new SpectreRenderer(console);
        var jsonRenderer = new JsonEventRenderer(json);
        var events = new Recorder(spectre, jsonRenderer);

        var plan = await fixture.Engine.PlanAsync(request, events);
        var apply = await fixture.Engine.ApplyAsync(request, events);
        spectre.Render(plan, TimeSpan.Zero);
        spectre.Render(apply, TimeSpan.Zero);
        jsonRenderer.Render(plan, TimeSpan.Zero);
        jsonRenderer.Render(apply, TimeSpan.Zero);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.Equal(!timesOut, apply.Succeeded);
        Assert.Equal(timesOut ? StepOutcome.Failed : StepOutcome.Unchanged, Step(apply, "Wait").Outcome);
        foreach (var artifact in new[]
        {
            JsonSerializer.Serialize(new { plan, apply, events = events.Items }),
            terminal.ToString(), json.ToString()
        })
        {
            Assert.DoesNotContain(activeSecret, artifact);
            Assert.DoesNotContain(detectedToken, artifact);
            Assert.DoesNotContain(privateOutput, artifact);
            Assert.Contains("Will wait until", artifact);
            if (!redacted)
            {
                Assert.Contains(publicOutput, artifact);
                Assert.Contains("[REDACTED]", artifact);
                Assert.Contains("[redacted]", artifact);
            }
            else
                Assert.Contains("Command result redacted.", artifact);
            if (timesOut)
                Assert.Contains("WAIT_UNTIL_TIMEOUT", artifact);
        }

        var inspection = PipelineInspector.Inspect(request);
        Assert.Equal("waitUntil", Assert.Single(inspection.Tree, node => node.Name == "Wait").Kind);
    }

    [Theory]
    [InlineData("WAIT_UNTIL_PROBE")]
    [InlineData("WAIT_UNTIL_OUTPUT")]
    [InlineData("WAIT_UNTIL_INTERVAL")]
    [InlineData("WAIT_UNTIL_TIMEOUT")]
    [InlineData("WAIT_UNTIL_PREDICATE")]
    public async Task CheckerRejectsMalformedWaitIrWithoutOpeningTarget(string code)
    {
        var fixture = new Fixture();
        var output = new ValueRef<CommandResult>("Wait");
        var profile = PlatformProfile<ShellCommand>.LinuxOnly(Probe);
        var probe = new ReadExecNode("Probe", profile, output);
        var wait = new WaitUntilNode<CommandResult>("Wait", probe, Interval, Timeout, output, _ => true);
        wait = code switch
        {
            "WAIT_UNTIL_PROBE" => wait with { Probe = new ExecWriteNode("Write", profile, output) },
            "WAIT_UNTIL_OUTPUT" => wait with { TypedOutput = new ValueRef<CommandResult>("Different") },
            "WAIT_UNTIL_INTERVAL" => wait with { Interval = TimeSpan.Zero },
            "WAIT_UNTIL_TIMEOUT" => wait with { Timeout = TimeSpan.Zero },
            "WAIT_UNTIL_PREDICATE" => wait with { Predicate = null! },
            _ => throw new ArgumentOutOfRangeException(nameof(code))
        };
        var request = new EngineRequest(new Pipeline("invalid", [wait]),
            new EnvironmentConfig("test") { Targets = [fixture.Host.Target] });

        var check = await fixture.Engine.CheckAsync(request);

        Assert.False(check.Succeeded);
        Assert.Contains(check.Diagnostics, item => item.Code == code);
        Assert.Empty(fixture.Host.Sessions);
    }

    [Fact]
    public async Task CheckerRejectsInvalidProbeProfilesAndDurationBounds()
    {
        var fixture = new Fixture();
        var output = new ValueRef<CommandResult>("Wait");
        var probe = new ReadExecNode("Probe", PlatformProfile<ShellCommand>.LinuxOnly(Probe), output);
        var wait = new WaitUntilNode<CommandResult>("Wait", probe, Interval, Timeout, output, _ => true);
        var cases = new (WaitUntilNode Node, string Code)[]
        {
            (wait with { Probe = null! }, "WAIT_UNTIL_PROBE"),
            (wait with { Probe = probe with { Command = null! } }, "WAIT_UNTIL_PROBE"),
            (wait with { Probe = probe with { Command = PlatformProfile<ShellCommand>.WindowsOnly(Probe) } }, "PLATFORM_MISSING"),
            (wait with { Interval = Timeout + Interval }, "WAIT_UNTIL_INTERVAL"),
            (wait with { Timeout = TimeSpan.FromMilliseconds(uint.MaxValue) }, "WAIT_UNTIL_TIMEOUT")
        };
        foreach (var (node, code) in cases)
        {
            var request = new EngineRequest(new Pipeline("invalid", [node]),
                new EnvironmentConfig("test") { Targets = [fixture.Host.Target] });
            var check = await fixture.Engine.CheckAsync(request);
            Assert.Contains(check.Diagnostics, item => item.Code == code);
        }
        Assert.Empty(fixture.Host.Sessions);
    }

    [Fact]
    public async Task CheckerRejectsInventoryReferenceAsProbeOutput()
    {
        var fixture = new Fixture();
        var output = new ScopeBuilder().TargetVar<CommandResult>("status");
        var probe = new ReadExecNode("Probe", PlatformProfile<ShellCommand>.LinuxOnly(Probe), output);
        var wait = new WaitUntilNode<CommandResult>("Wait", probe, Interval, Timeout, output, _ => true);
        var request = new EngineRequest(new Pipeline("invalid", [wait]),
            new EnvironmentConfig("test") { Targets = [fixture.Host.Target] });

        var check = await fixture.Engine.CheckAsync(request);

        Assert.False(check.Succeeded);
        Assert.Contains(check.Diagnostics, item => item.Code == "WAIT_UNTIL_OUTPUT");
        Assert.Empty(fixture.Host.Sessions);
    }

    [Fact]
    public void DslRejectsInvalidWaitArguments()
    {
        var graph = new PipelineBuilder("invalid");
        Assert.Throws<ArgumentNullException>("probe", () => graph.WaitUntil((ShellCommand)null!, _ => true, Interval, Timeout));
        Assert.Throws<ArgumentNullException>("predicate", () => graph.WaitUntil(Probe, null!, Interval, Timeout));
        Assert.Throws<ArgumentOutOfRangeException>("interval", () => graph.WaitUntil(Probe, _ => true, TimeSpan.Zero, Timeout));
        Assert.Throws<ArgumentOutOfRangeException>("interval", () => graph.WaitUntil(Probe, _ => true, Timeout, Interval));
        Assert.Throws<ArgumentOutOfRangeException>("timeout", () => graph.WaitUntil(Probe, _ => true, Interval, TimeSpan.Zero));
        Assert.Empty(graph.Build().Body);
    }

    private static AppliedStep Step(ApplyResult result, string name) =>
        Assert.Single(result.Steps, step => step.Path[^1] == name);

    private static string Describe(IEnumerable<Diagnostic> diagnostics) =>
        string.Join(Environment.NewLine, diagnostics.Select(diagnostic => diagnostic.Message));

    private sealed class Fixture
    {
        private readonly EnvironmentConfig _environment;

        public Fixture(CompositeSecretResolver? secrets = null)
        {
            var transport = new InMemoryTargetTransport();
            Host = transport.AddHost(new TargetHost("node", "node", TargetOs.Linux));
            Engine = new GantryEngine(transport, secrets ?? new CompositeSecretResolver([]));
            _environment = new EnvironmentConfig("test")
            {
                Targets = [Host.Target],
                SecretProviders = secrets is null ? [] : [new SecretProviderConfig("fixture", "memory")]
            };
        }

        public InMemoryTarget Host { get; }
        public GantryEngine Engine { get; }

        public EngineRequest Request(Action<PipelineBuilder> build) =>
            new(PipelineBuilder.Build("wait", build), _environment);
    }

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
