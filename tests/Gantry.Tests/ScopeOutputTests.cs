using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Gantry.Cli;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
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
        Assert.Empty(scalarPlan.Steps);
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
        Assert.Contains("[controller]", output.ToString());
        Assert.Contains("Read locally", output.ToString());
        Assert.Contains("Act locally", output.ToString());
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
