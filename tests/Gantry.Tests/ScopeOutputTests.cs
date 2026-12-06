using System.Collections.Concurrent;
using System.Text;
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

public sealed class ScopeOutputTests
{
    [Fact]
    public async Task SingleHostOutputFeedsControllerReadAndLaterTargetScope()
    {
        var events = new RecordedEvents();
        var fixture = new PipelineFixture()
            .WithTarget(Host("producer"), target => target.WithFile("/source", "sample value"))
            .WithTarget(Host("consumer"))
            .WithEvents(events);
        var reads = 0;
        var pipeline = PipelineBuilder.Build("transfer", graph =>
        {
            ScopeOutput<string> value = graph.ScopeOutput(new ExactlyOneSelector(new HostSelector("producer")), scope =>
            {
                var file = scope.ReadFile(scope.Platform.Linux("/source"), name: "Read source");
                return scope.Compute(file, data => Encoding.UTF8.GetString(data!.Value.Span));
            }, name: "Read producer");
            var transformed = graph.LocalRead(value, (text, _) =>
            {
                reads++;
                return ValueTask.FromResult(text.ToUpperInvariant());
            }, name: "Transform locally");
            graph.Scope(new HostSelector("consumer"), scope =>
            {
                var content = scope.Compute<string, ReadOnlyMemory<byte>>(transformed, Bytes);
                scope.WriteFile(scope.Platform.Linux("/destination"), content, name: "Write destination");
            });
        });

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertChanged("consumer", "Write destination");
        Assert.Equal(1, reads);
        Assert.Equal("controller", Assert.Single(plan.Steps, step => step.Path[^1] == "Transform locally").TargetId);
        fixture.Target("consumer").AssertFileMissing("/destination");

        var apply = await fixture.ApplyAsync(pipeline);
        apply.AssertSucceeded().AssertChanged("consumer", "Write destination");
        Assert.Equal(3, reads); // One explicit plan, one preflight plan and one apply.
        fixture.Target("consumer").AssertFile("/destination", "SAMPLE VALUE");
        Assert.Equal("controller", Assert.Single(apply.Steps, step => step.Path[^1] == "Transform locally").TargetId);
        var localEvents = events.Items.Where(item => item.Path[^1] == "Transform locally").ToArray();
        Assert.NotEmpty(localEvents);
        Assert.All(localEvents, item => Assert.Equal("controller", item.TargetId));
        Assert.Equal(2, localEvents.Count(item => item.Phase == ExecutionPhase.Plan && item.Kind == ExecutionEventKind.StepCompleted));
        Assert.Single(localEvents, item => item.Phase == ExecutionPhase.Apply && item.Kind == ExecutionEventKind.StepCompleted);
    }

    [Fact]
    public async Task MapExportsAllBatchesAndControllerDelegatesRunOncePerPhaseAcrossHosts()
    {
        var fixture = new PipelineFixture().WithTarget(Host("b")).WithTarget(Host("a"));
        var snapshots = new List<IReadOnlyDictionary<string, string>>();
        var actions = 0;
        var pipeline = PipelineBuilder.Build("collect", graph =>
        {
            ScopeOutput<IReadOnlyDictionary<string, string>> output = graph.ScopeOutputs(new AllTargets(), scope =>
                scope.Compute(scope.Target(), target => $"value-{target.Id}"),
                dispatch: new DispatchPolicy.Serial(), name: "Collect hosts");
            var joined = graph.LocalRead(output, (values, _) =>
            {
                snapshots.Add(values);
                return ValueTask.FromResult(string.Join(",", values.OrderBy(pair => pair.Key).Select(pair => pair.Value)));
            }, name: "Join values");
            var published = graph.LocalAction(joined, (value, _) =>
            {
                actions++;
                return ValueTask.FromResult(value);
            }, name: "Publish locally");
            graph.Scope(new AllTargets(), scope =>
            {
                var content = scope.Compute<string, ReadOnlyMemory<byte>>(published, Bytes, name: "Render result");
                scope.WriteFile(scope.Platform.Linux("/result"), content, name: "Write result");
            });
        });

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertStep("controller", "Publish locally", PlanDisposition.Deferred)
            .AssertStep("a", "Write result", PlanDisposition.Deferred)
            .AssertStep("b", "Write result", PlanDisposition.Deferred);
        Assert.Single(snapshots);
        Assert.Equal(0, actions);
        fixture.Target("a").AssertFileMissing("/result");
        fixture.Target("b").AssertFileMissing("/result");

        var apply = await fixture.ApplyAsync(pipeline);
        apply.AssertSucceeded().AssertStep("controller", "Publish locally", StepOutcome.Changed);
        Assert.Equal(3, snapshots.Count);
        Assert.All(snapshots, snapshot =>
        {
            Assert.Equal(2, snapshot.Count);
            Assert.Equal("value-a", snapshot["a"]);
            Assert.Equal("value-b", snapshot["b"]);
        });
        Assert.Equal(1, actions);
        fixture.Target("a").AssertFile("/result", "value-a,value-b");
        fixture.Target("b").AssertFile("/result", "value-a,value-b");
    }

