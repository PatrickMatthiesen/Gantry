using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.Host;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class EngineTests
{
    private static readonly SystemdServiceSpec AdGuard = new("AdGuardHome");
    private static readonly PosixFileAccess Private = new(null, null, UnixFileMode.UserRead | UnixFileMode.UserWrite);

    [Fact]
    public async Task OfflineCheckUsesYamlLinesAndValidatesBothBranches()
    {
        using var fixture = new YamlFixture();
        File.WriteAllText(Path.Combine(fixture.Directory, SolutionLoader.DefaultFileName), """
            name: Homelab
            projects: [./Pipelines.csproj]
            """);
        var environmentPath = Path.Combine(fixture.Directory, "environments", "lab.yaml");
        File.WriteAllText(environmentPath, """
            name: lab
            targets:
              - id: a
                address: localhost
                os: windows
            inputs:
              servr: test
              replicas: "2"
              label: ""
            """);

        var solution = new SolutionLoader().Load(fixture.Directory);
        Assert.Equal("Homelab", solution.Name);
        Assert.Equal("./Pipelines.csproj", Assert.Single(solution.PipelineProjects));
        var environment = Assert.Single(solution.Environments);
        var schema = new InputSchema([
            new("server", InputFieldType.String, Required: true),
            new("replicas", InputFieldType.Int),
            new("label", InputFieldType.String, NonEmpty: true)
        ]);
        var pipeline = PipelineBuilder.Build("check", graph =>
        {
            graph.Scope(new AllTargets(), scope =>
            {
                scope.When(true, then => then.ReadFile(then.Platform.Linux("/linux"), "Linux path"),
                    otherwise => otherwise.WriteSecretFile(otherwise.Platform.Windows(@"C:\secret"),
                        new SecretRef("missing-vault", "key"), otherwise.Platform.Windows(new NtfsFileAccess([], [], ["SYSTEM"])),
                        "Windows secret"));
            });
        }, schema);
        var transport = new InMemoryTargetTransport();
        var host = transport.AddHost(Assert.Single(environment.Targets));
        var resolver = new TrackingResolver();
        var engine = new GantryEngine(transport, resolver);

        var (result, duration) = await engine.CheckTimedAsync(new EngineRequest(pipeline, environment));

        Assert.False(result.Succeeded);
        Assert.True(duration < TimeSpan.FromSeconds(2));
        Assert.Empty(host.Sessions);
        Assert.Empty(resolver.Buffers);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "INPUT_REQUIRED" &&
            diagnostic.FilePath == environmentPath && diagnostic.Line == 7 && diagnostic.Message.Contains("server", StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "INPUT_UNKNOWN" &&
            diagnostic.Line == 7 && diagnostic.Suggestion == "Did you mean 'server'?");
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "INPUT_TYPE" && diagnostic.Line == 8);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "INPUT_EMPTY" && diagnostic.Line == 9);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "PLATFORM_MISSING" &&
            diagnostic.Message.Contains("Then / Linux path", StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "SECRET_PROVIDER" &&
            diagnostic.Message.Contains("Otherwise / Windows secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OfflineCheckValidatesSelectorsAndSessionValueLifetimes()
    {
        var fixture = new EngineFixture("a", "b");
        var undefined = new ValueRef<bool>("not defined");
        var pipeline = PipelineBuilder.Build("check graph", graph =>
        {
            graph.Scope(new ExactlyOneSelector(new AllTargets()), _ => { });
            graph.Scope(new GroupSelector("missing"), _ => { });
            graph.Scope(new AllTargets(), scope => scope.Session("session",
                init => init.Assert(undefined, name: "Init check"),
                body => body.Assert(undefined, name: "Body check")));
        });

        var result = await fixture.Engine.CheckAsync(fixture.Request(pipeline));

        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "SELECTOR_CARDINALITY");
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "SELECTOR_EMPTY");
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "VALUE_UNDEFINED" &&
            diagnostic.Message.Contains("Init / Init check", StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "VALUE_UNDEFINED" &&
            diagnostic.Message.Contains("session / Body check", StringComparison.Ordinal));
        Assert.All(fixture.Hosts, host => Assert.Empty(host.Sessions));
    }

    [Fact]
    public async Task PlanRunsProbesAndDefersSecretWritesAndPostStopTransforms()
    {
        var fixture = new EngineFixture("a");
        var host = fixture.Hosts[0];
        host.Services[AdGuard.Name] = ServiceState.Running;
        host.Files["/config"] = Bytes("existing");
        var probes = 0;
        host.CommandHandler = (_, command, _) =>
        {
            if (command.Script != "check prerequisites")
                return Pass();
            probes++;
            return Respond(0, "ready");
        };
        var pipeline = PipelineBuilder.Build("plan", graph => graph.Scope(new AllTargets(), scope =>
        {
            var config = scope.ReadFile(scope.Platform.Linux("/config"));
            var service = scope.ReadService(scope.Platform.Linux(AdGuard));
            var probe = scope.ReadExec(new ShellCommand("check prerequisites"));
            var ready = scope.Compute(config, probe, (value, cmd) => FileText(value) == "existing" &&
                cmd.StandardOutput == "ready", "Read computed prerequisites");
            scope.Assert(ready);
            scope.Assert(scope.Compute(service, value => value == ServiceState.Running));
            scope.ServiceAction(scope.Platform.Linux(AdGuard), ServiceAction.Stop, "Stop");
            var change = scope.TransformFile(scope.Platform.Linux("/config"),
                value => Bytes($"{FileText(value)} edited"), name: "Transform");
            scope.Assert(scope.Compute(change, output => output.Changed), name: "Check deferred result");
            scope.WriteFile(scope.Platform.Linux("/normal"), Bytes("new"), name: "Write normal");
            scope.WriteSecretFile(scope.Platform.Linux("/secret"), new SecretRef("test", "key"),
                scope.Platform.Linux(Private), "Write secret");
        }));
        var engine = new GantryEngine(fixture.Transport, fixture.Resolver, skipSecrets: true);
        var events = new RecordedEvents();

        var plan = await engine.PlanAsync(fixture.Request(pipeline), events);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.Equal(1, probes);
        Assert.Equal("existing", FileText(host.Files["/config"]));
        Assert.Equal(ServiceState.Running, host.Services[AdGuard.Name]);
        Assert.False(host.Files.ContainsKey("/normal"));
        Assert.False(host.Files.ContainsKey("/secret"));
        Assert.Empty(fixture.Resolver.Buffers);
        AssertStep(plan, "Transform", PlanDisposition.Deferred, "Provisional");
        AssertStep(plan, "Check deferred result", PlanDisposition.Deferred, "Pending");
        AssertStep(plan, "Write secret", PlanDisposition.Deferred, "Unknown");
        Assert.Contains(events.Items, item => item.Kind == ExecutionEventKind.StepCompleted &&
            item.Disposition == PlanDisposition.Deferred && item.Path[^1] == "Transform");
        Assert.All(host.Sessions, session => Assert.True(session.IsDisposed));

        var apply = await engine.ApplyAsync(fixture.Request(pipeline));

        Assert.False(apply.Succeeded);
        Assert.Equal("APPLY_SKIP_SECRETS", Assert.Single(apply.Diagnostics).Code);
        Assert.Single(host.Sessions);
    }

    [Fact]
    public async Task PlanReportsTextDiffsOnlyForNonProvisionalContentChanges()
    {
        var fixture = new EngineFixture("a");
        var host = fixture.Hosts[0];
        host.Files["/update"] = Bytes("keep\nold\nkeep again\n");
        host.Files["/same"] = Bytes("same\n");
        host.Files["/permissions"] = Bytes("unchanged\n");
        host.Modes["/permissions"] = UnixFileMode.UserRead;
        host.Files["/transform"] = Bytes("before\n");
        var pipeline = PipelineBuilder.Build("diffs", graph =>
        {
            graph.WriteFile(graph.Platform.Linux("/create"), Bytes("created\n"), name: "Create");
            graph.WriteFile(graph.Platform.Linux("/update"), Bytes("keep\nnew\nkeep again\n"), name: "Update");
            graph.WriteFile(graph.Platform.Linux("/same"), Bytes("same\n"), name: "Same");
            graph.WriteFile(graph.Platform.Linux("/permissions"), Bytes("unchanged\n"),
                graph.Platform.Linux(Private), name: "Permissions");
            graph.TransformFile(graph.Platform.Linux("/transform"), _ => Bytes("after\n"), name: "Transform");
            graph.WriteFile(graph.Platform.Linux("/create"), Bytes("later\n"), name: "Deferred write");
            graph.TransformFile(graph.Platform.Linux("/create"), _ => Bytes("later still\n"), name: "Deferred transform");
        });
        var events = new RecordedEvents();

        var plan = await fixture.Engine.PlanAsync(fixture.Request(pipeline), events);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        var steps = plan.Steps.ToDictionary(step => step.Path[^1]);
        Assert.Equal(PlanDisposition.Change, steps["Create"].Disposition);
        Assert.Equal("File content changes from 0 to 8 bytes.", steps["Create"].Summary);
        Assert.StartsWith("--- /dev/null\n+++ /create\n@@ -0,0 +1 @@", steps["Create"].Diff);
        Assert.Contains("+created", steps["Create"].Diff);
        Assert.Equal(PlanDisposition.Change, steps["Update"].Disposition);
        Assert.Equal("File content changes from 20 to 20 bytes.", steps["Update"].Summary);
        Assert.StartsWith("--- /update\n+++ /update\n@@ -1,3 +1,3 @@", steps["Update"].Diff);
        Assert.Contains("-old", steps["Update"].Diff);
        Assert.Contains("+new", steps["Update"].Diff);
        Assert.Contains(" keep", steps["Update"].Diff);
        Assert.Contains("@@", steps["Update"].Diff);
        Assert.Equal(PlanDisposition.Change, steps["Transform"].Disposition);
        Assert.Contains("-before", steps["Transform"].Diff);
        Assert.Contains("+after", steps["Transform"].Diff);
        Assert.Equal(PlanDisposition.NoChange, steps["Same"].Disposition);
        Assert.Equal(PlanDisposition.Change, steps["Permissions"].Disposition);
        Assert.Equal("File permissions change.", steps["Permissions"].Summary);
        Assert.Equal(PlanDisposition.Deferred, steps["Deferred write"].Disposition);
        Assert.Equal(PlanDisposition.Deferred, steps["Deferred transform"].Disposition);
        foreach (var name in new[] { "Same", "Permissions", "Deferred write", "Deferred transform" })
            Assert.Null(steps[name].Diff);
        foreach (var step in steps.Values)
        {
            var completed = Assert.Single(events.Items, item => item.Kind == ExecutionEventKind.StepCompleted &&
                item.Path[^1] == step.Path[^1]);
            Assert.Equal(step.Diff, completed.Diff);
            Assert.Equal(step.Summary, completed.Summary);
        }
        Assert.False(host.Files.ContainsKey("/create"));
        Assert.Equal("keep\nold\nkeep again\n", FileText(host.Files["/update"]));
        Assert.Equal("before\n", FileText(host.Files["/transform"]));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PlanOmitsDiffsForBinaryContentOnEitherSide(bool invalidUtf8, bool binaryDesired)
    {
        var fixture = new EngineFixture("a");
        byte[] binary = invalidUtf8 ? [0xff, 0xfe] : [(byte)'a', 0];
        byte[] text = Bytes("plain text\n");
        var current = binaryDesired ? text : binary;
        var desired = binaryDesired ? binary : text;
        var host = fixture.Hosts[0];
        host.Files["/binary"] = current;
        host.Files["/transform-binary"] = current;
        var pipeline = PipelineBuilder.Build("binary", graph =>
        {
            graph.WriteFile(graph.Platform.Linux("/binary"), desired, name: "Write");
            graph.TransformFile(graph.Platform.Linux("/transform-binary"), _ => desired, name: "Transform");
        });
        var events = new RecordedEvents();

        var plan = await fixture.Engine.PlanAsync(fixture.Request(pipeline), events);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.Equal(2, plan.Steps.Count);
        foreach (var step in plan.Steps)
        {
            Assert.Equal(PlanDisposition.Change, step.Disposition);
            Assert.Null(step.Diff);
            Assert.Contains("binary", step.Summary, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"{current.Length} to {desired.Length} bytes", step.Summary);
            var completed = Assert.Single(events.Items, item => item.Kind == ExecutionEventKind.StepCompleted &&
                item.Path[^1] == step.Path[^1]);
            Assert.Null(completed.Diff);
            Assert.Equal(step.Summary, completed.Summary);
        }
    }

    [Fact]
    public async Task PlanRedactsMultilineSecretsBeforeRenderingDiffsAndSuppressesSecretFileDiffs()
    {
        var fixture = new EngineFixture("a");
        const string exact = "exact-private-first\nexact-private-last";
        const string token = "ghp_exampletargettoken1234567890";
        const string privateKey = "-----BEGIN PRIVATE KEY-----\nprivate-key-body\n-----END PRIVATE KEY-----";
        var unchanged = string.Concat(Enumerable.Range(1, 10).Select(index => $"keep {index}\n"));
        fixture.Resolver.Content = exact;
        var host = fixture.Hosts[0];
        host.Files["/secret"] = Bytes("old secret file contents");
        host.Files["/ordinary"] = Bytes($"old exact {exact}\nold token {token}\nold key {privateKey}\n{unchanged}old tail\n");
        var pipeline = PipelineBuilder.Build("redaction", graph =>
        {
            graph.WriteSecretFile(graph.Platform.Linux("/secret"), new SecretRef("test", "key"),
                graph.Platform.Linux(Private), "Secret");
            graph.WriteFile(graph.Platform.Linux("/ordinary"),
                Bytes($"new exact {exact}\nnew token {token}\nnew key {privateKey}\n{unchanged}new tail\n"), name: "Ordinary");
        });
        var events = new RecordedEvents();

        var plan = await fixture.Engine.PlanAsync(fixture.Request(pipeline), events);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        var secret = Assert.Single(plan.Steps, step => step.Path[^1] == "Secret");
        Assert.Equal(PlanDisposition.Change, secret.Disposition);
        Assert.Null(secret.Diff);
        var ordinary = Assert.Single(plan.Steps, step => step.Path[^1] == "Ordinary");
        Assert.Contains("-old exact [REDACTED]", ordinary.Diff);
        Assert.Contains("+new exact [REDACTED]", ordinary.Diff);
        Assert.Contains("-old token [redacted]", ordinary.Diff);
        Assert.Contains("+new token [redacted]", ordinary.Diff);
        Assert.Contains("-old key [redacted]", ordinary.Diff);
        Assert.Contains("+new key [redacted]", ordinary.Diff);
        Assert.Contains("@@ -14,4 +14,4 @@\n keep 8\n keep 9\n keep 10\n-old tail\n+new tail", ordinary.Diff);
        foreach (var step in plan.Steps)
        {
            var completed = Assert.Single(events.Items, item => item.Kind == ExecutionEventKind.StepCompleted &&
                item.Path[^1] == step.Path[^1]);
            Assert.Equal(step.Diff, completed.Diff);
        }
        var serialized = JsonSerializer.Serialize(new { plan, events = events.Items });
        foreach (var fragment in new[] { "exact-private-first", "exact-private-last", token, "private-key-body",
                     "BEGIN PRIVATE KEY", "END PRIVATE KEY", "old secret file contents" })
            Assert.DoesNotContain(fragment, serialized, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanDiffIncludesTruncationMarkerWithinLineAndUtf8ByteLimits(bool longLines)
    {
        var fixture = new EngineFixture("a");
        var desired = longLines ? string.Concat(Enumerable.Repeat("🌲", 9000)) + "\n"
            : string.Concat(Enumerable.Range(0, 400).Select(index => $"line {index}\n"));
        var pipeline = PipelineBuilder.Build("large", graph =>
            graph.WriteFile(graph.Platform.Linux("/large"), Bytes(desired), name: "Large"));
        var events = new RecordedEvents();

        var plan = await fixture.Engine.PlanAsync(fixture.Request(pipeline), events);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        var step = Assert.Single(plan.Steps);
        var diff = Assert.IsType<string>(step.Diff);
        Assert.Contains("truncat", diff, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(diff.Split('\n').Length, 1, 200);
        Assert.InRange(new UTF8Encoding(false, true).GetByteCount(diff), 1, 16384);
        Assert.Equal(diff, Assert.Single(events.Items, item => item.Kind == ExecutionEventKind.StepCompleted).Diff);
    }

    [Fact]
    public async Task PlanDiffUsesSeparateHunksAndMarksMissingFinalNewline()
    {
        var fixture = new EngineFixture("a");
        var unchanged = string.Concat(Enumerable.Range(1, 10).Select(index => $"keep {index}\n"));
        fixture.Hosts[0].Files["/config"] = Bytes("old\n" + unchanged + "last\n");
        var pipeline = PipelineBuilder.Build("hunks", graph =>
            graph.WriteFile(graph.Platform.Linux("/config"), Bytes("new\n" + unchanged + "last")));

        var plan = await fixture.Engine.PlanAsync(fixture.Request(pipeline));

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.Equal("--- /config\n+++ /config\n@@ -1,4 +1,4 @@\n-old\n+new\n keep 1\n keep 2\n keep 3\n" +
            "@@ -9,4 +9,4 @@\n keep 8\n keep 9\n keep 10\n-last\n+last\n\\ No newline at end of file",
            Assert.Single(plan.Steps).Diff);
    }

    [Fact]
    public async Task PlanDiffOmitsTextAboveInputLimitRatherThanRedactingPartialContent()
    {
        var fixture = new EngineFixture("a");
        var desired = Bytes(new string('x', 512 * 1024) + "token=not-for-display\n");
        var pipeline = PipelineBuilder.Build("large", graph =>
            graph.WriteFile(graph.Platform.Linux("/large"), desired));

        var plan = await fixture.Engine.PlanAsync(fixture.Request(pipeline));

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.Equal("--- /dev/null\n+++ /large\n... (diff truncated)", Assert.Single(plan.Steps).Diff);
    }

    [Fact]
    public async Task PlanDiffDistinguishesEscapedControlCharactersFromLiteralBackslashes()
    {
        var fixture = new EngineFixture("a");
        fixture.Hosts[0].Files["/config"] = Bytes("literal\\t\n");
        var pipeline = PipelineBuilder.Build("controls", graph =>
            graph.WriteFile(graph.Platform.Linux("/config"), Bytes("literal\t\n")));

        var plan = await fixture.Engine.PlanAsync(fixture.Request(pipeline));

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.EndsWith("-literal\\\\t\n+literal\\t", Assert.Single(plan.Steps).Diff);
    }

    [Fact]
    public async Task PlanDiffOmitsContentWhenRedactionBudgetIsExceeded()
    {
        var fixture = new EngineFixture("a");
        fixture.Resolver.Content = "z";
        var desired = Bytes(string.Concat(Enumerable.Repeat("z\n", 40_000)));
        var pipeline = PipelineBuilder.Build("bounded", graph =>
        {
            graph.WriteSecretFile(graph.Platform.Linux("/secret1"), new SecretRef("test", "key"), graph.Platform.Linux(Private));
            graph.WriteSecretFile(graph.Platform.Linux("/secret2"), new SecretRef("test", "key"), graph.Platform.Linux(Private));
            graph.WriteFile(graph.Platform.Linux("/config"), desired, name: "Update");
        });
        var events = new RecordedEvents();

        var plan = await fixture.Engine.PlanAsync(fixture.Request(pipeline), events);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        var step = Assert.Single(plan.Steps, step => step.Path[^1] == "Update");
        Assert.Equal(PlanDisposition.Change, step.Disposition);
        Assert.Null(step.Diff);
        Assert.Contains("Diff omitted because redaction", step.Summary);
        var completed = Assert.Single(events.Items, item => item.Kind == ExecutionEventKind.StepCompleted && item.Path[^1] == "Update");
        Assert.Null(completed.Diff);
        Assert.Equal(step.Summary, completed.Summary);
    }

    [Fact]
    public async Task ApplyAbortsWhenElevationOrAnAssertionFailsPreflight()
    {
        var elevated = new TargetHost("a", "a", TargetOs.Linux) { Elevate = true };
        var transport = new InMemoryTargetTransport();
        var host = transport.AddHost(elevated);
        host.Elevated = false;
        var engine = new GantryEngine(transport, new TrackingResolver());
        var pipeline = PipelineBuilder.Build("preflight", graph => graph.Scope(new AllTargets(), scope =>
        {
            scope.WriteFile(scope.Platform.Linux("/must-not-write"), Bytes("data"));
            scope.Assert(false, AssertionGate.Cohort);
        }));
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [elevated] });

        var elevationFailure = await engine.ApplyAsync(request);
        Assert.Equal("ELEVATION_REQUIRED", Assert.Single(elevationFailure.Diagnostics).Code);
        Assert.Empty(host.Files);

        host.Elevated = true;
        var assertionFailure = await engine.ApplyAsync(request);
        Assert.Equal("ASSERTION_FAILED", Assert.Single(assertionFailure.Diagnostics).Code);
        Assert.Empty(host.Files);
        Assert.Equal(2, host.Sessions.Count);
        Assert.All(host.Sessions, session => Assert.True(session.IsDisposed));
    }

    [Fact]
    public async Task ApplyPreservesAdGuardShutdownFlushAndSecondApplyChangesNothing()
    {
        var fixture = new EngineFixture("a");
        var host = fixture.Hosts[0];
        host.Services[AdGuard.Name] = ServiceState.Running;
        host.Files["/config"] = Bytes("old\n");
        host.ServiceStopped = (target, _, _) =>
        {
            target.Files["/config"] = Bytes(FileText(target.Files["/config"]) + "flushed\n");
            return ValueTask.CompletedTask;
        };
        var pipeline = PipelineBuilder.Build("AdGuard", graph => graph.Scope(new AllTargets(), scope =>
        {
            var path = scope.Platform.Linux("/config");
            var service = scope.Platform.Linux(AdGuard);
            var current = scope.ReadFile(path);
            var needsEdit = scope.Compute(current, value => !FileText(value).Contains("new rewrite", StringComparison.Ordinal));
            scope.When(needsEdit, update =>
            {
                update.ServiceAction(service, ServiceAction.Stop);
                update.TransformFile(path, value => Bytes(FileText(value) + "new rewrite\n"),
                    scope.Platform.Linux(Private), "Transform");
                update.ServiceAction(service, ServiceAction.RestoreIfStoppedByRun);
            });
        }));

        var result = await fixture.Engine.ApplyAsync(fixture.Request(pipeline));
        Assert.True(result.Succeeded, Describe(result.Diagnostics));
        Assert.Equal(3, result.Steps.Count(step => step.Outcome == StepOutcome.Changed));
        Assert.Equal("old\nflushed\nnew rewrite\n", FileText(host.Files["/config"]));
        Assert.Equal(Private.Mode, host.Modes["/config"]);
        Assert.Equal(ServiceState.Running, host.Services[AdGuard.Name]);
        Assert.Single(host.Files);

        var second = await fixture.Engine.ApplyAsync(fixture.Request(pipeline));
        Assert.True(second.Succeeded, Describe(second.Diagnostics));
        Assert.DoesNotContain(second.Steps, step => step.Outcome == StepOutcome.Changed);
        Assert.Equal("old\nflushed\nnew rewrite\n", FileText(host.Files["/config"]));
    }

    [Fact]
    public async Task BatchWaitsForTheWholeCohortBeforeAdvancing()
    {
        var fixture = new EngineFixture("a", "b", "c");
        var order = new ConcurrentQueue<(string Host, string Step)>();
        var firstCohortStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        foreach (var host in fixture.Hosts)
        {
            host.CommandHandler = async (session, command, cancellationToken) =>
            {
                var id = session.Target.Id;
                order.Enqueue((id, command.Script + "-start"));
                if (command.Script == "first" && id is "a" or "b")
                {
                    if (Interlocked.Increment(ref started) == 2)
                        firstCohortStarted.TrySetResult();
                    await firstCohortStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                    if (id == "b")
                        await Task.Delay(20, cancellationToken);
                }
                order.Enqueue((id, command.Script + "-end"));
                return new CommandResult(0, "", "");
            };
        }
        var pipeline = PipelineBuilder.Build("batch", graph => graph.Scope(new AllTargets(), scope =>
        {
            scope.ExecWrite(new ShellCommand("first"));
            scope.ExecWrite(new ShellCommand("second"));
        }, dispatch: new DispatchPolicy.Batch(2)));

        var result = await fixture.Engine.ApplyAsync(fixture.Request(pipeline));

        Assert.True(result.Succeeded, Describe(result.Diagnostics));
        var calls = order.ToArray();
        Assert.All(calls[..2], call => Assert.Equal("first-start", call.Step));
        Assert.All(calls[2..4], call => Assert.Equal("first-end", call.Step));
        Assert.All(calls[4..8], call => Assert.Equal("second", call.Step.Split('-')[0]));
        Assert.Equal(new[] { ("c", "first-start"), ("c", "first-end"), ("c", "second-start"), ("c", "second-end") },
            calls[8..]);
    }

    [Fact]
    public async Task SerialRunsEachHostInOrderAndNestedScopesAcquireParentPermits()
    {
        var fixture = new EngineFixture("a", "b", "c");
        var order = new ConcurrentQueue<(string Host, string Step)>();
        var active = 0;
        var parallel = false;
        foreach (var host in fixture.Hosts)
        {
            host.CommandHandler = async (session, command, cancellationToken) =>
            {
                if (Interlocked.Increment(ref active) > 1)
                    Volatile.Write(ref parallel, true);
                try
                {
                    order.Enqueue((session.Target.Id, command.Script));
                    await Task.Delay(10, cancellationToken);
                    return new CommandResult(0, "", "");
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            };
        }
        var pipeline = PipelineBuilder.Build("concurrency", graph =>
        {
            graph.Scope(new AllTargets(), outer =>
            {
                outer.ExecWrite(new ShellCommand("before"));
                outer.Scope(new AllTargets(), inner => inner.ExecWrite(new ShellCommand("nested")), maxInFlight: 8);
                outer.ExecWrite(new ShellCommand("after"));
            }, dispatch: new DispatchPolicy.Serial());
            graph.Scope(new HostSelector("a"), outer =>
                outer.Scope(new UnionSelector(new HostSelector("b"), new HostSelector("c")),
                    inner => inner.ExecWrite(new ShellCommand("different group")),
                    maxInFlight: 8), maxInFlight: 1);
        });

        var apply = await fixture.Engine.ApplyAsync(fixture.Request(pipeline));

        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.False(parallel);
        Assert.Equal(new[]
        {
            ("a", "before"), ("a", "nested"), ("a", "after"),
            ("b", "before"), ("b", "nested"), ("b", "after"),
            ("c", "before"), ("c", "nested"), ("c", "after"),
            ("b", "different group"), ("c", "different group")
        }, order.ToArray());
    }

    [Theory]
    [InlineData(RescueReport.Recovered, true)]
    [InlineData(RescueReport.FailRun, false)]
    public async Task RescueWaitsForInFlightWorkAndOnlyRestoresServicesStoppedByRun(RescueReport report, bool succeeded)
    {
        var fixture = new EngineFixture("a", "b", "c");
        var inflight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new ConcurrentQueue<(string Host, string Step)>();
        foreach (var host in fixture.Hosts)
        {
            host.Services[AdGuard.Name] = host.Target.Id == "c" ? ServiceState.Stopped : ServiceState.Running;
            host.CommandHandler = async (session, command, cancellationToken) =>
            {
                var id = session.Target.Id;
                if (command.Script == "restore checkpoint")
                    calls.Enqueue((id, "rescue"));
                if (command.Script != "attempt")
                    return null;

                calls.Enqueue((id, "attempt"));
                if (id == "a")
                {
                    await inflight.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                    return new CommandResult(9, "raw private output", "raw private error");
                }
                if (id == "b")
                {
                    inflight.TrySetResult();
                    await settle.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                    calls.Enqueue((id, "settled"));
                }
                return new CommandResult(0, "", "");
            };
        }
        var pipeline = PipelineBuilder.Build("rescue", graph =>
        {
            var service = graph.Platform.Linux(AdGuard);
            graph.Scope(new AllTargets(), scope =>
            {
                scope.ServiceAction(service, ServiceAction.Stop);
                scope.ExecWrite(new ShellCommand("attempt"), "Attempt");
                scope.ExecWrite(new ShellCommand("should not run"), "After failure");
            }, maxInFlight: 2, onFailure: StepBuilder.Rescue(rescue =>
            {
                rescue.ExecWrite(new ShellCommand("restore checkpoint"));
                rescue.ServiceAction(service, ServiceAction.RestoreIfStoppedByRun);
            }, report));
        });
        var events = new RecordedEvents(item =>
        {
            if (item.Outcome == StepOutcome.Failed && item.Path[^1] == "Attempt")
                failed.TrySetResult();
        });

        var execution = fixture.Engine.ApplyAsync(fixture.Request(pipeline), events);
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.DoesNotContain(calls, call => call.Step == "rescue");
        }
        finally
        {
            settle.TrySetResult();
        }
        var result = await execution;

        Assert.Equal(succeeded, result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "EXEC_WRITE_FAILED");
        Assert.DoesNotContain("raw private", JsonSerializer.Serialize(events.Items), StringComparison.Ordinal);
        Assert.DoesNotContain(result.Steps, step => step.Path[^1] == "After failure");
        Assert.DoesNotContain(calls, call => call == ("c", "attempt"));
        Assert.True(Array.IndexOf(calls.ToArray(), ("b", "settled")) <
            Array.FindIndex(calls.ToArray(), call => call.Step == "rescue"));
        Assert.Equal(succeeded, result.Steps.Any(step => step.Outcome == StepOutcome.Recovered));
        Assert.Equal(ServiceState.Running, fixture.Hosts[0].Services[AdGuard.Name]);
        Assert.Equal(ServiceState.Running, fixture.Hosts[1].Services[AdGuard.Name]);
        Assert.Equal(ServiceState.Stopped, fixture.Hosts[2].Services[AdGuard.Name]);
    }

    [Fact]
    public async Task SessionRunsInitOnceAndRescuesWithinTheSameWarmShell()
    {
        var fixture = new EngineFixture(TargetOs.Windows, "win");
        var host = fixture.Hosts[0];
        var calls = new List<string>();
        host.CommandHandler = (session, command, _) =>
        {
            calls.Add(command.Script);
            Assert.Equal("warm", session.Name);
            Assert.Equal(ShellKind.Pwsh, session.Shell);
            Assert.False(session.IsDisposed);
            switch (command.Script)
            {
                case "init":
                    session.State["connected"] = true;
                    return Respond(0);
                case "body":
                    Assert.Equal(true, session.State["connected"]);
                    session.State["body ran"] = true;
                    return Respond(0);
                case "fail":
                    return Respond(1);
                case "rescue":
                    Assert.Equal(true, session.State["body ran"]);
                    return Respond(0);
                default:
                    throw new InvalidOperationException("Unexpected command.");
            }
        };
        var pipeline = PipelineBuilder.Build("session", graph => graph.Scope(new AllTargets(), scope =>
        {
            scope.Session("warm", init => init.Exec("init"), body =>
            {
                body.Exec("body");
                body.Exec("fail");
            }, shell: ShellKind.Pwsh, onFailure: StepBuilder.Rescue(
                rescue => rescue.ExecWrite(new ShellCommand("rescue")), RescueReport.Recovered));
        }));

        var result = await fixture.Engine.ApplyAsync(fixture.Request(pipeline));

        Assert.True(result.Succeeded, Describe(result.Diagnostics));
        Assert.Equal(new[] { "init", "body", "fail", "rescue" }, calls);
        Assert.Equal(2, host.Sessions.Count(session => session.Name == "warm"));
        Assert.All(host.Sessions, session => Assert.True(session.IsDisposed));
    }

    [Fact]
    public async Task WindowsSecretFileDetectsDriftAndNeverReportsContentOrDigests()
    {
        var fixture = new EngineFixture(TargetOs.Windows, "win");
        const string path = @"C:\Gantry\secret.txt";
        const string plaintext = "very private string";
        fixture.Resolver.Content = plaintext;
        var host = fixture.Hosts[0];
        host.Files[path] = Bytes("old secret");
        var events = new RecordedEvents();
        var pipeline = PipelineBuilder.Build("secrets", graph =>
        {
            graph.WriteSecretFile(graph.Platform.Windows(path), new SecretRef("test", "secret-reference-key"),
                graph.Platform.Windows(new NtfsFileAccess([], [], ["SYSTEM"])), "Write credentials");
        });
        var request = fixture.Request(pipeline);

        var plan = await fixture.Engine.PlanAsync(request, events);
        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.Equal(PlanDisposition.Change, Assert.Single(plan.Steps).Disposition);
        Assert.Equal("old secret", FileText(host.Files[path]));

        var apply = await fixture.Engine.ApplyAsync(request, events);
        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.Equal(StepOutcome.Changed, Assert.Single(apply.Steps).Outcome);
        Assert.Equal(plaintext, FileText(host.Files[path]));
        Assert.Contains("SYSTEM", host.AccessRules[path], StringComparison.Ordinal);
        Assert.Single(host.Files);

        var second = await fixture.Engine.ApplyAsync(request, events);
        Assert.True(second.Succeeded, Describe(second.Diagnostics));
        Assert.Equal(StepOutcome.Unchanged, Assert.Single(second.Steps).Outcome);
        var serialized = JsonSerializer.Serialize(new { plan, apply, second, events = events.Items });
        Assert.DoesNotContain(plaintext, serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("old secret", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-reference-key", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(SHA256.HashData(Bytes(plaintext))), serialized, StringComparison.Ordinal);
        Assert.Equal(5, fixture.Resolver.Buffers.Count);
        Assert.All(fixture.Resolver.Buffers, buffer => Assert.All(buffer, value => Assert.Equal(0, value)));
    }

    [Fact]
    public async Task ActiveSecretIsRedactedFromLaterDiagnosticsAndEvents()
    {
        var fixture = new EngineFixture("a");
        var secret = fixture.Resolver.Content;
        var events = new RecordedEvents();
        var pipeline = PipelineBuilder.Build("redaction", graph =>
        {
            graph.WriteSecretFile(graph.Platform.Linux("/secret"), new SecretRef("test", "key"),
                graph.Platform.Linux(Private), "Write credentials");
            graph.Assert(false, name: $"Require {secret}");
        });

        var plan = await fixture.Engine.PlanAsync(fixture.Request(pipeline), events);

        Assert.False(plan.Succeeded);
        var diagnostic = Assert.Single(plan.Diagnostics);
        Assert.Equal("ASSERTION_FAILED", diagnostic.Code);
        Assert.Contains("Require [REDACTED]", diagnostic.Message);
        Assert.Contains(events.Items, item => item.Kind == ExecutionEventKind.Diagnostic &&
            item.Path[^1] == "Require [REDACTED]");
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(events.Items), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ArtifactRetriesOnlyDownloadAndRejectsAnUnverifiedArtifact()
    {
        var fixture = new EngineFixture("a");
        var host = fixture.Hosts[0];
        var source = new Uri("https://artifacts.example.test/app");
        var artifact = Bytes("signed by digest");
        var digest = Convert.ToHexString(SHA256.HashData(artifact));
        host.Artifacts[source] = artifact;
        var attempts = 0;
        host.CommandHandler = (_, command, _) => command.Script.StartsWith("curl ", StringComparison.Ordinal) &&
            Interlocked.Increment(ref attempts) == 1 ? Respond(1) : Pass();
        Pipeline Build(string pin) => PipelineBuilder.Build("artifact", graph =>
            graph.ArtifactInstall(graph.Platform.Linux(new ArtifactSpec(source, pin, "/app"))));

        var result = await fixture.Engine.ApplyAsync(fixture.Request(Build(digest)));
        Assert.True(result.Succeeded, Describe(result.Diagnostics));
        Assert.Equal(2, attempts);
        Assert.Equal(artifact, host.Files["/app"]);
        Assert.Single(host.Files);

        var second = await fixture.Engine.ApplyAsync(fixture.Request(Build(digest)));
        Assert.True(second.Succeeded, Describe(second.Diagnostics));
        Assert.Equal(StepOutcome.Unchanged, Assert.Single(second.Steps).Outcome);
        Assert.Equal(2, attempts);

        var rejected = await fixture.Engine.ApplyAsync(fixture.Request(Build(new string('0', 64))));
        Assert.False(rejected.Succeeded);
        Assert.Equal("ARTIFACT_DIGEST", Assert.Single(rejected.Diagnostics).Code);
        Assert.Equal(3, attempts);
        Assert.Equal(artifact, host.Files["/app"]);
        Assert.Single(host.Files);
    }

    [Fact]
    public async Task ArtifactRejectsUntrustedStagingParentBeforeDownload()
    {
        var fixture = new EngineFixture("a");
        var host = fixture.Hosts[0];
        host.Directories["/shared"] = 0;
        host.Modes["/shared"] = UnixFileMode.GroupWrite;
        var commands = 0;
        host.CommandHandler = (_, _, _) => { commands++; return Pass(); };
        var artifact = new ArtifactSpec(new Uri("https://artifacts.example.test/release.zip"),
            new string('a', 64), "/shared/app", Extract: true);
        var pipeline = PipelineBuilder.Build("archive", graph => graph.ArtifactInstall(graph.Platform.Linux(artifact)));

        Assert.False((await fixture.Engine.PlanAsync(fixture.Request(pipeline))).Succeeded);
        Assert.False((await fixture.Engine.ApplyAsync(fixture.Request(pipeline))).Succeeded);
        Assert.Equal(0, commands);
        Assert.Empty(host.Files);
    }

    [Fact]
    public async Task ExtractedArtifactPreservesFilesOutsideTheArchive()
    {
        var fixture = new EngineFixture("a");
        var host = fixture.Hosts[0];
        var source = new Uri("https://artifacts.example.test/release.zip");
        using var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var file = zip.CreateEntry("app").Open();
            file.Write(Bytes("new release"));
        }

        var data = archive.ToArray();
        host.Artifacts[source] = data;
        host.Files["/release/app"] = Bytes("old release");
        host.Files["/release/.env"] = Bytes("local configuration");
        var artifact = new ArtifactSpec(source, Convert.ToHexString(SHA256.HashData(data)), "/release", Extract: true);
        var pipeline = PipelineBuilder.Build("archive", graph => graph.ArtifactInstall(graph.Platform.Linux(artifact)));

        var result = await fixture.Engine.ApplyAsync(fixture.Request(pipeline));
        Assert.True(result.Succeeded, Describe(result.Diagnostics));
        Assert.Equal("new release", FileText(host.Files["/release/app"]));
        Assert.Equal("local configuration", FileText(host.Files["/release/.env"]));
        Assert.DoesNotContain(host.Files.Keys, path => path.Contains(".gantry-", StringComparison.Ordinal) &&
            !path.EndsWith(".gantry-artifact-sha256", StringComparison.Ordinal));

        var second = await fixture.Engine.ApplyAsync(fixture.Request(pipeline));
        Assert.True(second.Succeeded, Describe(second.Diagnostics));
        Assert.Equal(StepOutcome.Unchanged, Assert.Single(second.Steps).Outcome);
    }

    private static void AssertStep(PlanResult result, string name, PlanDisposition disposition, string text)
    {
        var step = Assert.Single(result.Steps, step => step.Path[^1] == name);
        Assert.Equal(disposition, step.Disposition);
        Assert.Contains(text, step.Summary, StringComparison.Ordinal);
    }

    private static byte[] Bytes(string content) => Encoding.UTF8.GetBytes(content);

    private static string FileText(ReadOnlyMemory<byte>? content) =>
        content is { } value ? Encoding.UTF8.GetString(value.Span) : "";

    private static string Describe(IEnumerable<Diagnostic> diagnostics) =>
        string.Join(Environment.NewLine, diagnostics.Select(diagnostic => diagnostic.Message));

    [Fact]
    public async Task NestedDisjointSelectorCannotReenterAnInactiveAncestorCohort()
    {
        var fixture = new EngineFixture("a", "b", "outside");
        var commands = new ConcurrentQueue<(string Host, string Script)>();
        foreach (var host in fixture.Hosts)
            host.CommandHandler = (session, command, _) =>
            {
                commands.Enqueue((session.Target.Id, command.Script));
                return Respond(0);
            };
        var pipeline = PipelineBuilder.Build("ancestor", graph =>
            graph.Scope(new UnionSelector(new HostSelector("a"), new HostSelector("b")), outer =>
            {
                outer.When(true, branch => branch.Scope(new HostSelector("outside"), disjoint =>
                {
                    disjoint.ExecWrite(new ShellCommand("outside worked"));
                    disjoint.Scope(new HostSelector("b"), reentry => reentry.ExecWrite(new ShellCommand("reentered")));
                }));
            }, dispatch: new DispatchPolicy.Serial()));

        var result = await fixture.Engine.ApplyAsync(fixture.Request(pipeline));

        Assert.True(result.Succeeded, Describe(result.Diagnostics));
        Assert.Equal([("outside", "outside worked"), ("outside", "outside worked"), ("b", "reentered")], commands.ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoresPreviouslyRunningServiceWhenStopResponseIsLost(bool cancel)
    {
        var fixture = new EngineFixture("a");
        var host = fixture.Hosts[0];
        host.Services[AdGuard.Name] = ServiceState.Running;
        using var cancellation = new CancellationTokenSource();
        InMemoryTargetSession? disconnected = null;
        host.CommandHandler = (session, command, token) =>
        {
            if (ReferenceEquals(session, disconnected))
                throw new EndOfStreamException();
            if (command.Script.StartsWith("systemctl stop", StringComparison.Ordinal))
            {
                host.Services[AdGuard.Name] = ServiceState.Stopped;
                disconnected = session;
                if (cancel)
                    cancellation.Cancel();
                token.ThrowIfCancellationRequested();
                throw new EndOfStreamException();
            }
            return Pass();
        };
        var pipeline = PipelineBuilder.Build("recovery", graph =>
            graph.ServiceAction(graph.Platform.Linux(AdGuard), ServiceAction.Stop));
        var run = fixture.Engine.ApplyAsync(fixture.Request(pipeline), cancellationToken: cancellation.Token);

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await run);
        else
            Assert.False((await run).Succeeded);
        Assert.NotNull(disconnected);
        Assert.Equal(ServiceState.Running, host.Services[AdGuard.Name]);
        Assert.Equal(3, host.Sessions.Count);
        Assert.All(host.Sessions, session => Assert.True(session.IsDisposed));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NonzeroServiceStopRecoversAndReportsRecoveryFailure(bool recoverySucceeds)
    {
        var fixture = new EngineFixture("a");
        var host = fixture.Hosts[0];
        host.Services[AdGuard.Name] = ServiceState.Running;
        var starts = 0;
        host.CommandHandler = (_, command, _) =>
        {
            if (command.Script.StartsWith("systemctl stop", StringComparison.Ordinal))
            {
                host.Services[AdGuard.Name] = ServiceState.Stopped;
                return Respond(1);
            }
            if (command.Script.StartsWith("systemctl start", StringComparison.Ordinal))
            {
                starts++;
                return recoverySucceeds ? Pass() : Respond(1);
            }
            return Pass();
        };
        var pipeline = PipelineBuilder.Build("recover failed stop", graph =>
            graph.ServiceAction(graph.Platform.Linux(AdGuard), ServiceAction.Stop));

        var result = await fixture.Engine.ApplyAsync(fixture.Request(pipeline));

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "SERVICE_ACTION");
        Assert.Equal(!recoverySucceeds, result.Diagnostics.Any(diagnostic => diagnostic.Code == "SERVICE_RECOVERY"));
        Assert.Equal(1, starts);
        Assert.Equal(recoverySucceeds ? ServiceState.Running : ServiceState.Stopped, host.Services[AdGuard.Name]);
    }

    [Fact]
    public async Task MissingTransportDuringServiceRecoveryPreservesBothDiagnostics()
    {
        var fixture = new EngineFixture("a");
        var host = fixture.Hosts[0];
        host.Services[AdGuard.Name] = ServiceState.Running;
        var match = true;
        var selections = 0;
        host.CommandHandler = (_, command, _) =>
        {
            if (command.Script.StartsWith("systemctl stop", StringComparison.Ordinal))
            {
                host.Services[AdGuard.Name] = ServiceState.Stopped;
                match = false;
                return Respond(1);
            }
            return Pass();
        };
        var transport = new SelectingTargetTransport([_ =>
        {
            selections++;
            return match ? fixture.Transport : null;
        }], null);
        var engine = new GantryEngine(transport, fixture.Resolver);
        var pipeline = PipelineBuilder.Build("recover failed stop", graph =>
            graph.ServiceAction(graph.Platform.Linux(AdGuard), ServiceAction.Stop));

        var result = await engine.ApplyAsync(fixture.Request(pipeline));

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "SERVICE_ACTION");
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "SERVICE_RECOVERY");
        var missing = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Code == "TARGET_TRANSPORT_UNAVAILABLE");
        Assert.Contains("'a'", missing.Message);
        Assert.Contains("AddTargetTransport", missing.Message);
        Assert.Equal(3, selections);
        Assert.Equal(2, host.Sessions.Count);
        Assert.Equal(ServiceState.Stopped, host.Services[AdGuard.Name]);
    }

    [Fact]
    public async Task MissingTransportDuringStageCleanupPreservesOriginalFailure()
    {
        var fixture = new EngineFixture("a");
        var host = fixture.Hosts[0];
        var match = true;
        var selections = 0;
        host.AfterFileStaging = async (_, _) =>
        {
            match = false;
            await host.Sessions.Last().DisposeAsync();
            throw new IOException("Stage operation failed.");
        };
        var transport = new SelectingTargetTransport([_ =>
        {
            selections++;
            return match ? fixture.Transport : null;
        }], null);
        var engine = new GantryEngine(transport, fixture.Resolver);
        var pipeline = PipelineBuilder.Build("write file", graph =>
            graph.WriteFile(graph.Platform.Linux("/config"), Bytes("new content")));

        var result = await engine.ApplyAsync(fixture.Request(pipeline));

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "STEP_FAILED");
        var missing = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Code == "TARGET_TRANSPORT_UNAVAILABLE");
        Assert.Contains("'a'", missing.Message);
        Assert.Contains("AddTargetTransport", missing.Message);
        Assert.Equal(3, selections);
        Assert.Equal(2, host.Sessions.Count);
        Assert.False(host.Files.ContainsKey("/config"));
    }

    [Fact]
    public async Task SuccessfulStopStaysStoppedWhenAnotherHostFails()
    {
        var fixture = new EngineFixture("a", "b");
        var stopped = fixture.Hosts[0];
        var failed = fixture.Hosts[1];
        stopped.Services[AdGuard.Name] = ServiceState.Running;
        failed.CommandHandler = (_, command, _) => command.Script == "fail" ? Respond(1) : Pass();
        var pipeline = PipelineBuilder.Build("intentional stop", graph =>
        {
            graph.Scope(new HostSelector("a"), scope => scope.ServiceAction(scope.Platform.Linux(AdGuard), ServiceAction.Stop));
            graph.Scope(new HostSelector("b"), scope => scope.ExecWrite(new ShellCommand("fail")));
        });

        var result = await fixture.Engine.ApplyAsync(fixture.Request(pipeline));

        Assert.False(result.Succeeded);
        Assert.Equal(ServiceState.Stopped, stopped.Services[AdGuard.Name]);
    }

    [Fact]
    public async Task RecoveredRescueStillRestoresAnUncertainStop()
    {
        var fixture = new EngineFixture("a");
        var host = fixture.Hosts[0];
        host.Services[AdGuard.Name] = ServiceState.Running;
        host.CommandHandler = (_, command, _) =>
        {
            if (command.Script.StartsWith("systemctl stop", StringComparison.Ordinal))
            {
                host.Services[AdGuard.Name] = ServiceState.Stopped;
                throw new EndOfStreamException();
            }
            return command.Script == "rescue" ? Respond(0) : Pass();
        };
        var pipeline = PipelineBuilder.Build("uncertain stop", graph => graph.Scope(new AllTargets(),
            scope => scope.ServiceAction(scope.Platform.Linux(AdGuard), ServiceAction.Stop),
            onFailure: StepBuilder.Rescue(rescue => rescue.ExecWrite(new ShellCommand("rescue")), RescueReport.Recovered)));

        var result = await fixture.Engine.ApplyAsync(fixture.Request(pipeline));

        Assert.True(result.Succeeded, Describe(result.Diagnostics));
        Assert.Contains(result.Steps, step => step.Outcome == StepOutcome.Recovered);
        Assert.Equal(ServiceState.Running, host.Services[AdGuard.Name]);
    }

    [Theory]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.Windows)]
    public async Task RejectedServiceSettingsLeaveTheRunningServiceUntouched(TargetOs os)
    {
        var fixture = new EngineFixture(os, "a");
        var host = fixture.Hosts[0];
        var linux = new SystemdServiceSpec("metrics", WorkingDirectory: "/invalid\npath");
        var windows = new WindowsServiceSpec("metrics", "DOMAIN\\password-required", WindowsServiceStartupType.Automatic);
        host.Services["metrics"] = ServiceState.Running;
        var operations = new List<string>();
        host.CommandHandler = (_, command, _) =>
        {
            var operation = command.Environment!["GANTRY_ENGINE_OPERATION"];
            operations.Add(operation);
            return os == TargetOs.Windows && operation == "service-settings-check" ? Respond(1) : Pass();
        };
        var pipeline = PipelineBuilder.Build("reject settings", graph => graph.ServiceEnsure(graph.Platform.Select(linux, windows)));

        var result = await fixture.Engine.ApplyAsync(fixture.Request(pipeline));

        Assert.False(result.Succeeded);
        Assert.Equal(["service-read", "service-settings-check"], operations);
        Assert.Equal(ServiceState.Running, host.Services["metrics"]);
    }

    [Theory]
    [InlineData(ServiceState.Running)]
    [InlineData(ServiceState.Stopped)]
    public async Task FailedServiceSettingsWriteRestoresTheRunningService(ServiceState desired)
    {
        var fixture = new EngineFixture("a");
        var host = fixture.Hosts[0];
        var service = new SystemdServiceSpec("metrics", WorkingDirectory: "/new");
        var oldSettings = service with { WorkingDirectory = "/old" };
        host.Services[service.Name] = ServiceState.Running;
        host.ServiceSettings[service.Name] = oldSettings;
        ServiceState? stateAtWrite = null;
        host.CommandHandler = (_, command, _) =>
        {
            if (command.Environment?.Values.Contains("service-settings-set") != true)
                return Pass();

            stateAtWrite = host.Services[service.Name];
            return Respond(1);
        };
        var pipeline = PipelineBuilder.Build("write settings", graph =>
            graph.ServiceEnsure(graph.Platform.Linux(service), desired));

        var result = await fixture.Engine.ApplyAsync(fixture.Request(pipeline));

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "SERVICE_SETTINGS");
        Assert.Equal(ServiceState.Stopped, stateAtWrite);
        Assert.Equal(ServiceState.Running, host.Services[service.Name]);
        Assert.Equal(oldSettings, host.ServiceSettings[service.Name]);
    }

    [Theory]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.Windows)]
    public async Task InterruptedServiceConfigUpdateRestoresTheRunningService(TargetOs os)
    {
        var fixture = new EngineFixture(os, "a");
        var host = fixture.Hosts[0];
        var linux = new SystemdServiceSpec("metrics", WorkingDirectory: "/new");
        var windows = new WindowsServiceSpec("metrics", "NT AUTHORITY\\LocalService", WindowsServiceStartupType.Automatic);
        const string name = "metrics";
        host.Services[name] = ServiceState.Running;
        var newSettings = os == TargetOs.Linux ? (ServiceSpec)linux : windows;
        host.ServiceSettings[name] = os == TargetOs.Linux ? linux with { WorkingDirectory = "/old" } :
            windows with { Account = "LocalSystem" };
        using var cancellation = new CancellationTokenSource();
        host.CommandHandler = (_, command, token) =>
        {
            if (command.Environment?.Values.Contains("service-settings-set") == true)
            {
                Assert.Equal(ServiceState.Stopped, host.Services[name]);
                host.ServiceSettings[name] = newSettings;
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }
            return Pass();
        };
        var pipeline = PipelineBuilder.Build("reconfigure", graph =>
            graph.ServiceEnsure(graph.Platform.Select(linux, windows), name: "Ensure metrics"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Engine.ApplyAsync(fixture.Request(pipeline), cancellationToken: cancellation.Token));
        Assert.Equal(ServiceState.Running, host.Services[name]);
        Assert.Equal(newSettings, host.ServiceSettings[name]);

        host.CommandHandler = null;
        var retry = await fixture.Engine.ApplyAsync(fixture.Request(pipeline));

        Assert.True(retry.Succeeded, Describe(retry.Diagnostics));
        Assert.Equal(StepOutcome.Unchanged, Assert.Single(retry.Steps).Outcome);
        Assert.Equal(ServiceState.Running, host.Services[name]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ElevatedOrdinaryWritesDoNotTransferSetIdBits(bool transform)
    {
        var target = new TargetHost("a", "a", TargetOs.Linux) { Elevate = true };
        var transport = new InMemoryTargetTransport();
        var host = transport.AddHost(target);
        const UnixFileMode ordinary = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        const string destination = "/program";
        host.Files[destination] = Bytes("old");
        host.Ownership[destination] = ("agent", "agent");
        host.Modes[destination] = ordinary | UnixFileMode.SetUser | UnixFileMode.SetGroup;
        var pipeline = PipelineBuilder.Build("write program", graph =>
        {
            var path = graph.Platform.Linux(destination);
            if (transform)
                graph.TransformFile(path, _ => Bytes("new"));
            else
                graph.WriteFile(path, Bytes("new"));
        });
        var engine = new GantryEngine(transport, new TrackingResolver());
        var result = await engine.ApplyAsync(new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [target] }));

        Assert.True(result.Succeeded, Describe(result.Diagnostics));
        Assert.Equal("new", Encoding.UTF8.GetString(host.Files[destination]));
        Assert.Equal(ordinary, host.Modes[destination]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SecretStageIsRemovedWhenItsReplyIsLost(bool cancel)
    {
        var fixture = new EngineFixture("a");
        var host = fixture.Hosts[0];
        using var cancellation = new CancellationTokenSource();
        string? stagedPath = null;
        host.AfterFileStaging = async (path, token) =>
        {
            Assert.True(host.Files.ContainsKey(path));
            stagedPath = path;
            await host.Sessions.Last().DisposeAsync();
            if (cancel)
                cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            throw new EndOfStreamException();
        };
        var pipeline = PipelineBuilder.Build("stage secret", graph =>
            graph.WriteSecretFile(graph.Platform.Linux("/secret"), new SecretRef("test", "key"), graph.Platform.Linux(Private)));
        var run = fixture.Engine.ApplyAsync(fixture.Request(pipeline), cancellationToken: cancellation.Token);

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        else
            Assert.False((await run).Succeeded);
        Assert.NotNull(stagedPath);
        Assert.Empty(host.Files);
        Assert.Equal(3, host.Sessions.Count);
    }

    [Fact]
    public async Task CustomSecretProviderKindUsesTheHostResolver()
    {
        var fixture = new EngineFixture("a");
        var pipeline = PipelineBuilder.Build("custom provider", graph =>
            graph.WriteSecretFile(graph.Platform.Linux("/secret"), new SecretRef("test", "key"), graph.Platform.Linux(Private)));
        var environment = fixture.Environment with { SecretProviders = [new SecretProviderConfig("test", "custom")] };
        var result = await fixture.Engine.ApplyAsync(new EngineRequest(pipeline, environment));

        Assert.True(result.Succeeded, Describe(result.Diagnostics));
        Assert.Equal(fixture.Resolver.Content, Encoding.UTF8.GetString(fixture.Hosts[0].Files["/secret"]));
    }

    [Fact]
    public async Task PlanDefersTransformOfAFileThatAnEarlierStepWillCreate()
    {
        var fixture = new EngineFixture("a");
        var calls = 0;
        var pipeline = PipelineBuilder.Build("deferred", graph =>
        {
            var path = graph.Platform.Linux("/new");
            graph.WriteFile(path, Bytes("created"));
            graph.TransformFile(path, current =>
            {
                calls++;
                return Bytes(FileText(current ?? throw new InvalidOperationException()) + " updated");
            }, name: "Transform");
        });

        var plan = await fixture.Engine.PlanAsync(fixture.Request(pipeline));

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        AssertStep(plan, "Transform", PlanDisposition.Deferred, "Provisional");
        Assert.Equal(0, calls);
        Assert.True((await fixture.Engine.ApplyAsync(fixture.Request(pipeline))).Succeeded);
        Assert.Equal(1, calls);
        Assert.Equal("created updated", Encoding.UTF8.GetString(fixture.Hosts[0].Files["/new"]));
    }

    [Fact]
    public async Task TransformRejectsAWriteImmediatelyBeforePublication()
    {
        var fixture = new EngineFixture("a");
        var host = fixture.Hosts[0];
        host.Files["/config"] = Bytes("old");
        host.BeforeFilePublication = (path, _) =>
        {
            host.Files[path] = Bytes("concurrent writer");
            return ValueTask.CompletedTask;
        };
        var pipeline = PipelineBuilder.Build("conditional", graph =>
            graph.TransformFile(graph.Platform.Linux("/config"), _ => Bytes("transformed")));

        var result = await fixture.Engine.ApplyAsync(fixture.Request(pipeline));

        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "FILE_CHANGED");
        Assert.Equal("concurrent writer", Encoding.UTF8.GetString(host.Files["/config"]));
        Assert.Single(host.Files);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SecretDriftReadClearsTransportBufferOnSuccessAndFailure(bool fail)
    {
        var fixture = new EngineFixture("a");
        var host = fixture.Hosts[0];
        var buffer = Bytes("remote secret");
        host.SecretFileReader = (_, _) => ValueTask.FromResult<ZeroingBuffer?>(new ZeroingBuffer(buffer));
        host.Files["/secret"] = Bytes("remote secret");
        host.Modes["/secret"] = Private.Mode;
        var access = Private with { Owner = "root" };
        if (fail)
            host.CommandHandler = (_, command, _) => command.Script.Contains("stat --printf", StringComparison.Ordinal)
                ? Respond(1) : Pass();
        var pipeline = PipelineBuilder.Build("zero", graph => graph.WriteSecretFile(graph.Platform.Linux("/secret"),
            new SecretRef("test", "key"), graph.Platform.Linux(access)));

        var result = await fixture.Engine.PlanAsync(fixture.Request(pipeline));

        Assert.Equal(!fail, result.Succeeded);
        Assert.All(buffer, value => Assert.Equal(0, value));
    }

    [Theory]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.Windows)]
    public async Task EnsureReconcilesSettingsEvenWhenTheServiceIsAlreadyRunning(TargetOs os)
    {
        var fixture = new EngineFixture(os, "a");
        var host = fixture.Hosts[0];
        var linux = new SystemdServiceSpec("metrics", "metrics", "/opt/metrics", Enabled: true);
        var windows = new WindowsServiceSpec("metrics", "NT SERVICE\\metrics", WindowsServiceStartupType.Automatic);
        host.Services["metrics"] = ServiceState.Running;
        host.ServiceSettings["metrics"] = os == TargetOs.Linux
            ? linux with { Enabled = false, WorkingDirectory = "/old" }
            : windows with { StartupType = WindowsServiceStartupType.Manual };
        var pipeline = PipelineBuilder.Build("service", graph =>
            graph.ServiceEnsure(graph.Platform.Select(linux, windows), name: "Ensure metrics"));

        var plan = await fixture.Engine.PlanAsync(fixture.Request(pipeline));
        var apply = await fixture.Engine.ApplyAsync(fixture.Request(pipeline));

        AssertStep(plan, "Ensure metrics", PlanDisposition.Change, "Service settings");
        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.Equal(os == TargetOs.Linux ? (ServiceSpec)linux : windows, host.ServiceSettings["metrics"]);
        Assert.Equal(ServiceState.Running, host.Services["metrics"]);
        Assert.Contains((await fixture.Engine.PlanAsync(fixture.Request(pipeline))).Steps,
            step => step.Path[^1] == "Ensure metrics" && step.Disposition == PlanDisposition.NoChange);
    }

    [Fact]
    public async Task OfflineCheckPointsToProviderSettingsAndIncompatibleSession()
    {
        using var fixture = new YamlFixture();
        var path = Path.Combine(fixture.Directory, "providers.yaml");
        File.WriteAllText(path, """
            name: home
            targets: [{id: windows, os: windows, address: localhost}]
            secretProviders:
              - id: mystery
                kind: unsupported
              - id: local
                kind: file
              - id: controller-env
                kind: env
                settings:
                  prefix: 123
            """);
        var environment = new SolutionLoader().LoadEnvironment(path);
        var graph = PipelineBuilder.Build("offline", pipeline =>
            pipeline.Scope(new AllTargets(), scope => scope.Session("Wrong shell", _ => { }, _ => { }, shell: ShellKind.Sh)));

        var check = await new GantryServiceFactory().Create(environment, skipSecrets: true)
            .CheckAsync(new EngineRequest(graph, environment));

        Assert.False(check.Succeeded);
        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "SECRET_PROVIDER_CONFIG" && diagnostic.Line == 5);
        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "SECRET_PROVIDER_CONFIG" && diagnostic.Line == 6);
        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "SECRET_PROVIDER_CONFIG" && diagnostic.Line == 11);
        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "SESSION_SHELL" &&
            diagnostic.Message.Contains("Wrong shell", StringComparison.Ordinal));
        Assert.All(check.Diagnostics, diagnostic => Assert.Equal(path, diagnostic.FilePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScrubsCustomSecretResolverExceptions(bool cancellationException)
    {
        const string privateText = "private-resolver-failure";
        var fixture = new EngineFixture("a");
        fixture.Resolver.Failure = cancellationException
            ? new OperationCanceledException(privateText)
            : new PipelineFailureException("RESOLVER_EXCEPTION", privateText);
        var pipeline = PipelineBuilder.Build("secrets", graph =>
            graph.WriteSecretFile(graph.Platform.Linux("/secret"), new SecretRef("test", "key"),
                graph.Platform.Linux(Private)));

        var result = await fixture.Engine.PlanAsync(fixture.Request(pipeline));

        Assert.False(result.Succeeded);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("STEP_FAILED", diagnostic.Code);
        Assert.DoesNotContain(privateText, diagnostic.Message);
        Assert.Null(diagnostic.Suggestion);
    }

    [Fact]
    public async Task AppliesPosixModeBeforeTransferringStagedOwnership()
    {
        var fixture = new EngineFixture("a");
        var host = fixture.Hosts[0];
        var desired = new PosixFileAccess("agent", "agent", UnixFileMode.UserRead);
        var ownershipWasSet = false;
        host.CommandHandler = (_, command, _) =>
        {
            if (command.Script.Contains("chown --", StringComparison.Ordinal))
            {
                var path = command.Environment!["GANTRY_ENGINE_PATH"];
                ownershipWasSet = host.Modes.GetValueOrDefault(path) == desired.Mode;
            }
            return Pass();
        };
        var pipeline = PipelineBuilder.Build("permissions", graph =>
            graph.WriteFile(graph.Platform.Linux("/config"), Bytes("config"), graph.Platform.Linux(desired)));

        var result = await fixture.Engine.ApplyAsync(fixture.Request(pipeline));

        Assert.True(result.Succeeded, Describe(result.Diagnostics));
        Assert.True(ownershipWasSet);
        Assert.Equal(("agent", "agent"), host.Ownership["/config"]);
        Assert.Single(host.Files);
    }

    private static ValueTask<CommandResult?> Respond(int code, string output = "") =>
        ValueTask.FromResult<CommandResult?>(new CommandResult(code, output, ""));

    private static ValueTask<CommandResult?> Pass() => ValueTask.FromResult<CommandResult?>(null);

    private sealed class EngineFixture
    {
        public EngineFixture(params string[] hosts) : this(TargetOs.Linux, hosts) { }

        public EngineFixture(TargetOs os, params string[] hosts)
        {
            var targets = hosts.Select(id => new TargetHost(id, id, os)).ToArray();
            Hosts = targets.Select(Transport.AddHost).ToArray();
            Environment = new EnvironmentConfig("test")
            {
                Targets = targets,
                SecretProviders = [new SecretProviderConfig("test", "env")]
            };
            Engine = new GantryEngine(Transport, Resolver);
        }

        public InMemoryTargetTransport Transport { get; } = new();
        public TrackingResolver Resolver { get; } = new();
        public InMemoryTarget[] Hosts { get; }
        public EnvironmentConfig Environment { get; }
        public GantryEngine Engine { get; }

        public EngineRequest Request(Pipeline pipeline) => new(pipeline, Environment);
    }

    private sealed class TrackingResolver : ISecretResolver
    {
        public ConcurrentQueue<byte[]> Buffers { get; } = new();
        public string Content { get; set; } = "test secret";
        public Exception? Failure { get; set; }

        public ValueTask<SecretResolveResult> ResolveAsync(SecretRef reference, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Failure is { } failure)
                throw failure;
            var bytes = Bytes(Content);
            Buffers.Enqueue(bytes);
            return ValueTask.FromResult<SecretResolveResult>(new SecretResolveResult.Ok(new SecretLease(bytes)));
        }
    }

    private sealed class RecordedEvents(Action<ExecutionEvent>? capture = null) : IProgress<ExecutionEvent>
    {
        public ConcurrentQueue<ExecutionEvent> Items { get; } = new();

        public void Report(ExecutionEvent value)
        {
            Items.Enqueue(value);
            capture?.Invoke(value);
        }
    }

    private sealed class YamlFixture : IDisposable
    {
        public YamlFixture()
        {
            Directory = System.IO.Directory.CreateTempSubdirectory("gantry-engine-test-").FullName;
            System.IO.Directory.CreateDirectory(Path.Combine(Directory, "environments"));
        }

        public string Directory { get; }

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