    [Fact]
    public async Task ApplyOnlyProducerDefersItsExportAndDependentReadUntilApply()
    {
        const string command = "generate sample result";
        var fixture = new PipelineFixture().WithTarget(Host("a"), target =>
            target.WithCommandResponse(command, new CommandResult(0, "generated sample", "")));
        var consumed = new List<string>();
        var pipeline = PipelineBuilder.Build("generate", graph =>
        {
            var result = graph.ScopeOutput(new HostSelector("a"), scope =>
                scope.ExecWrite(new ShellCommand(command), name: "Generate"));
            graph.LocalRead(result, (value, _) =>
            {
                consumed.Add(value.StandardOutput);
                return ValueTask.FromResult(value.StandardOutput);
            }, name: "Consume generated value");
        });

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertStep("a", "Generate", PlanDisposition.Deferred)
            .AssertStep("controller", "Consume generated value", PlanDisposition.Deferred);
        Assert.Empty(consumed);
        Assert.Empty(fixture.Target("a").Commands);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        Assert.Equal("generated sample", Assert.Single(consumed));
        fixture.Target("a").AssertCommandInvoked(command, count: 1);
    }

    [Fact]
    public async Task DeferredScopeOutputPreventsDestinationReadUntilApply()
    {
        const string command = "generate fixture content";
        const string destination = "/destination";
        var transport = new InMemoryTargetTransport();
        var producer = transport.AddHost(Host("producer"));
        var consumer = transport.AddHost(Host("consumer"));
        var produced = false;
        var reads = 0;
        producer.CommandHandler = (_, request, _) =>
        {
            if (request.Script != command)
                return ValueTask.FromResult<CommandResult?>(null);
            produced = true;
            return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "sample content", ""));
        };
        consumer.FileRead = (_, path) =>
        {
            if (path != destination)
                return;
            reads++;
            if (!produced)
                throw new IOException("Destination is unavailable before generation.");
        };
        var pipeline = PipelineBuilder.Build("deferred file content", graph =>
        {
            ScopeOutput<ReadOnlyMemory<byte>> content = graph.ScopeOutput(new HostSelector("producer"), scope =>
            {
                var generated = scope.ExecWrite(new ShellCommand(command), name: "Generate");
                return scope.Compute(generated, result => Bytes(result.StandardOutput));
            });
            graph.Scope(new HostSelector("consumer"), scope =>
                scope.WriteFile(scope.Platform.Linux(destination), content, name: "Write destination"));
        });
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [producer.Target, consumer.Target] });
        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));

        var plan = await engine.PlanAsync(request);
        plan.AssertSucceeded().AssertStep("producer", "Generate", PlanDisposition.Deferred)
            .AssertStep("consumer", "Write destination", PlanDisposition.Deferred);
        Assert.False(produced);
        Assert.Equal(0, reads);
        Assert.Empty(consumer.Files);

        (await engine.ApplyAsync(request)).AssertSucceeded().AssertChanged("consumer", "Write destination");
        Assert.True(produced);
        Assert.True(reads > 0);
        Assert.Equal("sample content", Encoding.UTF8.GetString(consumer.Files[destination]));
    }

    [Fact]
    public async Task DeferredControllerChangePreventsServiceProbesUntilApply()
    {
        var transport = new InMemoryTargetTransport();
        var consumer = transport.AddHost(Host("consumer"));
        var service = new SystemdServiceSpec("sample-service", WorkingDirectory: "/sample");
        consumer.Services[service.Name] = ServiceState.Running;
        consumer.ServiceSettings[service.Name] = service;
        var produced = false;
        var probes = 0;
        var stops = 0;
        consumer.CommandHandler = (_, command, _) =>
        {
            if (command.Environment?.GetValueOrDefault("GANTRY_ENGINE_OPERATION") is "service-read" or "service-settings-check")
            {
                probes++;
                if (!produced)
                    throw new IOException("Service is unavailable before the controller action.");
            }
            return ValueTask.FromResult<CommandResult?>(null);
        };
        consumer.ServiceStopped = (_, _, _) =>
        {
            stops++;
            return ValueTask.CompletedTask;
        };
        var pipeline = PipelineBuilder.Build("deferred service restart", graph =>
        {
            var changed = graph.LocalAction(_ =>
            {
                produced = true;
                return ValueTask.FromResult(new ChangeResult(true));
            }, name: "Controller action");
            graph.Scope(new HostSelector("consumer"), scope =>
                scope.ServiceEnsure(scope.Platform.Linux(service), restartOnChange: [changed], name: "Ensure service"));
        });
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [consumer.Target] });
        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));

        var plan = await engine.PlanAsync(request);
        plan.AssertSucceeded().AssertStep("controller", "Controller action", PlanDisposition.Deferred)
            .AssertStep("consumer", "Ensure service", PlanDisposition.Deferred);
        Assert.False(produced);
        Assert.Equal(0, probes);
        Assert.Equal(0, stops);

        (await engine.ApplyAsync(request)).AssertSucceeded().AssertChanged("consumer", "Ensure service");
        Assert.True(produced);
        Assert.True(probes > 0);
        Assert.Equal(1, stops);
        Assert.Equal(ServiceState.Running, consumer.Services[service.Name]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedProducerStopsConsumersEvenWhenRescued(bool rescue)
    {
        const string command = "generate fixture result";
        var fixture = new PipelineFixture().WithTarget(Host("a"), target =>
            target.WithCommandResponse(command, new CommandResult(1, "", "failed")));
        var consumed = 0;
        var pipeline = PipelineBuilder.Build("failed producer", graph =>
        {
            var result = graph.ScopeOutput(new AllTargets(),
                scope => scope.ExecWrite(new ShellCommand(command), name: "Generate"),
                onFailure: rescue ? StepBuilder.Rescue(scope => scope.Assert(true), RescueReport.Recovered) : null);
            graph.LocalRead(result, (_, _) => ValueTask.FromResult(++consumed), name: "Consume");
        });

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertStep("controller", "Consume", PlanDisposition.Deferred);
        var apply = await fixture.ApplyAsync(pipeline);
        Assert.False(apply.Succeeded);
        Assert.Contains(apply.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.Code == (rescue ? "SCOPE_EXPORT_MISSING" : "EXEC_WRITE_FAILED"));
        if (rescue)
            Assert.Contains(apply.Steps, step => step.Outcome == StepOutcome.Recovered);
        Assert.DoesNotContain(apply.Steps, step => step.Path[^1] == "Consume");
        Assert.Equal(0, consumed);
        fixture.Target("a").AssertCommandInvoked(command, count: 1);
    }

    [Fact]
    public async Task ReusedPipelineExportsCurrentStateIncludingNull()
    {
        var fixture = new PipelineFixture().WithTarget(Host("a"));
        var values = new List<string?>();
        var pipeline = PipelineBuilder.Build("nullable export", graph =>
        {
            var output = graph.ScopeOutput(new AllTargets(), scope =>
                scope.ReadFile(scope.Platform.Linux("/source")));
            graph.LocalRead(output, (value, _) =>
            {
                var text = value is { } data ? Encoding.UTF8.GetString(data.Span) : null;
                values.Add(text);
                return ValueTask.FromResult(text);
            });
        });

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        Assert.Equal(new string?[] { null, null }, values);
        fixture.Target("a").WithFile("/source", "current");
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        Assert.Equal(new string?[] { null, null, "current", "current" }, values);
    }

    [Fact]
    public async Task PartialMapDefersWholeExportForLaterScope()
    {
        var fixture = new PipelineFixture()
            .WithTarget(Host("a", "source"), target => target.WithFile("/source", "old a"))
            .WithTarget(Host("b", "source"), target => target.WithFile("/source", "sample b"))
            .WithTarget(Host("consumer"));
        var pipeline = PipelineBuilder.Build("partial map", graph =>
        {
            var output = graph.ScopeOutputs(new GroupSelector("source"), scope =>
            {
                var first = scope.Compute(scope.Target(), target => target.Id == "a");
                scope.When(first, branch => branch.WriteFile(branch.Platform.Linux("/source"), Bytes("sample a")));
                return scope.ReadFile(scope.Platform.Linux("/source"), "Read source");
            }, dispatch: new DispatchPolicy.Batch(1));
            graph.Scope(new HostSelector("consumer"), scope =>
            {
                var rendered = scope.Compute(output, map => Bytes(string.Join(",",
                    map.OrderBy(pair => pair.Key).Select(pair => Encoding.UTF8.GetString(pair.Value!.Value.Span)))));
                scope.WriteFile(scope.Platform.Linux("/result"), rendered, name: "Write map");
            });
        });

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertStep("a", "Read source", PlanDisposition.Deferred)
            .AssertStep("b", "Read source", PlanDisposition.NoChange)
            .AssertStep("consumer", "Write map", PlanDisposition.Deferred);
        fixture.Target("consumer").AssertFileMissing("/result");
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        fixture.Target("consumer").AssertFile("/result", "sample a,sample b");
    }

    [Fact]
    public async Task RejectsConsumerBeforeProducer()
    {
        var fixture = new PipelineFixture().WithTarget(Host("producer")).WithTarget(Host("consumer"));
        var pipeline = PipelineBuilder.Build("reversed", graph =>
        {
            var output = graph.ScopeOutput(new HostSelector("producer"), scope => scope.Compute(() => 1));
            graph.Scope(new HostSelector("consumer"), scope => scope.Compute(output, value => value + 1));
        });
        var reversed = pipeline with { Body = [pipeline.Body[1], pipeline.Body[0]] };
        var plan = await fixture.PlanAsync(reversed);
        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, item => item.Code == "VALUE_UNDEFINED");
        Assert.Empty(plan.Steps);
    }

    [Fact]
    public async Task TargetFilterKeepsRequiredProducerAndRestrictsConsumerScope()
    {
        var fixture = new PipelineFixture()
            .WithTarget(Host("lab-source", "source"))
            .WithTarget(Host("lab-client", "clients"))
            .WithTarget(Host("other-client", "clients"))
            .WithTargetFilter("lab-*");
        var pipeline = PipelineBuilder.Build("filter", graph =>
        {
            var output = graph.ScopeOutput(new GroupSelector("source"), scope => scope.Compute(() => "sample"));
            graph.Scope(new GroupSelector("clients"), scope =>
            {
                var content = scope.Compute<string, ReadOnlyMemory<byte>>(output, Bytes);
                scope.WriteFile(scope.Platform.Linux("/result"), content, name: "Write result");
            });
        });

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertChanged("lab-client", "Write result");
        Assert.DoesNotContain(plan.Steps, step => step.TargetId == "other-client");
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged("lab-client", "Write result");
        fixture.Target("lab-client").AssertFile("/result", "sample");
        fixture.Target("other-client").AssertFileMissing("/result");

        fixture.WithTargetFilter("*-client");
        var rejected = await fixture.PlanAsync(pipeline);
        Assert.False(rejected.Succeeded);
        Assert.Contains(rejected.Diagnostics, diagnostic => diagnostic.Code == "SCOPE_EXPORT_TARGET_FILTER");
        Assert.Empty(rejected.Steps);
        Assert.False((await fixture.ApplyAsync(pipeline)).Succeeded);
        fixture.Target("other-client").AssertFileMissing("/result");

        fixture.WithTargetFilter(null);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged("other-client", "Write result");
        fixture.Target("other-client").AssertFile("/result", "sample");
    }

    [Fact]
    public async Task FilterCannotRemovePartOfAMapExportOrDisambiguateAScalarExport()
    {
        var fixture = new PipelineFixture().WithTarget(Host("a")).WithTarget(Host("b")).WithTargetFilter("a");
        var map = PipelineBuilder.Build("map", graph =>
            graph.ScopeOutputs(new AllTargets(), scope => scope.Compute(() => 1)));
        var scalar = PipelineBuilder.Build("scalar", graph =>
            graph.ScopeOutput(new AllTargets(), scope => scope.Compute(() => 1)));

        var mapPlan = await fixture.PlanAsync(map);
        Assert.False(mapPlan.Succeeded);
        Assert.Contains(mapPlan.Diagnostics, diagnostic => diagnostic.Code == "SCOPE_EXPORT_TARGET_FILTER");
        Assert.Empty(mapPlan.Steps);
        var scalarPlan = await fixture.PlanAsync(scalar);
        Assert.False(scalarPlan.Succeeded);
        Assert.Contains(scalarPlan.Diagnostics, diagnostic => diagnostic.Code == "SCOPE_EXPORT_CARDINALITY");
        Assert.DoesNotContain(scalarPlan.Diagnostics, diagnostic => diagnostic.Code == "SCOPE_EXPORT_TARGET_FILTER");
        Assert.Empty(scalarPlan.Steps);
    }

    [Fact]
    public async Task ExportSelectorResolvesAgainstFullInventoryBeforeFiltering()
    {
        TargetHost[] hosts = [Host("lab-a"), Host("lab-b"), Host("lab-c"), Host("other-d")];
        var environment = new EnvironmentConfig("test") { Targets = hosts };
        var fixture = new PipelineFixture(environment);
        var consumed = new List<string>();
        var pipeline = PipelineBuilder.Build("midpoint", graph =>
        {
            var output = graph.ScopeOutput(new MidpointSelector(), scope =>
                scope.Compute(scope.Target(), target => target.Id, name: "Produce"));
            graph.LocalRead(output, (value, _) =>
            {
                consumed.Add(value);
                return ValueTask.FromResult(value);
            });
        });

        foreach (var filter in new string?[] { null, "lab-*" })
        {
            fixture.WithTargetFilter(filter);
            var plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded();
            var apply = (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
            Assert.Equal("lab-c", Assert.Single(plan.Steps, step => step.Path[^1] == "Produce").TargetId);
            Assert.Equal("lab-c", Assert.Single(apply.Steps, step => step.Path[^1] == "Produce").TargetId);
            var inspection = PipelineInspector.Inspect(new EngineRequest(pipeline, environment) { TargetFilter = filter });
            Assert.Equal("lab-c", Assert.Single(inspection.Targets).Id);
            Assert.Equal("lab-c", Assert.Single(inspection.Tree[0].TargetIds!));
        }

        Assert.Equal(6, consumed.Count);
        Assert.All(consumed, value => Assert.Equal("lab-c", value));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task SingleExportRequiresExactlyOneTarget(int count)
    {
        var fixture = new PipelineFixture();
        for (var i = 0; i < count; i++)
            fixture.WithTarget(Host($"node-{i}"));
        var pipeline = PipelineBuilder.Build("cardinality", graph =>
            graph.ScopeOutput(new AllTargets(), scope => scope.Compute(() => 1)));

        var plan = await fixture.PlanAsync(pipeline);
        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Code == "SCOPE_EXPORT_CARDINALITY");
        Assert.Empty(plan.Steps);
    }

    [Fact]
    public async Task RejectsExportOfUndefinedReferenceAndHostValueInControllerStep()
    {
        var fixture = new PipelineFixture().WithTarget(Host("a"));
        var invalidExport = PipelineBuilder.Build("undefined export", graph =>
            graph.ScopeOutput(new AllTargets(), _ => new ValueRef<string>("Missing")));
        var exportPlan = await fixture.PlanAsync(invalidExport);
        Assert.False(exportPlan.Succeeded);
        Assert.Contains(exportPlan.Diagnostics, diagnostic => diagnostic.Code == "SCOPE_EXPORT_SOURCE");
        Assert.Empty(exportPlan.Steps);

        var invoked = false;
        var invalidDependency = PipelineBuilder.Build("invalid local dependency", graph =>
        {
            var hostValue = graph.Compute(() => "host value");
            graph.LocalRead(hostValue, (value, _) =>
            {
                invoked = true;
                return ValueTask.FromResult(value);
            });
        });
        var dependencyPlan = await fixture.PlanAsync(invalidDependency);
        Assert.False(dependencyPlan.Succeeded);
        Assert.Contains(dependencyPlan.Diagnostics, diagnostic => diagnostic.Code == "LOCAL_STEP_DEPENDENCY");
        Assert.Empty(dependencyPlan.Steps);
        Assert.False(invoked);
    }

    [Fact]
    public async Task RejectsExportOfNestedValueAndUnexportedHostValueInLaterScope()
    {
        var fixture = new PipelineFixture().WithTarget(Host("a"));
        var nestedExport = PipelineBuilder.Build("nested export", graph =>
            graph.ScopeOutput(new AllTargets(), scope =>
            {
                ValueRef<int>? inner = null;
                scope.When(true, branch => inner = branch.Compute(() => 1));
                return inner!;
            }));
        var nestedPlan = await fixture.PlanAsync(nestedExport);
        Assert.False(nestedPlan.Succeeded);
        Assert.Contains(nestedPlan.Diagnostics, diagnostic => diagnostic.Code == "SCOPE_EXPORT_SOURCE");
        Assert.Empty(nestedPlan.Steps);

        var leakedReference = PipelineBuilder.Build("unexported host output", graph =>
        {
            ValueRef<int>? hostValue = null;
            graph.Scope(new AllTargets(), scope => hostValue = scope.Compute(() => 1));
            graph.Scope(new AllTargets(), scope => scope.Compute(hostValue!, value => value + 1));
        });
        var leakedPlan = await fixture.PlanAsync(leakedReference);
        Assert.False(leakedPlan.Succeeded);
        Assert.Contains(leakedPlan.Diagnostics, diagnostic => diagnostic.Code == "VALUE_UNDEFINED");
        Assert.Empty(leakedPlan.Steps);
    }

    [Fact]
    public async Task RejectsNestedExportAndLocalStepInManuallyComposedIr()
    {
        var fixture = new PipelineFixture().WithTarget(Host("a"));
        var pipeline = PipelineBuilder.Build("nested nodes", graph =>
        {
            graph.ScopeOutput(new AllTargets(), scope => scope.Compute(() => 1));
            graph.LocalRead(_ => ValueTask.FromResult(1));
        });
        var wrapper = new ScopeNode("Outer scope", new AllTargets(), new DispatchPolicy.All(),
            null, pipeline.Body, new FailurePolicy.Stop());
        var nested = pipeline with { Body = [wrapper] };

        var plan = await fixture.PlanAsync(nested);
        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Code == "SCOPE_EXPORT_NESTED");
        Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Code == "LOCAL_STEP_NESTED");
        Assert.Empty(plan.Steps);
    }

    [Fact]
    public async Task RejectsExportOfTargetAndInheritedReferences()
    {
        var fixture = new PipelineFixture().WithTarget(Host("a"));
        var target = PipelineBuilder.Build("target export", graph =>
            graph.ScopeOutput(new AllTargets(), scope => scope.Target()));
        var inherited = PipelineBuilder.Build("inherited export", graph =>
        {
            var value = graph.Compute(() => 1);
            graph.ScopeOutput(new AllTargets(), _ => value);
        });

        foreach (var pipeline in new[] { target, inherited })
        {
            var plan = await fixture.PlanAsync(pipeline);
            Assert.False(plan.Succeeded);
            Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Code == "SCOPE_EXPORT_SOURCE");
            Assert.Empty(plan.Steps);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalFailureStopsLaterStepsWithoutLeakingDelegateException(bool applyOnly)
    {
        const string sensitive = "synthetic-private-exception-123";
        var events = new RecordedEvents();
        var fixture = new PipelineFixture().WithEvents(events).WithTarget(Host("a"));
        var calls = 0;
        var laterCalls = 0;
        ValueTask<int> Fail(CancellationToken _)
        {
            calls++;
            throw new InvalidOperationException(sensitive);
        }
        var pipeline = PipelineBuilder.Build("local failure", graph =>
        {
            if (applyOnly)
                graph.LocalAction(Fail, name: "Fail locally");
            else
                graph.LocalRead(Fail, name: "Fail locally");
            graph.LocalAction(_ => ValueTask.FromResult(++laterCalls), name: "Later local");
            graph.Scope(new AllTargets(), scope =>
                scope.WriteFile(scope.Platform.Linux("/result"), Bytes("later"), name: "Later host"));
        });

        var apply = await fixture.ApplyAsync(pipeline);
        Assert.False(apply.Succeeded);
        Assert.Contains(apply.Diagnostics, diagnostic => diagnostic.Code == "LOCAL_STEP_FAILED");
        Assert.Equal(1, calls);
        Assert.Equal(0, laterCalls);
        fixture.Target("a").AssertFileMissing("/result");
        Assert.Contains(events.Items, item => item.Path[^1] == "Fail locally" &&
            item.Kind == ExecutionEventKind.StepCompleted && item.Outcome == StepOutcome.Failed);
        var failingPhase = applyOnly ? ExecutionPhase.Apply : ExecutionPhase.Plan;
        Assert.DoesNotContain(events.Items, item => item.Phase == failingPhase &&
            item.Path[^1] is "Later local" or "Later host");
        Assert.DoesNotContain(sensitive, JsonSerializer.Serialize(new { apply, events = events.Items }), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ControllerCancellationPropagatesAndStopsLaterSteps(bool applyOnly)
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = new PipelineFixture();
        var calls = 0;
        var laterCalls = 0;
        ValueTask<int> Cancel(CancellationToken token)
        {
            calls++;
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(1);
        }
        var pipeline = PipelineBuilder.Build("cancel", graph =>
        {
            if (applyOnly)
                graph.LocalAction(Cancel);
            else
                graph.LocalRead(Cancel);
            graph.LocalAction(_ => ValueTask.FromResult(++laterCalls));
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => applyOnly
            ? (Task)fixture.ApplyAsync(pipeline, cancellation.Token)
            : fixture.PlanAsync(pipeline, cancellation.Token));
        Assert.Equal(1, calls);
        Assert.Equal(0, laterCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanceledControllerDelegateCannotLeakItsException(bool applyOnly)
    {
        const string sensitive = "synthetic-private-cancellation-123";
        using var cancellation = new CancellationTokenSource();
        var events = new RecordedEvents();
        var fixture = new PipelineFixture().WithEvents(events);
        var calls = 0;
        var laterCalls = 0;
        ValueTask<int> CancelAndFail(CancellationToken _)
        {
            calls++;
            cancellation.Cancel();
            if (applyOnly)
                throw new IOException(sensitive);
            throw new InvalidOperationException(sensitive);
        }
        var pipeline = PipelineBuilder.Build("cancel and fail locally", graph =>
        {
            if (applyOnly)
                graph.LocalAction(CancelAndFail, name: "Cancel locally");
            else
                graph.LocalRead(CancelAndFail, name: "Cancel locally");
            graph.LocalAction(_ => ValueTask.FromResult(++laterCalls), name: "Later local");
        });

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => applyOnly
            ? (Task)fixture.ApplyAsync(pipeline, cancellation.Token)
            : fixture.PlanAsync(pipeline, cancellation.Token));
        Assert.Equal(1, calls);
        Assert.Equal(0, laterCalls);
        Assert.DoesNotContain(sensitive, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(sensitive, JsonSerializer.Serialize(events.Items), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CanceledHostComputeCannotLeakItsException()
    {
        const string sensitive = "synthetic-private-host-cancellation-456";
        using var cancellation = new CancellationTokenSource();
        var events = new RecordedEvents();
        var fixture = new PipelineFixture().WithTarget(Host("a")).WithEvents(events);
        var calls = 0;
        var pipeline = PipelineBuilder.Build("cancel host compute", graph =>
        {
            graph.ScopeOutput(new AllTargets(), scope => scope.Compute<int>(() =>
            {
                calls++;
                cancellation.Cancel();
                throw new InvalidOperationException(sensitive);
            }, name: "Cancel compute"));
            graph.LocalRead(_ => ValueTask.FromResult(1), name: "Later local");
        });

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.PlanAsync(pipeline, cancellation.Token));
        Assert.Equal(1, calls);
        Assert.DoesNotContain(events.Items, item => item.Path[^1] == "Later local");
        Assert.DoesNotContain(sensitive, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(sensitive, JsonSerializer.Serialize(events.Items), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocalOnlyPipelineRunsWithoutInventoryAndRendersControllerResults()
    {
        var events = new RecordedEvents();
        var fixture = new PipelineFixture().WithEvents(events);
        var reads = 0;
        var actions = 0;
        var pipeline = PipelineBuilder.Build("local only", graph =>
        {
            graph.LocalRead(_ => ValueTask.FromResult(++reads), name: "Read locally");
            graph.LocalAction(_ => ValueTask.FromResult(++actions), name: "Act locally");
        });

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertStep("controller", "Act locally", PlanDisposition.Deferred);
        Assert.Equal(1, reads);
        Assert.Equal(0, actions);
        var apply = await fixture.ApplyAsync(pipeline);
        apply.AssertSucceeded().AssertStep("controller", "Act locally", StepOutcome.Changed);
        Assert.Equal(3, reads);
        Assert.Equal(1, actions);
        Assert.Equal(2, plan.Steps.Count);
        Assert.Equal(2, apply.Steps.Count);
        Assert.All(plan.Steps, step => Assert.Equal("controller", step.TargetId));
        Assert.All(apply.Steps, step => Assert.Equal("controller", step.TargetId));

        using var output = new StringWriter();
        var renderer = new SpectreRenderer(ConsoleFor(output));
        renderer.Render(plan, TimeSpan.Zero);
        renderer.Render(apply, TimeSpan.Zero);
        foreach (var item in events.Items)
            renderer.Report(item);
        Assert.Contains("[controller (local)]", output.ToString());
        Assert.Contains("Read locally", output.ToString());
        Assert.Contains("Act locally", output.ToString());
    }

    [Fact]
    public async Task LocalOnlyInspectionHasNoTargetsAndRejectsTargetFilter()
    {
        var environment = new EnvironmentConfig("test") { Targets = [Host("a")] };
        var pipeline = PipelineBuilder.Build("local inspection", graph =>
        {
            graph.LocalRead(_ => ValueTask.FromResult(1), name: "Read locally");
            graph.LocalAction(_ => ValueTask.FromResult(2), name: "Act locally");
        });
        var inspection = PipelineInspector.Inspect(new EngineRequest(pipeline, environment));
        Assert.Empty(inspection.Targets);
        Assert.Collection(inspection.Tree,
            node => { Assert.Equal("localRead", node.Kind); Assert.Equal("Read locally", node.Name); },
            node => { Assert.Equal("localAction", node.Kind); Assert.Equal("Act locally", node.Name); });

        var plan = await new PipelineFixture(environment).WithTargetFilter("a").PlanAsync(pipeline);
        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Code == "TARGET_FILTER_NO_PIPELINE_MATCH");
        Assert.Empty(plan.Steps);
    }

    [Fact]
    public async Task ControllerHostAndLocalStepHaveDistinctMetadataAndRendering()
    {
        var events = new RecordedEvents();
        var fixture = new PipelineFixture().WithTarget(Host("controller")).WithEvents(events);
        var pipeline = PipelineBuilder.Build("collision", graph =>
        {
            graph.Compute(() => 1, name: "Host step");
            graph.LocalRead(_ => ValueTask.FromResult(2), name: "Local step");
        });
        var plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded();
        var apply = (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        Assert.Equal(2, plan.Steps.Count);
        Assert.Equal(2, apply.Steps.Count);
        Assert.All(plan.Steps, step =>
        {
            Assert.Equal("controller", step.TargetId);
            Assert.Equal(step.Path[^1] == "Local step", step.IsController);
        });
        Assert.All(apply.Steps, step =>
        {
            Assert.Equal("controller", step.TargetId);
            Assert.Equal(step.Path[^1] == "Local step", step.IsController);
        });
        var stepEvents = events.Items.Where(item => item.Kind is ExecutionEventKind.StepStarted or ExecutionEventKind.StepCompleted).ToArray();
        Assert.Equal(3, stepEvents.Count(item => item.Kind == ExecutionEventKind.StepCompleted && item.Path[^1] == "Local step"));
        Assert.Equal(3, stepEvents.Count(item => item.Kind == ExecutionEventKind.StepCompleted && item.Path[^1] == "Host step"));
        Assert.All(stepEvents, item =>
        {
            Assert.Equal("controller", item.TargetId);
            Assert.Equal(item.Path[^1] == "Local step", item.IsController);
        });

        using var json = new StringWriter();
        var jsonRenderer = new JsonEventRenderer(json);
        jsonRenderer.Render(plan, TimeSpan.Zero);
        jsonRenderer.Render(apply, TimeSpan.Zero);
        foreach (var item in stepEvents)
            jsonRenderer.Report(item);
        foreach (var line in json.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.TryGetProperty("steps", out var steps))
                Assert.All(steps.EnumerateArray(), AssertJsonStep);
            else
                AssertJsonStep(root);
        }

        using var output = new StringWriter();
        var spectre = new SpectreRenderer(ConsoleFor(output));
        spectre.Render(plan, TimeSpan.Zero);
        spectre.Render(apply, TimeSpan.Zero);
        var tree = output.ToString();
        Assert.Equal(2, tree.Split("[controller]", StringSplitOptions.None).Length - 1);
        Assert.Equal(2, tree.Split("[controller (local)]", StringSplitOptions.None).Length - 1);
        output.GetStringBuilder().Clear();
        foreach (var item in stepEvents)
            spectre.Report(item);
        Assert.Contains("Host step [controller]", output.ToString());
        Assert.Contains("Local step [controller (local)]", output.ToString());

        static void AssertJsonStep(JsonElement step)
        {
            Assert.Equal("controller", step.GetProperty("targetId").GetString());
            var local = step.GetProperty("path").EnumerateArray().Last().GetString() == "Local step";
            Assert.Equal(local, step.TryGetProperty("isController", out var controller));
            if (local)
                Assert.True(controller.GetBoolean());
        }
    }

    [Theory]
    [InlineData("export")]
    [InlineData("local")]
    [InlineData("probe")]
    [InlineData("root")]
    public async Task RedactedScopeOrLocalValueDoesNotLeakThroughDiffsSummariesOrJsonEvents(string redacted)
    {
        const string exportedSecret = "synthetic-private-export-789";
        const string localSecret = "synthetic-private-local-456";
        var events = new RecordedEvents();
        const string probe = "read sample fixture value";
        var fixture = new PipelineFixture().WithTarget(Host("a"), target => target
            .WithFile("/result", "old sample\n")
            .WithCommandResponse(probe, new CommandResult(0, exportedSecret, "")))
            .WithEvents(events);
        var pipeline = PipelineBuilder.Build("redacted", graph =>
        {
            var rootProbe = redacted == "root"
                ? graph.ReadExec(new ShellCommand(probe), name: "Read private sample", redacted: true)
                : null;
            var exported = graph.ScopeOutput(new AllTargets(), scope =>
            {
                var value = rootProbe ?? scope.ReadExec(new ShellCommand(probe), name: "Read private sample", redacted: redacted == "probe");
                return scope.Compute(value, result => result.StandardOutput);
            }, redacted: redacted == "export");
            var local = graph.LocalRead(_ => ValueTask.FromResult(localSecret), redacted: redacted == "local");
            graph.Scope(new AllTargets(), scope =>
            {
                var content = scope.Compute<string, string, ReadOnlyMemory<byte>>(exported, local, (a, b) => Bytes($"{a}\n{b}\n"));
                scope.WriteFile(scope.Platform.Linux("/result"), content, name: "Write result");
            });
        });

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertChanged("a", "Write result");
        var apply = await fixture.ApplyAsync(pipeline);
        apply.AssertSucceeded().AssertChanged("a", "Write result");
        fixture.Target("a").AssertFile("/result", $"{exportedSecret}\n{localSecret}\n");
        var serialized = JsonSerializer.Serialize(new { plan, apply, events = events.Items });
        using var output = new StringWriter();
        var renderer = new JsonEventRenderer(output);
        renderer.Render(plan, TimeSpan.Zero);
        renderer.Render(apply, TimeSpan.Zero);
        foreach (var item in events.Items)
            renderer.Report(item);
        var json = output.ToString();
        var secret = redacted == "local" ? localSecret : exportedSecret;
        Assert.DoesNotContain(secret, serialized, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        Assert.Contains("\"targetId\":\"controller\"", json);
        Assert.Contains("\"phase\":\"plan\"", json);
        Assert.Contains("\"phase\":\"apply\"", json);
    }

    private static TargetHost Host(string id, string group = "nodes") =>
        new(id, $"{id}.example.test", TargetOs.Linux) { Groups = [group] };

    private static ReadOnlyMemory<byte> Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private sealed record MidpointSelector : TargetSelector
    {
        public override IReadOnlyList<TargetHost> Resolve(IReadOnlyList<TargetHost> inventory) =>
            inventory.Count == 0 ? [] : [inventory[inventory.Count / 2]];
    }

    private static IAnsiConsole ConsoleFor(TextWriter output)
    {
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
            Out = new AnsiConsoleOutput(output),
            Interactive = InteractionSupport.No
        });
        console.Profile.Width = 120;
        return console;
    }

    private sealed class RecordedEvents : IProgress<ExecutionEvent>
    {
        private readonly ConcurrentQueue<ExecutionEvent> _items = new();
        public IReadOnlyList<ExecutionEvent> Items => _items.ToArray();
        public void Report(ExecutionEvent value) => _items.Enqueue(value);
    }
}
